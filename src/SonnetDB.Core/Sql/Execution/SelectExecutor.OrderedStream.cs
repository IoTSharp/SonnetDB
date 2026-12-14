using SonnetDB.Catalog;
using SonnetDB.Engine;
using SonnetDB.Query;
using SonnetDB.Sql.Ast;
using SonnetDB.Storage.Format;
using SonnetDB.Tables;

namespace SonnetDB.Sql.Execution;

internal static partial class SelectExecutor
{
    private const int MaxOrderedPointCursors = 32;

    internal static OrderedSelectStream? TryExecuteOrderedMeasurementStream(
        Tsdb tsdb, SelectStatement statement, SqlQueryResources resources)
    {
        if (!HasOrderedMeasurementStreamShape(statement) || SqlRowRetentionBudget.HasExecutionBudget)
            return null;

        ValidateTableAliasReferences(statement);
        if (tsdb.Measurements.TryGet(statement.Measurement) is not { } schema)
            return null;
        var projections = ClassifyProjections(statement.Projections, schema);
        var where = WhereClauseDecomposer.Decompose(statement.Where, schema);
        var result = TryCreateOrderedMeasurementStream(tsdb, schema, statement, projections, where, resources);
        if (result is not null)
        {
            try
            {
                RecordEstimatedRows(tsdb, statement);
            }
            catch
            {
                result.ReadView?.Dispose();
                throw;
            }
        }
        return result;
    }

    private static bool HasOrderedMeasurementStreamShape(SelectStatement statement)
        => statement.OrderByList.Count == 1
            && statement.OrderByList[0].Expression is IdentifierExpression identifier
            && IsTimePseudoColumn(identifier)
            && !statement.Distinct
            && statement.GroupBy.Count == 0
            && statement.Having is null
            && statement.JoinClauses.Count == 0
            && statement.FromSubquery is null
            && statement.CommonTableExpressions.Count == 0
            && statement.SetOperationList.Count == 0
            && statement.TableValuedFunction is null
            && statement.GraphTable is null;

    private static OrderedSelectStream? TryCreateOrderedMeasurementStream(
        Tsdb tsdb,
        MeasurementSchema schema,
        SelectStatement statement,
        IReadOnlyList<Projection> projections,
        WhereClause where,
        SqlQueryResources resources)
    {
        if (!HasOrderedMeasurementStreamShape(statement)
            || where.Residual is not null
            || where.GeoFilters.Count != 0
            || projections.Any(static p => p.Kind is not (
                ProjectionKind.Time or ProjectionKind.Tag or ProjectionKind.Field or ProjectionKind.Constant)))
        {
            return null;
        }

        // The materialized sorter binds the first output named time. An alias can shadow that name.
        var columns = projections.Select(static p => p.ColumnName).ToArray();
        int timeColumn = Array.IndexOf(columns, "time");
        if (timeColumn < 0 || projections[timeColumn].Kind != ProjectionKind.Time)
            return null;

        var metadata = projections.Select(DescribeRawProjection).ToArray();
        if (statement.Pagination?.Fetch == 0)
            return new OrderedSelectStream(columns, metadata, []);

        var fields = GetRawFields(schema, projections);
        var fieldSet = fields.ToHashSet(StringComparer.Ordinal);
        var (series, readView) = tsdb.CaptureMeasurementReadView(() =>
        {
            // Classification and physical capture must refer to the same schema generation.
            if (!ReferenceEquals(tsdb.Measurements.TryGet(statement.Measurement), schema))
                throw new InvalidOperationException("Measurement schema changed while opening the query.");

            var matched = tsdb.Catalog.Find(statement.Measurement, where.TagFilter);
            var seriesIds = new HashSet<ulong>();
            foreach (var entry in matched)
            {
                resources.ThrowIfCancellationRequested();
                seriesIds.Add(entry.Id);
            }

            var view = tsdb.Query.CaptureMeasurementReadView(
                seriesIds, fieldSet, where.TimeRange, resources.CancellationToken,
                resources.ThrowIfCancellationRequested);
            return (matched, view);
        }, resources.CancellationToken);

        bool descending = statement.OrderByList[0].Direction == SortDirection.Descending;
        return new OrderedSelectStream(columns, metadata, ReadRows(), readView);

        IEnumerable<IReadOnlyList<object?>> ReadRows()
        {
            try
            {
                foreach (var row in ReadOrderedRows())
                    yield return row;
            }
            finally
            {
                SqlExecutionTelemetry.RecordSortReaderPeak(readView.PeakPointReaders);
            }
        }

        IEnumerable<IReadOnlyList<object?>> ReadOrderedRows()
        {
            long offset = statement.Pagination?.Offset ?? 0;
            long? remaining = statement.Pagination?.Fetch;
            bool needsSorter = (long)series.Count * fields.Length > MaxOrderedPointCursors
                || (remaining is null && resources.Options.BlockingOperatorMemoryLimitBytes is not null);
            SqlExecutionTelemetry.RecordAccessPath(needsSorter ? "measurement_time_sort" : "measurement_time_merge");
            IEnumerable<IReadOnlyList<object?>> rows;
            if (fields.Length > MaxOrderedPointCursors && !HasProjectionKind(projections, ProjectionKind.Field))
            {
                // 直接排序跨批时间键。嵌套两个外排算子可能同时争用超预算归并许可。
                var direction = descending ? QueryDirection.Descending : QueryDirection.Ascending;
                long prefix = remaining is long count ? SqlPagination.SaturatingAdd(offset, count) : long.MaxValue;
                rows = EnumerateWideTimeline(tsdb, series, fields, where.TimeRange, direction, readView, prefix)
                    .Select(key => ProjectRawRow(projections, series[key.SeriesIndex], key.Timestamp, null));
            }
            else if (needsSorter)
            {
                var candidates = EnumerateNaturalRawRows(tsdb, schema, projections, series, where.TimeRange, readView, fields)
                    .Select(static row => row.Values);
                var comparer = new TimeColumnComparer(timeColumn, descending);
                if (remaining is long fetch && SqlPagination.TryGetInt32Prefix(offset, fetch, out _))
                {
                    foreach (var row in TopN.OrderByThenPaginate(
                        candidates, comparer, offset, fetch, SqlSpillCodecs.ReadOnlyRows))
                    {
                        resources.ThrowIfCancellationRequested();
                        yield return row;
                    }
                    yield break;
                }
                rows = SqlSpillSorter.Order(candidates, comparer, SqlSpillCodecs.ReadOnlyRows);
            }
            else
            {
                rows = EnumerateOrderedRawRows(
                    tsdb, schema, projections, series, where.TimeRange,
                    descending ? QueryDirection.Descending : QueryDirection.Ascending, readView, fields)
                    .Select(static row => row.Values);
            }

            foreach (var row in rows)
            {
                resources.ThrowIfCancellationRequested();
                if (offset > 0)
                {
                    offset--;
                    continue;
                }
                yield return row;
                if (remaining is not null && --remaining == 0)
                    yield break;
            }
        }
    }

    /// <summary>
    /// 宽表的时间轴按字段分批。批内堆归并去重，批间按时间和目录中的序列次序排序，
    /// 只让紧凑键进入 SQL 内存及外排预算。相同时刻的不同序列仍各占一行。
    /// </summary>
    private static IEnumerable<(long Timestamp, int SeriesIndex)> EnumerateWideTimeline(
        Tsdb tsdb, IReadOnlyList<SeriesEntry> series, IReadOnlyList<string> fields, TimeRange range,
        QueryDirection direction, QueryEngine.MeasurementReadView? readView, long prefix = long.MaxValue)
    {
        IEnumerable<(long SortTimestamp, int SeriesIndex)> ReadBatches()
        {
            for (int i = 0; i < series.Count; i++)
            {
                foreach (var batch in fields.Chunk(MaxOrderedPointCursors))
                {
                    SqlExecutor.ThrowIfCancellationRequested();
                    var streams = batch.Select(field =>
                        QueryPointsStream(tsdb, series[i].Id, field, range, direction, readView));
                    // 批内已有 prefix 个不同的时刻时，后续时刻不可能进入全局前缀。
                    foreach (long timestamp in EnumerateDistinctTimestamps(streams, direction).Take(prefix))
                        yield return RawRowPriority(timestamp, i, direction);
                }
            }
        }

        var codec = new SqlSpillCodec<(long SortTimestamp, int SeriesIndex)>(
            static key => [key.SortTimestamp, key.SeriesIndex],
            static row => ((long)row[0]!, (int)row[1]!));
        (long SortTimestamp, int SeriesIndex)? previous = null;
        var comparer = Comparer<(long SortTimestamp, int SeriesIndex)>.Default;
        foreach (var key in SqlSpillSorter.Order(ReadBatches(), comparer, codec))
        {
            SqlExecutor.ThrowIfCancellationRequested();
            if (previous == key)
                continue;
            previous = key;
            yield return (direction == QueryDirection.Descending ? ~key.SortTimestamp : key.SortTimestamp, key.SeriesIndex);
        }
    }

    private static string[] GetRawFields(MeasurementSchema schema, IReadOnlyList<Projection> projections)
    {
        var fields = projections
            .Where(static projection => projection.Kind == ProjectionKind.Field)
            .Select(static projection => projection.Column!.Name)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        // 仅投影时间、标签或常量时，每个字段都可能独自贡献一个时刻。快照与归并须覆盖同一组字段。
        return fields.Length > 0 ? fields : schema.FieldColumns.Select(static column => column.Name).ToArray();
    }

    private static SelectColumnInfo DescribeRawProjection(Projection projection)
        => projection.Kind switch
        {
            ProjectionKind.Time => new SelectColumnInfo(TableColumnType.Int64, false),
            ProjectionKind.Tag => new SelectColumnInfo(TableColumnType.String, true),
            ProjectionKind.Field => new SelectColumnInfo(projection.Column!.DataType switch
            {
                FieldType.Int64 => TableColumnType.Int64,
                FieldType.Float64 => TableColumnType.Float64,
                FieldType.Boolean => TableColumnType.Boolean,
                FieldType.String => TableColumnType.String,
                _ => null,
            }, true),
            _ => new SelectColumnInfo(projection.ConstantValue switch
            {
                long => TableColumnType.Int64,
                double => TableColumnType.Float64,
                bool => TableColumnType.Boolean,
                string => TableColumnType.String,
                _ => null,
            }, projection.ConstantValue is null),
        };
}

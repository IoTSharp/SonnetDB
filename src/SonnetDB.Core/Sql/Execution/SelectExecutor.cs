using System.Globalization;
using System.Runtime.ExceptionServices;
using SonnetDB.Catalog;
using SonnetDB.Engine;
using SonnetDB.Model;
using SonnetDB.Query;
using SonnetDB.Query.Functions;
using SonnetDB.Query.Functions.Forecasting;
using SonnetDB.Query.Functions.Window;
using SonnetDB.Sql.Ast;
using SonnetDB.Storage.Format;

namespace SonnetDB.Sql.Execution;

/// <summary>
/// <c>SELECT</c> 语句执行的内部辅助：处理投影分类、原始模式行构建、聚合模式桶合并。
/// 公共入口仍是 <see cref="SqlExecutor.ExecuteSelect"/>。
/// </summary>
internal static partial class SelectExecutor
{
    public static SelectExecutionResult Execute(Tsdb tsdb, SelectStatement statement)
    {
        ValidateTableAliasReferences(statement);
        var orderByItems = statement.OrderByList;
        OrderBySpec? orderBy = orderByItems.Count == 0 ? null : orderByItems[0];

        if (statement.TableValuedFunction is not null)
        {
            SelectExecutionResult tableFunctionResult = TableValuedFunctionExecutor.Execute(tsdb, statement);
            return SqlRowRetentionBudget.HasExecutionBudget
                ? tableFunctionResult
                : ApplyOrderByAndPagination(tableFunctionResult, orderBy, statement.Pagination);
        }

        var schema = tsdb.Measurements.TryGet(statement.Measurement)
            ?? throw new InvalidOperationException(
                $"Measurement '{statement.Measurement}' 不存在；请先执行 CREATE MEASUREMENT。");

        ValidateMeasurementAggregateClauses(schema, statement);

        if (SqlRowRetentionBudget.HasExecutionBudget)
        {
            ValidateMaterializationSupported(schema, statement);
            return ExecuteBudgetedRaw(tsdb, schema, statement);
        }

        var where = WhereClauseDecomposer.Decompose(statement.Where, schema);
        var matchedSeries = tsdb.Catalog.Find(statement.Measurement, where.TagFilter);
        RecordEstimatedRows(tsdb, statement);

        if (UsesGroupedMeasurementPipeline(statement))
            return ExecuteGroupedAggregate(tsdb, schema, statement, matchedSeries, where);

        // 分类投影
        var classified = ClassifyProjections(statement.Projections, schema);

        bool hasAggregate = classified.Any(p =>
            p.Kind is ProjectionKind.Aggregate or ProjectionKind.AggregateExpression);
        var groupByTime = ResolveGroupByTime(statement.GroupBy);
        var groupByTags = ResolveGroupByTags(statement.GroupBy, schema);

        if (hasAggregate && HasUnsupportedNonAggregateProjection(classified, groupByTime, groupByTags))
            throw new InvalidOperationException(
                "SELECT 中不允许同时出现聚合函数与未分组列（measurement 仅支持 GROUP BY TAG 与 time(...)）。");

        if ((groupByTime is not null || groupByTags.Count != 0) && !hasAggregate)
            throw new InvalidOperationException(
                "GROUP BY TAG/time(...) 仅在聚合查询中有效。");

        if (!hasAggregate
            && groupByTime is null
            && TryExecuteLatestPointFastPath(
                tsdb,
                classified,
                matchedSeries,
                where,
                orderBy,
                statement.Pagination,
                out var latestResult))
        {
            return latestResult;
        }

        if (!hasAggregate
            && groupByTime is null
            && orderBy is not null
            && SqlQueryResources.Current is { } resources
            && (matchedSeries.Count != 1 || statement.Pagination is not null
                || GetRawFields(schema, classified).Length > 1)
            && TryCreateOrderedMeasurementStream(tsdb, schema, statement, classified, where, resources) is { } orderedStream)
        {
            using var readView = orderedStream.ReadView;
            return new SelectExecutionResult(orderedStream.Columns, orderedStream.Rows.ToList());
        }

        if (!hasAggregate
            && groupByTime is null
            && TryExecuteRawPaginationPushdown(
                tsdb,
                schema,
                classified,
                matchedSeries,
                where,
                orderBy,
                statement.Pagination,
                out var pushedDownResult))
        {
            return pushedDownResult;
        }

        if (!hasAggregate
            && groupByTime is null
            && TryExecuteSimpleRawStreaming(
                tsdb,
                schema,
                statement,
                classified,
                matchedSeries,
                where,
                out var streamedResult))
        {
            return streamedResult;
        }

        bool merged = false;
        SelectExecutionResult result = hasAggregate
            ? ExecuteAggregate(tsdb, schema, classified, matchedSeries, where, groupByTime)
            : ExecuteRaw(tsdb, schema, classified, matchedSeries, where, orderBy, statement.Pagination, out merged);

        return merged ? result : ApplyOrderByAndPagination(result, orderBy, statement.Pagination);
    }

    internal static void ValidateMeasurementAggregateClauses(
        MeasurementSchema schema,
        SelectStatement statement)
    {
        if (statement.Having is not null && statement.GroupBy.Count == 0)
            throw new NotSupportedException(
                "measurement HAVING 当前要求显式 GROUP BY TAG 或 time(...)。");

        if (!UsesGroupedMeasurementPipeline(statement))
            return;

        var where = WhereClauseDecomposer.Decompose(statement.Where, schema);
        if (where.Residual is not null || where.GeoFilters.Count != 0)
            throw new NotSupportedException(
                "measurement 分组管线当前仅支持可下推的 WHERE；残差/Geo 谓词暂不支持，以避免静默忽略过滤。");

        _ = CreateGroupedMeasurementPlan(schema, statement);
    }

    internal static bool UsesGroupedMeasurementPipeline(SelectStatement statement)
        => statement.GroupBy.OfType<IdentifierExpression>().Any()
            || statement.GroupBy.Count != 0
                && (statement.Having is not null
                    || statement.OrderByList.Count > 1
                    || statement.OrderByList.Any(static order =>
                        order.Expression is not IdentifierExpression identifier || !IsTimePseudoColumn(identifier))
                    || statement.Projections.Any(static item => item.Expression is not IdentifierExpression
                        && CollectIdentifiers(item.Expression).Any(IsTimePseudoColumn)));

    internal static void ValidateMaterializationSupported(MeasurementSchema schema, SelectStatement statement)
    {
        if (statement.GroupBy.Count != 0
            || statement.Having is not null || statement.Distinct || statement.IsRecursive
            || statement.JoinClauses.Count != 0 || statement.FromSubquery is not null
            || statement.CommonTableExpressions.Count != 0 || statement.SetOperationList.Count != 0
            || statement.TableValuedFunction is not null || statement.GraphTable is not null
            || ContainsBudgetedSubquery(statement.Where)
            || statement.OrderByList.Any(static order => ContainsBudgetedSubquery(order.Expression))
            || statement.Projections.Any(static projection => ContainsBudgetedSubquery(projection.Expression)))
        {
            throw new NotSupportedException(
                "measurement SQL 物化预算仅支持直接 raw SELECT、标量投影、WHERE、ORDER BY 和 LIMIT/OFFSET；聚合、窗口、JOIN、去重及嵌套查询尚不支持。");
        }

        foreach (var projection in statement.Projections)
            ValidateBudgetedScalar(projection.Expression, allowStar: true);
        var projections = ClassifyProjections(statement.Projections, schema);
        if (projections.Any(static projection => projection.Kind is ProjectionKind.Aggregate
            or ProjectionKind.AggregateExpression or ProjectionKind.Window))
        {
            throw new NotSupportedException("measurement SQL 物化预算尚不支持聚合或窗口投影。");
        }
        var where = WhereClauseDecomposer.Decompose(statement.Where, schema);
        if (where.GeoFilters.Count != 0)
            throw new NotSupportedException("measurement SQL 物化预算尚不支持 Geo 谓词。");
        if (where.Residual is not null)
        {
            ValidateBudgetedScalar(where.Residual);
            ValidateResidualColumns(where.Residual, schema);
        }

        var orderProjections = GetBudgetedOrderProjections(statement, schema);
        foreach (var order in orderProjections)
        {
            ValidateBudgetedScalar(order.Expression);
            SqlProjectionExpressionEvaluator.Validate(order.Expression,
                identifier => IsMeasurementProjectionIdentifier(identifier, schema), "measurement ORDER BY");
        }
        var fieldNames = GetBudgetedFieldNames(projections, schema, where, orderProjections);
        foreach (string fieldName in fieldNames)
        {
            if (schema.TryGetColumn(fieldName)!.DataType is not
                (FieldType.Int64 or FieldType.Float64 or FieldType.Boolean or FieldType.String))
            {
                throw new NotSupportedException("measurement SQL 物化预算仅支持数值、布尔和字符串 FIELD。");
            }
        }
    }

    private static void ValidateBudgetedScalar(SqlExpression? expression, bool allowStar = false)
    {
        switch (expression)
        {
            case null or LiteralExpression or DurationLiteralExpression or IdentifierExpression:
                return;
            case StarExpression when allowStar:
                return;
            case CastExpression cast when cast.TargetType is not (SqlDataType.Vector or SqlDataType.GeoPoint):
                ValidateBudgetedScalar(cast.Operand);
                return;
            case UnaryExpression unary:
                ValidateBudgetedScalar(unary.Operand);
                return;
            case BinaryExpression binary:
                ValidateBudgetedScalar(binary.Left);
                ValidateBudgetedScalar(binary.Right);
                return;
            case IsNullExpression isNull:
                ValidateBudgetedScalar(isNull.Operand);
                return;
            case InExpression { Subquery: null } membership:
                ValidateBudgetedScalar(membership.Value);
                foreach (var value in membership.Values)
                    ValidateBudgetedScalar(value);
                return;
            case CaseExpression conditional:
                foreach (var clause in conditional.WhenClauses)
                {
                    ValidateBudgetedScalar(clause.Condition);
                    ValidateBudgetedScalar(clause.Result);
                }
                ValidateBudgetedScalar(conditional.Else);
                return;
            case FunctionCallExpression function when function.Over is null
                && !function.IsStar && !function.IsDistinct
                && FunctionRegistry.TryGetScalar(function.Name, out _):
                SqlTableFunctionMaterialization.ValidateScalarArgumentCount(function);
                foreach (var argument in function.Arguments)
                    ValidateBudgetedScalar(argument);
                return;
            default:
                throw new NotSupportedException(
                    "measurement SQL 物化预算仅支持只读标准标量表达式；聚合、窗口、子查询及非标准值尚不支持。");
        }
    }

    private static IReadOnlyList<BudgetedOrderProjection> GetBudgetedOrderProjections(
        SelectStatement statement, MeasurementSchema schema)
    {
        var result = new List<BudgetedOrderProjection>(statement.OrderByList.Count);
        foreach (var order in statement.OrderByList)
        {
            SqlExpression expression = order.Expression;
            int? projectionIndex = null;
            if (expression is IdentifierExpression { Qualifier: null } identifier)
            {
                var alias = statement.Projections.FirstOrDefault(item => item.Alias is not null
                    && string.Equals(item.Alias, identifier.Name, identifier.IsQuoted || identifier.IsNameBound
                        ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase));
                if (alias is not null)
                {
                    expression = alias.Expression;
                    int index = 0;
                    foreach (var item in statement.Projections)
                    {
                        if (ReferenceEquals(item, alias))
                        {
                            projectionIndex = index;
                            break;
                        }
                        index += item.Expression is StarExpression ? schema.Columns.Count + 1 : 1;
                    }
                }
            }
            result.Add(new BudgetedOrderProjection(expression, order.Direction, projectionIndex));
        }
        return result;
    }

    private static bool ContainsBudgetedSubquery(SqlExpression? expression) => expression switch
    {
        SubqueryExpression or ExistsExpression => true,
        InExpression membership => membership.Subquery is not null
            || ContainsBudgetedSubquery(membership.Value) || membership.Values.Any(ContainsBudgetedSubquery),
        BinaryExpression binary => ContainsBudgetedSubquery(binary.Left) || ContainsBudgetedSubquery(binary.Right),
        UnaryExpression unary => ContainsBudgetedSubquery(unary.Operand),
        CastExpression cast => ContainsBudgetedSubquery(cast.Operand),
        IsNullExpression isNull => ContainsBudgetedSubquery(isNull.Operand),
        FunctionCallExpression function => function.Arguments.Any(ContainsBudgetedSubquery),
        CaseExpression conditional => conditional.WhenClauses.Any(static clause =>
            ContainsBudgetedSubquery(clause.Condition) || ContainsBudgetedSubquery(clause.Result))
            || ContainsBudgetedSubquery(conditional.Else),
        _ => false,
    };

    private static SelectExecutionResult ExecuteBudgetedRaw(
        Tsdb tsdb, MeasurementSchema schema, SelectStatement statement)
    {
        var projections = ClassifyProjections(statement.Projections, schema);
        var columns = projections.Select(static projection => projection.ColumnName).ToList();
        var rows = new List<IReadOnlyList<object?>>();
        var orderProjections = GetBudgetedOrderProjections(statement, schema);
        bool blockingSort = orderProjections.Count != 0;
        var candidates = blockingSort ? new List<BudgetedSortRow>() : null;
        long? fetch = statement.Pagination?.Fetch;
        if (fetch == 0 && !blockingSort)
            return new SelectExecutionResult(columns, rows);

        var where = WhereClauseDecomposer.Decompose(statement.Where, schema);
        var fieldNames = GetBudgetedFieldNames(projections, schema, where, orderProjections);
        var matchedSeries = tsdb.Catalog.Find(statement.Measurement, where.TagFilter);
        RecordEstimatedRows(tsdb, statement);
        long skipped = 0;
        long offset = statement.Pagination?.Offset ?? 0;
        foreach (var series in matchedSeries)
        {
            SqlExecutor.ThrowIfCancellationRequested();
            foreach (var pointRow in EnumerateBudgetedPointRows(tsdb, schema, series, fieldNames, where.TimeRange))
            {
                SqlExecutor.ThrowIfCancellationRequested();
                if (where.Residual is not null
                    && !ResidualHoldsAtPoint(where.Residual, pointRow.Timestamp, series, pointRow.Lookups))
                    continue;
                if (!blockingSort && skipped < offset)
                {
                    skipped++;
                    continue;
                }

                var row = new object?[projections.Count];
                for (int i = 0; i < projections.Count; i++)
                {
                    var projection = projections[i];
                    row[i] = projection.Kind switch
                    {
                        ProjectionKind.Time => pointRow.Timestamp,
                        ProjectionKind.Tag => series.Tags.TryGetValue(projection.Column!.Name, out var tagValue)
                            ? tagValue : null,
                        ProjectionKind.Field => pointRow.Lookups[projection.Column!.Name]
                            .TryGetValue(pointRow.Timestamp, out var value)
                                ? UnboxFieldValue(projection.Column, value) : null,
                        ProjectionKind.Constant => projection.ConstantValue,
                        ProjectionKind.Scalar => EvaluateScalarProjection(
                            projection, pointRow.Timestamp, series, pointRow.Lookups),
                        _ => throw new InvalidOperationException("内部错误：物化预算 raw 路径收到不支持的投影。"),
                    };
                }
                // 非排序路径只保留 SQL 页；阻塞排序先准入全部匹配候选，不生成成功的截断结果。
                SqlRowRetentionBudget.RetainForExecution(row);
                if (blockingSort)
                {
                    var keys = new object?[orderProjections.Count];
                    for (int i = 0; i < keys.Length; i++)
                    {
                        var order = orderProjections[i];
                        keys[i] = order.ProjectionIndex is { } index ? row[index]
                            : SqlProjectionExpressionEvaluator.Evaluate(order.Expression, identifier =>
                                schema.TryGetColumn(identifier.Name) is { Role: MeasurementColumnRole.Tag }
                                    ? series.Tags.TryGetValue(identifier.Name, out var tagValue) ? tagValue : null
                                    : ResolveMeasurementProjectionIdentifier(
                                        identifier, pointRow.Timestamp, series, pointRow.Lookups),
                                "measurement ORDER BY");
                    }
                    // 键数组有自己的引用槽位和载荷；与候选投影及最终页共用累计预算。
                    SqlRowRetentionBudget.RetainForExecution(keys);
                    candidates!.Add(new BudgetedSortRow(row, keys, candidates!.Count));
                    continue;
                }
                rows.Add(row);
                if (fetch is { } limit && rows.Count >= limit)
                    return new SelectExecutionResult(columns, rows);
            }
        }
        if (blockingSort)
        {
            // 输入全量准入后再排序；稳定 ties 使用原始 series/时间流序号，不额外复制候选。
            try
            {
                candidates!.Sort(new BudgetedSortComparer(orderProjections));
            }
            catch (InvalidOperationException error) when (error.InnerException is not null)
            {
                // List.Sort 会包装比较器错误；保留取消和 SQL 比较异常的原始合同。
                ExceptionDispatchInfo.Capture(error.InnerException).Throw();
                throw;
            }
            foreach (var candidate in candidates!)
            {
                SqlExecutor.ThrowIfCancellationRequested();
                if (skipped < offset)
                {
                    skipped++;
                    continue;
                }
                if (fetch is { } limit && rows.Count >= limit)
                    break;
                SqlRowRetentionBudget.RetainForExecution(candidate.Row);
                rows.Add(candidate.Row);
            }
        }
        return new SelectExecutionResult(columns, rows);
    }

    private readonly record struct BudgetedOrderProjection(
        SqlExpression Expression, SortDirection Direction, int? ProjectionIndex);

    private readonly record struct BudgetedSortRow(object?[] Row, object?[] Keys, int Sequence);

    private sealed class BudgetedSortComparer(IReadOnlyList<BudgetedOrderProjection> orders)
        : IComparer<BudgetedSortRow>
    {
        public int Compare(BudgetedSortRow left, BudgetedSortRow right)
        {
            SqlExecutor.ThrowIfCancellationRequested();
            for (int i = 0; i < orders.Count; i++)
            {
                object? leftKey = left.Keys[i];
                object? rightKey = right.Keys[i];
                int comparison = leftKey is null ? rightKey is null ? 0 : -1
                    : rightKey is null ? 1 : SqlScalarComparer.Compare(leftKey, rightKey)!.Value;
                if (comparison != 0)
                    return orders[i].Direction == SortDirection.Descending ? -comparison : comparison;
            }
            return left.Sequence.CompareTo(right.Sequence);
        }
    }

    private static List<string> GetBudgetedFieldNames(
        IReadOnlyList<Projection> projections, MeasurementSchema schema, WhereClause where,
        IReadOnlyList<BudgetedOrderProjection> orders)
    {
        return projections.Where(static projection => projection.Kind == ProjectionKind.Field)
            .Select(static projection => projection.Column!.Name)
            .Concat(GetScalarFieldDependencies(projections, schema))
            .Concat(GetResidualFieldDependencies(where.Residual, schema))
            .Concat(orders.SelectMany(order => GetScalarFieldDependencies(order.Expression, schema)))
            .Distinct(StringComparer.Ordinal).ToList();
    }

    private static IEnumerable<BudgetedPointRow> EnumerateBudgetedPointRows(
        Tsdb tsdb, MeasurementSchema schema, SeriesEntry series, IReadOnlyList<string> fieldNames, TimeRange range)
    {
        var lookups = new Dictionary<string, Dictionary<long, FieldValue>>(StringComparer.Ordinal);
        if (fieldNames.Count == 0)
        {
            // 仅需行存在性，不为稀疏宽表的每个字段创建值查找表。
            foreach (long timestamp in EnumerateSeriesTimestamps(tsdb, schema, series, range))
                yield return new BudgetedPointRow(timestamp, lookups);
            yield break;
        }

        var enumerators = new List<IEnumerator<DataPoint>>(fieldNames.Count);
        var queue = new PriorityQueue<int, (long Timestamp, int FieldIndex)>();
        try
        {
            for (int i = 0; i < fieldNames.Count; i++)
            {
                SqlExecutor.ThrowIfCancellationRequested();
                lookups.Add(fieldNames[i], new Dictionary<long, FieldValue>(1));
                var enumerator = QueryPointsStream(tsdb, series.Id, fieldNames[i], range).GetEnumerator();
                enumerators.Add(enumerator);
                if (enumerator.MoveNext())
                    queue.Enqueue(i, (enumerator.Current.Timestamp, i));
            }
            // 各字段单调前进；每字段仅保留当前值和一个前沿点，不构造全部时间戳/字段查表。
            while (queue.TryPeek(out int firstFieldIndex, out _))
            {
                SqlExecutor.ThrowIfCancellationRequested();
                long timestamp = enumerators[firstFieldIndex].Current.Timestamp;
                foreach (var lookup in lookups.Values)
                    lookup.Clear();
                while (queue.TryPeek(out int fieldIndex, out _)
                    && enumerators[fieldIndex].Current.Timestamp == timestamp)
                {
                    SqlExecutor.ThrowIfCancellationRequested();
                    queue.Dequeue();
                    var enumerator = enumerators[fieldIndex];
                    lookups[fieldNames[fieldIndex]][timestamp] = enumerator.Current.Value;
                    if (enumerator.MoveNext())
                        queue.Enqueue(fieldIndex, (enumerator.Current.Timestamp, fieldIndex));
                }
                yield return new BudgetedPointRow(timestamp, lookups);
            }
        }
        finally
        {
            foreach (var enumerator in enumerators)
                enumerator.Dispose();
        }
    }

    private readonly record struct BudgetedPointRow(
        long Timestamp, Dictionary<string, Dictionary<long, FieldValue>> Lookups);

    private static bool TryExecuteLatestPointFastPath(
        Tsdb tsdb,
        IReadOnlyList<Projection> projections,
        IReadOnlyList<SeriesEntry> matchedSeries,
        WhereClause where,
        OrderBySpec? orderBy,
        PaginationSpec? pagination,
        out SelectExecutionResult result)
    {
        result = null!;

        if (matchedSeries.Count != 1
            || where.GeoFilters.Count != 0
            || where.Residual is not null
            || orderBy is not { Direction: SortDirection.Descending }
            || orderBy.Expression is not IdentifierExpression orderIdentifier
            || !IsTimePseudoColumn(orderIdentifier)
            || pagination is not { Offset: 0, Fetch: 1 })
        {
            return false;
        }

        if (!HasProjectionKind(projections, ProjectionKind.Time)
            || HasProjectionKind(projections, ProjectionKind.Aggregate)
            || HasProjectionKind(projections, ProjectionKind.AggregateExpression)
            || HasProjectionKind(projections, ProjectionKind.Scalar)
            || HasProjectionKind(projections, ProjectionKind.Window))
        {
            return false;
        }

        MeasurementColumn? fieldColumn = null;
        for (int i = 0; i < projections.Count; i++)
        {
            var projection = projections[i];
            if (projection.Kind != ProjectionKind.Field)
                continue;

            if (fieldColumn is not null)
                return false;

            fieldColumn = projection.Column;
        }

        if (fieldColumn is null)
            return false;

        var series = matchedSeries[0];
        var columns = projections.Select(static p => p.ColumnName).ToList();
        if (!tsdb.Query.TryGetLatestPoint(series.Id, fieldColumn.Name, where.TimeRange, out var latestPoint))
        {
            result = new SelectExecutionResult(columns, []);
            return true;
        }

        var row = new object?[projections.Count];
        for (int i = 0; i < projections.Count; i++)
        {
            var projection = projections[i];
            row[i] = projection.Kind switch
            {
                ProjectionKind.Time => latestPoint.Timestamp,
                ProjectionKind.Tag => series.Tags.TryGetValue(projection.Column!.Name, out var tagValue) ? tagValue : null,
                ProjectionKind.Field => UnboxFieldValue(projection.Column!, latestPoint.Value),
                ProjectionKind.Constant => projection.ConstantValue,
                _ => throw new InvalidOperationException("内部错误：latest fast-path 收到了不支持的投影类型。"),
            };
        }

        result = new SelectExecutionResult(columns, new List<IReadOnlyList<object?>> { row });
        return true;
    }

    private static bool HasProjectionKind(IReadOnlyList<Projection> projections, ProjectionKind kind)
    {
        for (int i = 0; i < projections.Count; i++)
        {
            if (projections[i].Kind == kind)
                return true;
        }

        return false;
    }

    private static void ValidateTableAliasReferences(SelectStatement statement)
    {
        foreach (var identifier in EnumerateIdentifierReferences(statement))
        {
            if (identifier.Qualifier is null)
                continue;

            string qualifier = statement.TableAlias ?? statement.Measurement;
            if (!string.Equals(identifier.Qualifier, qualifier,
                identifier.QualifierIsQuoted || identifier.IsNameBound
                    ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"限定列名 '{identifier.Qualifier}.{identifier.Name}' 引用了未知别名 '{identifier.Qualifier}'；当前查询只声明了别名 '{statement.TableAlias}'。");
            }
        }
    }

    private static IEnumerable<IdentifierExpression> EnumerateIdentifierReferences(SelectStatement statement)
    {
        foreach (var projection in statement.Projections)
        {
            foreach (var identifier in EnumerateIdentifierReferences(projection.Expression))
                yield return identifier;
        }

        if (statement.Where is not null)
        {
            foreach (var identifier in EnumerateIdentifierReferences(statement.Where))
                yield return identifier;
        }

        foreach (var groupBy in statement.GroupBy)
        {
            foreach (var identifier in EnumerateIdentifierReferences(groupBy))
                yield return identifier;
        }

        if (statement.TableValuedFunction is not null)
        {
            foreach (var identifier in EnumerateIdentifierReferences(statement.TableValuedFunction))
                yield return identifier;
        }

        foreach (OrderBySpec orderBy in statement.OrderByList)
        {
            foreach (var identifier in EnumerateIdentifierReferences(orderBy.Expression))
                yield return identifier;
        }
    }

    private static IEnumerable<IdentifierExpression> EnumerateIdentifierReferences(SqlExpression expression)
    {
        switch (expression)
        {
            case IdentifierExpression identifier:
                yield return identifier;
                yield break;

            case FunctionCallExpression function:
                foreach (var argument in function.Arguments)
                {
                    foreach (var identifier in EnumerateIdentifierReferences(argument))
                        yield return identifier;
                }
                yield break;

            case UnaryExpression unary:
                foreach (var identifier in EnumerateIdentifierReferences(unary.Operand))
                    yield return identifier;
                yield break;

            case BinaryExpression binary:
                foreach (var identifier in EnumerateIdentifierReferences(binary.Left))
                    yield return identifier;
                foreach (var identifier in EnumerateIdentifierReferences(binary.Right))
                    yield return identifier;
                yield break;

            default:
                yield break;
        }
    }

    /// <summary>
    /// 融合 ORDER BY time 与分页（#214）：有 Fetch 上限时走有界 Top-N，避免全量排序仅取 k 行。
    /// </summary>
    private static SelectExecutionResult ApplyOrderByAndPagination(
        SelectExecutionResult result,
        OrderBySpec? orderBy,
        PaginationSpec? pagination)
    {
        if (orderBy is null)
            return ApplyPagination(result, pagination);

        if (orderBy.Expression is not IdentifierExpression identifier
            || !IsTimePseudoColumn(identifier))
        {
            throw new InvalidOperationException("当前仅支持 ORDER BY time [ASC|DESC]。");
        }

        int timeColumnIndex = -1;
        for (int i = 0; i < result.Columns.Count; i++)
        {
            if (string.Equals(result.Columns[i], "time", StringComparison.Ordinal))
            {
                timeColumnIndex = i;
                break;
            }
        }

        if (timeColumnIndex < 0)
            throw new InvalidOperationException("ORDER BY time 要求 SELECT 结果中包含 time 列。");

        bool descending = orderBy.Direction == SortDirection.Descending;
        var comparer = new TimeColumnComparer(timeColumnIndex, descending);

        var rows = TopN.OrderByThenPaginate(
            result.Rows,
            comparer,
            pagination?.Offset ?? 0,
            pagination?.Fetch,
            SqlSpillCodecs.ReadOnlyRows);
        return new SelectExecutionResult(result.Columns, rows);
    }

    private sealed class TimeColumnComparer(int timeColumnIndex, bool descending)
        : IComparer<IReadOnlyList<object?>>
    {
        public int Compare(IReadOnlyList<object?>? x, IReadOnlyList<object?>? y)
        {
            if (ReferenceEquals(x, y)) return 0;
            if (x is null) return -1;
            if (y is null) return 1;
            int c = RequireOrderByTimestamp(x[timeColumnIndex]).CompareTo(RequireOrderByTimestamp(y[timeColumnIndex]));
            return descending ? -c : c;
        }
    }

    private static long RequireOrderByTimestamp(object? value)
    {
        if (value is long timestamp)
            return timestamp;
        throw new InvalidOperationException("ORDER BY time 要求 time 列为整数时间戳。");
    }

    private static SelectExecutionResult ApplyPagination(SelectExecutionResult result, PaginationSpec? pagination)
    {
        if (pagination is null)
            return result;

        var offset = pagination.Offset;
        if (offset >= result.Rows.Count)
            return new SelectExecutionResult(result.Columns, []);

        long take = pagination.Fetch ?? (result.Rows.Count - offset);
        if (take <= 0)
            return new SelectExecutionResult(result.Columns, []);

        int actualTake = (int)Math.Min(take, result.Rows.Count - offset);
        var slicedRows = result.Rows.Skip(offset).Take(actualTake).ToList();
        return new SelectExecutionResult(result.Columns, slicedRows);
    }

    // ── 投影分类 ───────────────────────────────────────────────────────────

    private enum ProjectionKind
    {
        Time,
        Tag,
        Field,
        Constant,
        Aggregate,
        AggregateExpression,
        Scalar,
        Window,
    }

    private sealed record Projection(
        string ColumnName,
        ProjectionKind Kind,
        MeasurementColumn? Column,
        FunctionCallExpression? Function,
        IScalarFunction? ScalarFunction = null,
        IWindowFunction? WindowFunction = null,
        object? ConstantValue = null,
        SqlExpression? ScalarExpression = null);

    private static IReadOnlyList<Projection> ClassifyProjections(
        IReadOnlyList<SelectItem> items,
        MeasurementSchema schema)
    {
        var result = new List<Projection>(items.Count);
        foreach (var item in items)
        {
            switch (item.Expression)
            {
                case StarExpression:
                    if (item.Alias is not null)
                        throw new InvalidOperationException("'*' 不允许带 alias。");
                    // 展开为 time + 所有 tag 列 + 所有 field 列
                    result.Add(new Projection("time", ProjectionKind.Time, null, null));
                    foreach (var col in schema.Columns)
                        result.Add(new Projection(
                            col.Name,
                            col.Role == MeasurementColumnRole.Tag ? ProjectionKind.Tag : ProjectionKind.Field,
                            col, null));
                    break;

                case IdentifierExpression id:
                    result.Add(BuildIdentifierProjection(id, item.Alias, schema));
                    break;

                case LiteralExpression literal:
                    result.Add(new Projection(
                        item.Alias ?? FormatLiteralColumnName(literal),
                        ProjectionKind.Constant,
                        null,
                        null,
                        ConstantValue: EvaluateLiteral(literal)));
                    break;

                case FunctionCallExpression fn:
                    var kind = FunctionRegistry.GetFunctionKind(fn.Name);
                    if (fn.IsDistinct && kind != FunctionKind.Aggregate)
                        throw new InvalidOperationException($"函数 '{fn.Name}' 不支持 DISTINCT 修饰词。");
                    if (fn.Over is not null)
                    {
                        if (kind != FunctionKind.Window)
                            throw new InvalidOperationException(
                                $"函数 '{fn.Name}' 不是窗口函数，不能使用 OVER (...)。");
                        ValidateWindowSpecification(fn.Over, schema, fn.Name);
                    }
                    if (kind == FunctionKind.Aggregate)
                    {
                        var aggColumnName = item.Alias ?? FormatFunctionColumnName(fn);
                        result.Add(new Projection(aggColumnName, ProjectionKind.Aggregate, null, fn));
                        break;
                    }

                    if (ContainsAggregateCall(fn))
                    {
                        result.Add(new Projection(
                            item.Alias ?? "expression",
                            ProjectionKind.AggregateExpression,
                            null,
                            null,
                            ScalarExpression: fn));
                        break;
                    }

                    if (kind == FunctionKind.Scalar && FunctionRegistry.TryGetScalar(fn.Name, out var scalarFunction))
                    {
                        SqlProjectionExpressionEvaluator.Validate(
                            fn,
                            identifier => IsMeasurementProjectionIdentifier(identifier, schema),
                            "measurement SELECT 投影");
                        var scalarColumnName = item.Alias ?? FormatFunctionColumnName(fn);
                        result.Add(new Projection(
                            scalarColumnName,
                            ProjectionKind.Scalar,
                            null,
                            fn,
                            scalarFunction,
                            ScalarExpression: fn));
                        break;
                    }

                    if (kind == FunctionKind.Window && FunctionRegistry.TryGetWindow(fn.Name, out var windowFunction))
                    {
                        var windowColumnName = item.Alias ?? FormatFunctionColumnName(fn);
                        result.Add(new Projection(
                            windowColumnName, ProjectionKind.Window, null, fn,
                            ScalarFunction: null, WindowFunction: windowFunction));
                        break;
                    }

                    if (kind == FunctionKind.TableValued)
                        throw new InvalidOperationException(
                            $"函数 '{fn.Name}' 已保留给后续里程碑，当前 SELECT 尚不支持。"
                        );

                    throw new InvalidOperationException(
                        $"未知函数 '{fn.Name}'；当前仅支持内置 aggregate/scalar 函数。"
                    );

                case SqlExpression expression when ContainsAggregateCall(expression):
                    result.Add(new Projection(
                        item.Alias ?? "expression",
                        ProjectionKind.AggregateExpression,
                        null,
                        null,
                        ScalarExpression: item.Expression));
                    break;

                case SqlExpression expression:
                    SqlProjectionExpressionEvaluator.Validate(
                        expression,
                        identifier => IsMeasurementProjectionIdentifier(identifier, schema),
                        "measurement SELECT 投影");
                    result.Add(new Projection(
                        item.Alias ?? "expression",
                        ProjectionKind.Scalar,
                        null,
                        null,
                        ScalarExpression: item.Expression));
                    break;

                default:
                    throw new InvalidOperationException(
                        $"不支持的投影表达式类型 '{item.Expression.GetType().Name}'。");
            }
        }
        return result;
    }

    private static void ValidateWindowSpecification(
        WindowSpecification specification,
        MeasurementSchema schema,
        string functionName)
    {
        if (specification.PartitionBy.Count != 0)
            throw new NotSupportedException(
                $"窗口函数 {functionName} 当前仅支持按 measurement series 分区；PARTITION BY 尚未支持。");

        foreach (OrderBySpec orderBy in specification.OrderBy)
        {
            if (orderBy.Expression is not IdentifierExpression identifier
                || !IsTimePseudoColumn(identifier)
                || orderBy.Direction != SortDirection.Ascending)
            {
                throw new NotSupportedException(
                    $"窗口函数 {functionName} 当前仅支持 ORDER BY time ASC。");
            }
        }
    }

    /// <summary>
    /// 判断 measurement 投影中的标识符是否为 time 或已声明的 TAG/FIELD 列。
    /// </summary>
    private static bool IsMeasurementProjectionIdentifier(
        IdentifierExpression identifier,
        MeasurementSchema schema)
        => IsTimePseudoColumn(identifier)
            || schema.TryGetColumn(identifier.Name) is not null;

    private static Projection BuildIdentifierProjection(IdentifierExpression identifier, string? alias, MeasurementSchema schema)
    {
        if (IsTimePseudoColumn(identifier))
            return new Projection(alias ?? "time", ProjectionKind.Time, null, null);

        string name = identifier.Name;
        var col = schema.TryGetColumn(name)
            ?? throw new InvalidOperationException(
                $"SELECT 中引用了未知列 '{name}'。");
        var kind = col.Role == MeasurementColumnRole.Tag ? ProjectionKind.Tag : ProjectionKind.Field;
        return new Projection(alias ?? name, kind, col, null);
    }

    private static bool HasUnsupportedNonAggregateProjection(
        IReadOnlyList<Projection> projections,
        TimeBucketSpec? groupByTime,
        IReadOnlyList<MeasurementColumn> groupByTags)
    {
        foreach (var projection in projections)
        {
            if (projection.Kind is ProjectionKind.Aggregate or ProjectionKind.AggregateExpression)
                continue;

            if (groupByTime is not null && projection.Kind == ProjectionKind.Time)
                continue;

            if (projection.Kind == ProjectionKind.Tag
                && groupByTags.Any(tag => string.Equals(
                    tag.Name, projection.Column!.Name, StringComparison.Ordinal)))
                continue;

            return true;
        }

        return false;
    }

    private static string FormatFunctionColumnName(FunctionCallExpression fn)
    {
        if (fn.IsDistinct)
        {
            if (fn.IsStar)
                return $"{fn.Name.ToLowerInvariant()}(DISTINCT *)";
            if (fn.Arguments.Count == 1 && fn.Arguments[0] is IdentifierExpression distinctId)
                return $"{fn.Name.ToLowerInvariant()}(DISTINCT {distinctId.Name})";
            if (fn.Arguments.Count == 1 && fn.Arguments[0] is LiteralExpression distinctLiteral)
                return $"{fn.Name.ToLowerInvariant()}(DISTINCT {FormatLiteralColumnName(distinctLiteral)})";
            return $"{fn.Name.ToLowerInvariant()}(DISTINCT)";
        }
        if (fn.IsStar) return $"{fn.Name.ToLowerInvariant()}(*)";
        if (fn.Arguments.Count == 1 && fn.Arguments[0] is IdentifierExpression id)
            return $"{fn.Name.ToLowerInvariant()}({id.Name})";
        if (fn.Arguments.Count == 1 && fn.Arguments[0] is LiteralExpression literal)
            return $"{fn.Name.ToLowerInvariant()}({FormatLiteralColumnName(literal)})";
        return fn.Name.ToLowerInvariant();
    }

    private static string FormatLiteralColumnName(LiteralExpression literal) => literal.Kind switch
    {
        SqlLiteralKind.Null => "NULL",
        SqlLiteralKind.Boolean => literal.BooleanValue ? "TRUE" : "FALSE",
        SqlLiteralKind.Integer => literal.IntegerValue.ToString(System.Globalization.CultureInfo.InvariantCulture),
        SqlLiteralKind.Float => literal.FloatValue.ToString(System.Globalization.CultureInfo.InvariantCulture),
        SqlLiteralKind.Decimal => ((double)literal.DecimalValue).ToString(System.Globalization.CultureInfo.InvariantCulture),
        SqlLiteralKind.String => literal.StringValue ?? string.Empty,
        _ => literal.Kind.ToString(),
    };

    // ── 原始模式 ───────────────────────────────────────────────────────────

    /// <summary>
    /// 对没有分页、残差谓词或计算投影的 raw 查询复用流式时间轴合并器。
    /// 单个 series 和单个字段流可直接产生按 time 排序的完整结果，并保留重复点最后值语义。
    /// </summary>
    private static bool TryExecuteSimpleRawStreaming(
        Tsdb tsdb,
        MeasurementSchema schema,
        SelectStatement statement,
        IReadOnlyList<Projection> projections,
        IReadOnlyList<SeriesEntry> matchedSeries,
        WhereClause where,
        out SelectExecutionResult result)
    {
        result = null!;
        if (statement.Pagination is not null
            || statement.OrderByList.Count > 1
            || statement.Distinct
            || statement.Having is not null
            || statement.JoinClauses.Count != 0
            || statement.FromSubquery is not null
            || statement.CommonTableExpressions.Count != 0
            || statement.SetOperationList.Count != 0
            || statement.TableValuedFunction is not null
            || statement.GraphTable is not null
            || where.Residual is not null
            || where.GeoFilters.Count != 0
            || projections.Any(static projection => projection.Kind is not (
                ProjectionKind.Time
                or ProjectionKind.Tag
                or ProjectionKind.Field
                or ProjectionKind.Constant)))
        {
            return false;
        }

        OrderBySpec? orderBy = statement.OrderByList.Count == 0 ? null : statement.OrderByList[0];
        if (orderBy is not null
            && (matchedSeries.Count != 1
                || orderBy.Expression is not IdentifierExpression identifier
                || !IsTimePseudoColumn(identifier)
                || projections.FirstOrDefault(static projection => projection.ColumnName == "time")?.Kind != ProjectionKind.Time
                || projections.Where(static projection => projection.Kind == ProjectionKind.Field)
                    .Select(static projection => projection.Column!.Name)
                    .Distinct(StringComparer.Ordinal).Skip(1).Any()
                || SqlQueryResources.Current?.Options.BlockingOperatorMemoryLimitBytes is not null))
        {
            return false;
        }

        var rawFields = GetRawFields(schema, projections);
        List<IReadOnlyList<object?>> BuildSeriesRows(SeriesEntry series)
        {
            var seriesRows = new List<IReadOnlyList<object?>>();
            foreach (var row in EnumerateSeriesRawRows(
                tsdb, schema, projections, series, where.TimeRange, QueryDirection.Ascending, fieldNames: rawFields))
            {
                SqlExecutor.ThrowIfCancellationRequested();
                seriesRows.Add(row.Values);
            }

            return seriesRows;
        }

        if (orderBy is not null)
        {
            // 使用相同的升序点流选择重复点的最后值。单序列中每个时间戳只有一行，可以原地反转结果。
            var orderedRows = BuildSeriesRows(matchedSeries[0]);
            if (orderBy.Direction == SortDirection.Descending)
                orderedRows.Reverse();
            SqlExecutor.ThrowIfCancellationRequested();
            result = new SelectExecutionResult(
                projections.Select(static projection => projection.ColumnName).ToList(),
                orderedRows);
            return true;
        }

        long estimatedRows = SqlQueryResources.Current?.EstimatedRows ?? matchedSeries.Count;
        var perSeries = SqlParallelExecution.MapOrdered(
            matchedSeries,
            BuildSeriesRows,
            "measurement_scan",
            estimatedRows,
            rawFields.Length > MaxOrderedPointCursors && !HasProjectionKind(projections, ProjectionKind.Field)
                ? "wide_timeline"
                : null);
        var rows = new List<IReadOnlyList<object?>>();
        foreach (var seriesRows in perSeries)
        {
            SqlExecutor.ThrowIfCancellationRequested();
            rows.AddRange(seriesRows);
        }

        result = new SelectExecutionResult(
            projections.Select(static projection => projection.ColumnName).ToList(),
            rows);
        return true;
    }

    /// <summary>
    /// 对简单 raw 查询把有界 LIMIT/OFFSET 下推到跨字段时间轴合并器。
    /// 正序按自然行序或全局 time 排序提前停止；倒序通过 PointQuery latest-N 反向扫描提前停止。
    /// </summary>
    private static bool TryExecuteRawPaginationPushdown(
        Tsdb tsdb,
        MeasurementSchema schema,
        IReadOnlyList<Projection> projections,
        IReadOnlyList<SeriesEntry> matchedSeries,
        WhereClause where,
        OrderBySpec? orderBy,
        PaginationSpec? pagination,
        out SelectExecutionResult result)
    {
        result = null!;
        if (pagination?.Fetch is not long fetch
            || where.Residual is not null
            || where.GeoFilters.Count != 0
            || projections.Any(static projection =>
                projection.Kind is ProjectionKind.Aggregate
                    or ProjectionKind.AggregateExpression
                    or ProjectionKind.Scalar
                    or ProjectionKind.Window))
        {
            return false;
        }

        if (orderBy is not null
            && (orderBy.Expression is not IdentifierExpression orderIdentifier
                || !IsTimePseudoColumn(orderIdentifier)))
        {
            return false;
        }

        var columnNames = projections.Select(static projection => projection.ColumnName).ToList();
        if (orderBy is not null
            && !columnNames.Any(static name =>
                string.Equals(name, "time", StringComparison.Ordinal)))
        {
            throw new InvalidOperationException("ORDER BY time 要求 SELECT 结果中包含 time 列。");
        }

        if (fetch == 0)
        {
            result = new SelectExecutionResult(columnNames, []);
            return true;
        }

        QueryDirection direction = orderBy?.Direction == SortDirection.Descending
            ? QueryDirection.Descending
            : QueryDirection.Ascending;

        IEnumerable<RawRow> rowStream = orderBy is null
            ? EnumerateNaturalRawRows(
                tsdb, schema, projections, matchedSeries, where.TimeRange)
            : EnumerateOrderedRawRows(
                tsdb, schema, projections, matchedSeries, where.TimeRange, direction);

        var rows = new List<IReadOnlyList<object?>>(SqlPagination.InitialCapacity(fetch));
        long skipped = 0;
        foreach (var row in rowStream)
        {
            if (skipped < pagination.Offset)
            {
                skipped++;
                continue;
            }

            if (rows.Count >= fetch)
                break;

            rows.Add(row.Values);
            if (rows.Count >= fetch)
                break;
        }

        result = new SelectExecutionResult(columnNames, rows);
        return true;
    }

    private static IEnumerable<RawRow> EnumerateNaturalRawRows(
        Tsdb tsdb,
        MeasurementSchema schema,
        IReadOnlyList<Projection> projections,
        IReadOnlyList<SeriesEntry> matchedSeries,
        TimeRange range,
        QueryEngine.MeasurementReadView? readView = null,
        IReadOnlyList<string>? fieldNames = null)
    {
        fieldNames ??= GetRawFields(schema, projections);
        foreach (var series in matchedSeries)
        {
            SqlExecutor.ThrowIfCancellationRequested();
            foreach (var row in EnumerateSeriesRawRows(
                tsdb, schema, projections, series, range, QueryDirection.Ascending, readView, fieldNames))
            {
                yield return row;
            }
        }
    }

    private static IEnumerable<RawRow> EnumerateOrderedRawRows(
        Tsdb tsdb,
        MeasurementSchema schema,
        IReadOnlyList<Projection> projections,
        IReadOnlyList<SeriesEntry> matchedSeries,
        TimeRange range,
        QueryDirection direction,
        QueryEngine.MeasurementReadView? readView = null,
        IReadOnlyList<string>? fieldNames = null)
    {
        var enumerators = matchedSeries
            .Select(series => EnumerateSeriesRawRows(
                tsdb, schema, projections, series, range, direction, readView, fieldNames).GetEnumerator())
            .ToArray();
        var comparer = readView is not null && SqlExecutionTelemetry.IsEnabled
            ? new RawRowPriorityComparer()
            : null;
        var queue = new PriorityQueue<int, (long SortTimestamp, int SeriesIndex)>(comparer);

        try
        {
            for (int i = 0; i < enumerators.Length; i++)
            {
                if (enumerators[i].MoveNext())
                    queue.Enqueue(i, RawRowPriority(enumerators[i].Current.Timestamp, i, direction));
                else
                    enumerators[i].Dispose();
            }

            while (queue.TryDequeue(out int seriesIndex, out _))
            {
                SqlExecutor.ThrowIfCancellationRequested();
                var row = enumerators[seriesIndex].Current;
                if (enumerators[seriesIndex].MoveNext())
                {
                    queue.Enqueue(
                        seriesIndex,
                        RawRowPriority(
                            enumerators[seriesIndex].Current.Timestamp,
                            seriesIndex,
                            direction));
                }
                else
                {
                    enumerators[seriesIndex].Dispose();
                }

                yield return row;
            }
        }
        finally
        {
            foreach (var enumerator in enumerators)
                enumerator.Dispose();
            if (comparer is not null)
                SqlExecutionTelemetry.RecordSortComparisons(comparer.Comparisons);
        }
    }

    private sealed class RawRowPriorityComparer : IComparer<(long SortTimestamp, int SeriesIndex)>
    {
        internal long Comparisons { get; private set; }

        public int Compare((long SortTimestamp, int SeriesIndex) left, (long SortTimestamp, int SeriesIndex) right)
        {
            Comparisons++;
            return left.CompareTo(right);
        }
    }

    private static IEnumerable<RawRow> EnumerateSeriesRawRows(
        Tsdb tsdb,
        MeasurementSchema schema,
        IReadOnlyList<Projection> projections,
        SeriesEntry series,
        TimeRange range,
        QueryDirection direction,
        QueryEngine.MeasurementReadView? readView = null,
        IReadOnlyList<string>? fieldNames = null)
    {
        fieldNames ??= GetRawFields(schema, projections);

        if (fieldNames.Count > MaxOrderedPointCursors && !HasProjectionKind(projections, ProjectionKind.Field))
        {
            foreach (var key in EnumerateWideTimeline(tsdb, [series], fieldNames, range, direction, readView))
                yield return new RawRow(key.Timestamp, ProjectRawRow(projections, series, key.Timestamp, null));
            yield break;
        }

        var enumerators = fieldNames
            .Select(fieldName => QueryPointsStream(
                tsdb, series.Id, fieldName, range, direction, readView).GetEnumerator())
            .ToArray();
        var queue = new PriorityQueue<int, (long SortTimestamp, int FieldIndex)>();
        var values = HasProjectionKind(projections, ProjectionKind.Field)
            ? new Dictionary<string, FieldValue>(StringComparer.Ordinal)
            : null;

        try
        {
            for (int i = 0; i < enumerators.Length; i++)
            {
                SqlExecutor.ThrowIfCancellationRequested();
                if (enumerators[i].MoveNext())
                    queue.Enqueue(i, RawRowPriority(enumerators[i].Current.Timestamp, i, direction));
            }

            while (queue.TryPeek(out int firstFieldIndex, out _))
            {
                SqlExecutor.ThrowIfCancellationRequested();
                long timestamp = enumerators[firstFieldIndex].Current.Timestamp;
                values?.Clear();

                while (queue.TryPeek(out int fieldIndex, out _)
                    && enumerators[fieldIndex].Current.Timestamp == timestamp)
                {
                    SqlExecutor.ThrowIfCancellationRequested();
                    queue.Dequeue();
                    if (values is not null)
                        values[fieldNames[fieldIndex]] = enumerators[fieldIndex].Current.Value;
                    if (enumerators[fieldIndex].MoveNext())
                    {
                        queue.Enqueue(
                            fieldIndex,
                            RawRowPriority(
                                enumerators[fieldIndex].Current.Timestamp,
                                fieldIndex,
                                direction));
                    }
                }

                yield return new RawRow(timestamp, ProjectRawRow(projections, series, timestamp, values));
            }
        }
        finally
        {
            foreach (var enumerator in enumerators)
                enumerator.Dispose();
        }
    }

    private static object?[] ProjectRawRow(
        IReadOnlyList<Projection> projections, SeriesEntry series, long timestamp, Dictionary<string, FieldValue>? values)
    {
        var row = new object?[projections.Count];
        for (int i = 0; i < projections.Count; i++)
        {
            var projection = projections[i];
            row[i] = projection.Kind switch
            {
                ProjectionKind.Time => timestamp,
                ProjectionKind.Tag => series.Tags.TryGetValue(
                    projection.Column!.Name, out var tagValue) ? tagValue : null,
                ProjectionKind.Field => values!.TryGetValue(
                    projection.Column!.Name, out var value)
                        ? UnboxFieldValue(projection.Column, value)
                        : null,
                ProjectionKind.Constant => projection.ConstantValue,
                _ => throw new InvalidOperationException(
                    "内部错误：raw 分页下推收到了不支持的投影类型。"),
            };
        }
        return row;
    }

    private static (long SortTimestamp, int SourceIndex) RawRowPriority(
        long timestamp,
        int sourceIndex,
        QueryDirection direction)
        => (direction == QueryDirection.Descending ? ~timestamp : timestamp, sourceIndex);

    private sealed record RawRow(long Timestamp, IReadOnlyList<object?> Values);

    private static SelectExecutionResult ExecuteRaw(
        Tsdb tsdb,
        MeasurementSchema schema,
        IReadOnlyList<Projection> projections,
        IReadOnlyList<SeriesEntry> matchedSeries,
        WhereClause where,
        OrderBySpec? orderBy,
        PaginationSpec? pagination,
        out bool merged)
    {
        merged = false;
        // 预先为每个窗口投影构造 evaluator（只构造一次：参数校验在此完成）。
        var windowEvaluators = new IWindowEvaluator?[projections.Count];
        bool hasWindow = false;
        for (int i = 0; i < projections.Count; i++)
        {
            if (projections[i].Kind == ProjectionKind.Window)
            {
                hasWindow = true;
                windowEvaluators[i] = projections[i].WindowFunction!.CreateEvaluator(
                    projections[i].Function!, schema);
            }
        }
        string? parallelFallbackReason = ContainsUserDefinedFunction(projections, where.Residual)
            ? "user_defined_function"
            : null;

        // 收集 raw 模式中所有需要查询的 field 列（含残差谓词引用的 field 列）。
        var fieldCols = projections
            .Where(p => p.Kind == ProjectionKind.Field)
            .Select(p => p.Column!.Name)
            .Concat(GetScalarFieldDependencies(projections, schema))
            .Concat(windowEvaluators
                .OfType<IWindowEvaluator>()
                .Select(e => e.FieldName)
                .Where(static name => !string.IsNullOrEmpty(name)))
            .Concat(where.GeoFilters.Select(f => f.FieldName))
            .Concat(GetResidualFieldDependencies(where.Residual, schema))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var geoFiltersByField = where.GeoFilters
            .GroupBy(f => f.FieldName, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.Ordinal);

        if (fieldCols.Count == 0 && schema.FieldColumns.Skip(MaxOrderedPointCursors).Any())
            parallelFallbackReason ??= "wide_timeline";

        // 单字段的点流已按时间排列，无需再建时间戳并集和逐点查找表。
        // 标量和自定义函数仍在释放读取租约后求值。
        bool orderedSingleField = hasWindow && where.Residual is null && fieldCols.Count == 1
            && where.GeoFilters.Count == 0 && parallelFallbackReason is null
            && !HasProjectionKind(projections, ProjectionKind.Scalar);
        bool singleFieldCandidate = orderedSingleField
            && SqlQueryResources.Current?.Options.EnableSingleFieldWindowStreaming == true;
        bool useStreamingWindowPath = where.Residual is null
            && CanUseStreamingWindowPath(windowEvaluators, singleFieldCandidate);
        bool streamSingleField = singleFieldCandidate && useStreamingWindowPath;
        long estimatedRows = SqlQueryResources.Current?.EstimatedRows ?? matchedSeries.Count;

        IReadOnlyList<IReadOnlyList<object?>> BuildSeriesRows(SeriesEntry series)
        {
            var seriesRows = new List<IReadOnlyList<object?>>();
            if (streamSingleField)
            {
                AppendSingleFieldWindowRows(seriesRows, projections, windowEvaluators, series,
                    QueryPointsStream(tsdb, series.Id, fieldCols[0], where.TimeRange),
                    (int)Math.Clamp(estimatedRows / matchedSeries.Count, 16, MaxWindowBatchPoints));
                return seriesRows;
            }

            var fieldLookups = new Dictionary<string, Dictionary<long, FieldValue>>(StringComparer.Ordinal);
            IEnumerable<long> timestamps;
            if (fieldCols.Count == 0)
            {
                timestamps = EnumerateSeriesTimestamps(tsdb, schema, series, where.TimeRange);
            }
            else
            {
                // 显式字段仍按目标字段的时间戳并集对齐，缺失字段输出 null。
                var timestampSet = new SortedSet<long>();
                foreach (var fname in fieldCols)
                {
                    SqlExecutor.ThrowIfCancellationRequested();
                    geoFiltersByField.TryGetValue(fname, out var geoFilters);
                    var lookup = new Dictionary<long, FieldValue>();
                    foreach (var point in QueryPointsStream(tsdb, series.Id, fname, where.TimeRange, geoFilters))
                    {
                        SqlExecutor.ThrowIfCancellationRequested();
                        timestampSet.Add(point.Timestamp);
                        lookup[point.Timestamp] = point.Value;
                    }
                    fieldLookups[fname] = lookup;
                }
                if (timestampSet.Count == 0)
                    return seriesRows;
                timestamps = timestampSet;
            }

            if (useStreamingWindowPath)
            {
                AppendStreamingRawRows(seriesRows, projections, windowEvaluators, timestamps, series, fieldLookups);
            }
            else
            {
                AppendMaterializedRawRows(seriesRows, projections, windowEvaluators, timestamps, series, fieldLookups, where.Residual);
            }

            return seriesRows;
        }

        var perSeries = SqlParallelExecution.MapOrdered(
            matchedSeries,
            BuildSeriesRows,
            "measurement_scan",
            estimatedRows,
            parallelFallbackReason);
        // 通用执行器的 SortedSet 与单字段点流均提供有序且无重复的序列。
        if (orderedSingleField && orderBy is not null
            && TryMergeWindowSeries(perSeries, projections, orderBy, pagination, out var ordered))
        {
            merged = true;
            return new SelectExecutionResult(projections.Select(p => p.ColumnName).ToList(), ordered);
        }
        if (streamSingleField && perSeries.Count == 1)
        {
            SqlExecutor.ThrowIfCancellationRequested();
            return new SelectExecutionResult(projections.Select(p => p.ColumnName).ToList(), perSeries[0]);
        }
        var rows = new List<IReadOnlyList<object?>>(perSeries.Sum(static value => value.Count));
        foreach (var seriesRows in perSeries)
        {
            SqlExecutor.ThrowIfCancellationRequested();
            rows.AddRange(seriesRows);
        }

        var columnNames = projections.Select(p => p.ColumnName).ToList();
        return new SelectExecutionResult(columnNames, rows);
    }

    // 每个单字段点流的时间戳严格递增，按原序列下标决胜，与原拼接后的稳定排序相同。
    private static bool TryMergeWindowSeries(
        IReadOnlyList<IReadOnlyList<IReadOnlyList<object?>>> series,
        IReadOnlyList<Projection> projections,
        OrderBySpec orderBy,
        PaginationSpec? pagination,
        out IReadOnlyList<IReadOnlyList<object?>> rows)
    {
        rows = [];
        if (series.Count is 0 or > MaxOrderedPointCursors
            || orderBy.Expression is not IdentifierExpression identifier || !IsTimePseudoColumn(identifier)
            || SqlQueryResources.Current is not { } resources
            || resources.Options.BlockingOperatorMemoryLimitBytes.HasValue || resources.Options.SortSpillMaxBytes.HasValue)
            return false;
        int time = 0;
        while (time < projections.Count && projections[time].ColumnName != "time")
            time++;
        if (time == projections.Count || projections[time].Kind != ProjectionKind.Time)
            return false;

        // 窗口已逐序列完整求值。只物化最终页，先按实际行数裁剪，避免 Int64 OFFSET + FETCH 溢出。
        resources.ThrowIfCancellationRequested();
        int total = series.Sum(static source => source.Count);
        long offset = pagination?.Offset ?? 0;
        long? fetch = pagination?.Fetch;
        if (offset >= total || fetch == 0)
            return true;
        int start = (int)offset;
        int take = (int)Math.Min(fetch ?? total, total - start);
        bool descending = orderBy.Direction == SortDirection.Descending;
        if (series.Count == 1)
        {
            if (!descending && take == total)
            {
                rows = series[0];
                return true;
            }
            var page = new IReadOnlyList<object?>[take];
            for (int i = 0; i < take; i++)
            {
                resources.ThrowIfCancellationRequested();
                page[i] = series[0][descending ? total - 1 - start - i : start + i];
            }
            rows = page;
            return true;
        }

        // 临时队列和游标独立计费，预算不足时走原排序器。
        using var reservation = resources.CreateReservation();
        if (!reservation.TryReserve(512 + 64L * series.Count))
            return false;
        var comparer = SqlExecutionTelemetry.IsEnabled ? new RawRowPriorityComparer() : null;
        var queue = new PriorityQueue<(int Series, int Index), (long SortTimestamp, int SeriesIndex)>(series.Count, comparer);
        var direction = descending ? QueryDirection.Descending : QueryDirection.Ascending;
        for (int i = 0; i < series.Count; i++)
        {
            int count = series[i].Count;
            if (count != 0)
                Enqueue(i, descending ? count - 1 : 0);
        }

        var result = new IReadOnlyList<object?>[take];
        int end = start + take;
        for (int i = 0; i < end; i++)
        {
            resources.ThrowIfCancellationRequested();
            var (source, index) = queue.Dequeue();
            if (i >= start)
                result[i - start] = series[source][index];
            if (i + 1 == end)
                break;
            int next = index + (descending ? -1 : 1);
            if ((uint)next < (uint)series[source].Count)
                Enqueue(source, next);
        }
        if (comparer is not null)
            SqlExecutionTelemetry.RecordSortComparisons(comparer.Comparisons);
        rows = result;
        return true;

        void Enqueue(int source, int index)
        {
            long timestamp = RequireOrderByTimestamp(series[source][index][time]);
            queue.Enqueue((source, index), RawRowPriority(timestamp, source, direction));
        }
    }

    private static void RecordEstimatedRows(Tsdb tsdb, SelectStatement statement)
    {
        try
        {
            SqlExplainExecutionResult estimate = SqlExplainPlanner.Explain(null, tsdb, statement);
            SqlExecutionTelemetry.RecordEstimatedRows(Math.Max(0, estimate.EstimatedScannedRows));
        }
        catch (InvalidOperationException)
        {
            // 估算失败不应改变查询语义；该查询仍可按串行路径执行并记录实际行数。
        }
        catch (NotSupportedException)
        {
            // 某些扩展算子没有统一成本模型，跳过估算即可。
        }
    }

    private static bool ContainsUserDefinedFunction(SelectStatement statement)
    {
        UserFunctionRegistry? functions = UserFunctionRegistry.Current;
        if (functions is null)
            return false;

        foreach (SelectItem projection in statement.Projections)
            if (ContainsUserDefinedFunction(projection.Expression, functions))
                return true;
        if (statement.Where is not null && ContainsUserDefinedFunction(statement.Where, functions))
            return true;
        foreach (SqlExpression expression in statement.GroupBy)
            if (ContainsUserDefinedFunction(expression, functions))
                return true;
        if (statement.Having is not null && ContainsUserDefinedFunction(statement.Having, functions))
            return true;
        foreach (OrderBySpec orderBy in statement.OrderByList)
            if (ContainsUserDefinedFunction(orderBy.Expression, functions))
                return true;
        if (statement.TableValuedFunction is not null
            && ContainsUserDefinedFunction(statement.TableValuedFunction, functions))
            return true;
        foreach (JoinClause join in statement.JoinClauses)
        {
            if (ContainsUserDefinedFunction(join.On, functions)
                || (join.Subquery is not null && ContainsUserDefinedFunction(join.Subquery)))
                return true;
        }
        if (statement.FromSubquery is not null && ContainsUserDefinedFunction(statement.FromSubquery))
            return true;
        if (statement.GraphTable is { } graph)
        {
            if (graph.Predicate is not null && ContainsUserDefinedFunction(graph.Predicate, functions))
                return true;
            foreach (SelectItem column in graph.Columns)
                if (ContainsUserDefinedFunction(column.Expression, functions))
                    return true;
        }
        return statement.UnionStatements.Any(ContainsUserDefinedFunction);
    }

    private static bool ContainsUserDefinedFunction(
        IReadOnlyList<Projection> projections,
        SqlExpression? residual)
    {
        UserFunctionRegistry? functions = UserFunctionRegistry.Current;
        if (functions is null)
            return false;
        foreach (Projection projection in projections)
            if ((projection.Function is not null
                    && ContainsUserDefinedFunction(projection.Function, functions))
                || (projection.ScalarExpression is not null
                    && ContainsUserDefinedFunction(projection.ScalarExpression, functions)))
                return true;
        return residual is not null && ContainsUserDefinedFunction(residual, functions);
    }

    private static bool ContainsUserDefinedFunction(
        SqlExpression expression,
        UserFunctionRegistry functions)
    {
        if (expression is FunctionCallExpression call
            && (functions.TryGetScalar(call.Name, out _)
                || functions.TryGetWindow(call.Name, out _)
                || functions.TryGetAggregate(call.Name, out _)))
            return true;

        return expression switch
        {
            FunctionCallExpression functionCall => functionCall.Arguments.Any(argument =>
                ContainsUserDefinedFunction(argument, functions)),
            NamedArgumentExpression named => ContainsUserDefinedFunction(named.Value, functions),
            UnaryExpression unary => ContainsUserDefinedFunction(unary.Operand, functions),
            BinaryExpression binary => ContainsUserDefinedFunction(binary.Left, functions)
                || ContainsUserDefinedFunction(binary.Right, functions),
            InExpression inExpression => ContainsUserDefinedFunction(inExpression.Value, functions)
                || inExpression.Values.Any(value => ContainsUserDefinedFunction(value, functions))
                || (inExpression.Subquery is not null && ContainsUserDefinedFunction(inExpression.Subquery)),
            IsNullExpression isNull => ContainsUserDefinedFunction(isNull.Operand, functions),
            ExistsExpression exists => ContainsUserDefinedFunction(exists.Select),
            SubqueryExpression subquery => ContainsUserDefinedFunction(subquery.Select),
            CaseExpression caseExpression => caseExpression.WhenClauses.Any(clause =>
                    ContainsUserDefinedFunction(clause.Condition, functions)
                    || ContainsUserDefinedFunction(clause.Result, functions))
                || (caseExpression.Else is not null
                    && ContainsUserDefinedFunction(caseExpression.Else, functions)),
            _ => false,
        };
    }

    private static bool CanUseStreamingWindowPath(
        IReadOnlyList<IWindowEvaluator?> windowEvaluators, bool singleFieldCandidate)
    {
        for (int i = 0; i < windowEvaluators.Count; i++)
        {
            if (windowEvaluators[i] is not null and not IWindowStreamingEvaluator)
                return false;
            // 新增的差分状态只用于单字段点流，避免改变原有多字段和扩展函数的求值顺序。
            if (!singleFieldCandidate && windowEvaluators[i] is DifferenceEvaluator or DerivativeEvaluator)
                return false;
        }

        return true;
    }

    private static IWindowState?[] CreateWindowStates(IReadOnlyList<IWindowEvaluator?> windowEvaluators)
    {
        var windowStates = new IWindowState?[windowEvaluators.Count];
        for (int i = 0; i < windowEvaluators.Count; i++)
        {
            if (windowEvaluators[i] is IWindowStreamingEvaluator streaming)
                windowStates[i] = streaming.CreateState();
        }
        return windowStates;
    }

    private const int MaxWindowBatchPoints = 8192;

    private static void AppendSingleFieldWindowRows(
        List<IReadOnlyList<object?>> rows,
        IReadOnlyList<Projection> projections,
        IReadOnlyList<IWindowEvaluator?> evaluators,
        SeriesEntry series,
        IEnumerable<DataPoint> points,
        int batchSize)
    {
        SqlExecutor.ThrowIfCancellationRequested();
        using var cursor = points.GetEnumerator();
        if (!cursor.MoveNext())
            return;

        var states = CreateWindowStates(evaluators);
        // 先读取有界批次，再分配输出行。最后一次 MoveNext 返回 false 时点流已释放租约。
        // 只保留一个尚未确定末值的时间戳，不按批次重置窗口。
        var batch = System.Buffers.ArrayPool<DataPoint>.Shared.Rent(batchSize);
        try
        {
            DataPoint pending = cursor.Current;
            int count = 0;
            while (cursor.MoveNext())
            {
                SqlExecutor.ThrowIfCancellationRequested();
                DataPoint next = cursor.Current;
                if (next.Timestamp != pending.Timestamp)
                {
                    batch[count++] = pending;
                    if (count == batchSize)
                    {
                        AppendBatch(count);
                        count = 0;
                    }
                }
                pending = next;
            }
            batch[count++] = pending;
            AppendBatch(count);
        }
        finally
        {
            System.Buffers.ArrayPool<DataPoint>.Shared.Return(batch, clearArray: true);
        }

        void AppendBatch(int count)
        {
            SqlExecutor.ThrowIfCancellationRequested();
            rows.EnsureCapacity(checked(rows.Count + count));
            for (int index = 0; index < count; index++)
            {
                SqlExecutor.ThrowIfCancellationRequested();
                ref readonly var point = ref batch[index];
                var row = new object?[projections.Count];
                for (int i = 0; i < row.Length; i++)
                {
                    var p = projections[i];
                    row[i] = p.Kind switch
                    {
                        ProjectionKind.Time => point.Timestamp,
                        ProjectionKind.Tag => series.Tags.TryGetValue(p.Column!.Name, out var tag) ? tag : null,
                        ProjectionKind.Field => UnboxFieldValue(p.Column!, point.Value),
                        ProjectionKind.Constant => p.ConstantValue,
                        ProjectionKind.Window => states[i]!.Update(point.Timestamp,
                            string.IsNullOrEmpty(evaluators[i]!.FieldName) ? null : point.Value).ToObject(),
                        _ => throw new InvalidOperationException("单字段窗口不支持该投影类型。"),
                    };
                }
                rows.Add(row);
            }
        }
    }

    private static void AppendStreamingRawRows(
        List<IReadOnlyList<object?>> rows,
        IReadOnlyList<Projection> projections,
        IReadOnlyList<IWindowEvaluator?> windowEvaluators,
        IEnumerable<long> timestampSet,
        SeriesEntry series,
        Dictionary<string, Dictionary<long, FieldValue>> fieldLookups)
    {
        var windowStates = CreateWindowStates(windowEvaluators);

        foreach (long ts in timestampSet)
        {
            SqlExecutor.ThrowIfCancellationRequested();
            var row = new object?[projections.Count];
            for (int i = 0; i < projections.Count; i++)
            {
                var p = projections[i];
                row[i] = p.Kind switch
                {
                    ProjectionKind.Time => ts,
                    ProjectionKind.Tag => series.Tags.TryGetValue(p.Column!.Name, out var tagVal) ? tagVal : null,
                    ProjectionKind.Field => fieldLookups[p.Column!.Name].TryGetValue(ts, out var v)
                        ? UnboxFieldValue(p.Column, v)
                        : null,
                    ProjectionKind.Constant => p.ConstantValue,
                    ProjectionKind.Scalar => EvaluateScalarProjection(p, ts, series, fieldLookups),
                    ProjectionKind.Window => EvaluateStreamingWindowProjection(
                        windowEvaluators[i]!, windowStates[i]!, ts, fieldLookups),
                    _ => throw new InvalidOperationException("内部错误：不应在 raw 模式出现聚合投影。"),
                };
            }
            rows.Add(row);
        }
    }

    private static object? EvaluateStreamingWindowProjection(
        IWindowEvaluator evaluator,
        IWindowState state,
        long timestamp,
        IReadOnlyDictionary<string, Dictionary<long, FieldValue>> fieldLookups)
    {
        FieldValue? input = fieldLookups.TryGetValue(evaluator.FieldName, out var lookup)
            && lookup.TryGetValue(timestamp, out var value)
                ? value
                : null;

        return state.Update(timestamp, input).ToObject();
    }

    private static void AppendMaterializedRawRows(
        List<IReadOnlyList<object?>> rows,
        IReadOnlyList<Projection> projections,
        IReadOnlyList<IWindowEvaluator?> windowEvaluators,
        IEnumerable<long> timestampSet,
        SeriesEntry series,
        Dictionary<string, Dictionary<long, FieldValue>> fieldLookups,
        SqlExpression? residual)
    {
        var timestamps = timestampSet.ToArray();
        if (timestamps.Length == 0)
            return;

        // 为每个窗口投影预计算输出（与 timestamps 数组同长度，逐行对齐）。
        // 数值型 evaluator 优先走 double[] typed 输出，避免先构造 object?[] 造成每行装箱。
        var windowOutputs = new WindowProjectionOutput?[projections.Count];
        for (int i = 0; i < projections.Count; i++)
        {
            var evaluator = windowEvaluators[i];
            if (evaluator is null) continue;

            var alignedValues = new FieldValue?[timestamps.Length];
            if (fieldLookups.TryGetValue(evaluator.FieldName, out var lookup))
            {
                for (int row = 0; row < timestamps.Length; row++)
                {
                    if (lookup.TryGetValue(timestamps[row], out var v))
                        alignedValues[row] = v;
                }
            }

            windowOutputs[i] = evaluator is IWindowDoubleEvaluator doubleEvaluator
                ? WindowProjectionOutput.FromDouble(doubleEvaluator.ComputeDouble(timestamps, alignedValues))
                : WindowProjectionOutput.FromObject(evaluator.Compute(timestamps, alignedValues));
        }

        for (int rowIdx = 0; rowIdx < timestamps.Length; rowIdx++)
        {
            SqlExecutor.ThrowIfCancellationRequested();
            long ts = timestamps[rowIdx];

            // #217：残差谓词逐点过滤——仅保留在该时间戳上确定为 TRUE 的行。
            if (residual is not null && !ResidualHoldsAtPoint(residual, ts, series, fieldLookups))
                continue;

            var row = new object?[projections.Count];
            for (int i = 0; i < projections.Count; i++)
            {
                var p = projections[i];
                row[i] = p.Kind switch
                {
                    ProjectionKind.Time => ts,
                    ProjectionKind.Tag => series.Tags.TryGetValue(p.Column!.Name, out var tagVal) ? tagVal : null,
                    ProjectionKind.Field => fieldLookups[p.Column!.Name].TryGetValue(ts, out var v)
                        ? UnboxFieldValue(p.Column, v)
                        : null,
                    ProjectionKind.Constant => p.ConstantValue,
                    ProjectionKind.Scalar => EvaluateScalarProjection(p, ts, series, fieldLookups),
                    ProjectionKind.Window => windowOutputs[i]!.GetValue(rowIdx),
                    _ => throw new InvalidOperationException("内部错误：不应在 raw 模式出现聚合投影。"),
                };
            }
            rows.Add(row);
        }
    }

    private sealed class WindowProjectionOutput
    {
        private readonly object?[]? _objectValues;
        private readonly WindowDoubleOutput? _doubleValues;

        private WindowProjectionOutput(object?[] objectValues)
        {
            _objectValues = objectValues;
        }

        private WindowProjectionOutput(WindowDoubleOutput doubleValues)
        {
            _doubleValues = doubleValues;
        }

        public static WindowProjectionOutput FromObject(object?[] values)
        {
            ArgumentNullException.ThrowIfNull(values);
            return new WindowProjectionOutput(values);
        }

        public static WindowProjectionOutput FromDouble(WindowDoubleOutput values)
        {
            ArgumentNullException.ThrowIfNull(values);
            return new WindowProjectionOutput(values);
        }

        public object? GetValue(int rowIndex)
        {
            if (_doubleValues is { } typed)
                return typed.TryGetValue(rowIndex, out double value) ? value : null;

            return _objectValues![rowIndex];
        }
    }

    /// <summary>
    /// 汇总全部 measurement 标量投影依赖的 FIELD 列名。
    /// </summary>
    private static IEnumerable<string> GetScalarFieldDependencies(
        IReadOnlyList<Projection> projections,
        MeasurementSchema schema)
    {
        foreach (var projection in projections)
        {
            if (projection.Kind != ProjectionKind.Scalar)
                continue;

            var expression = projection.ScalarExpression ?? projection.Function;
            if (expression is null)
                continue;

            foreach (var fieldName in GetScalarFieldDependencies(expression, schema))
                yield return fieldName;
        }
    }

    /// <summary>
    /// 收集 measurement 标量投影真正依赖的 FIELD，并在扫描前拒绝未知列；TAG 与 time 不触发字段读取。
    /// </summary>
    private static IEnumerable<string> GetScalarFieldDependencies(
        SqlExpression expression,
        MeasurementSchema schema)
    {
        switch (expression)
        {
            case IdentifierExpression id:
                if (IsTimePseudoColumn(id))
                    yield break;

                var column = schema.TryGetColumn(id.Name)
                    ?? throw new InvalidOperationException($"SELECT 中引用了未知列 '{id.Name}'。");
                if (column.Role == MeasurementColumnRole.Field)
                    yield return column.Name;
                yield break;
            case FunctionCallExpression fn:
                foreach (var arg in fn.Arguments)
                    foreach (var fieldName in GetScalarFieldDependencies(arg, schema))
                        yield return fieldName;
                yield break;
            case CastExpression cast:
                foreach (var fieldName in GetScalarFieldDependencies(cast.Operand, schema))
                    yield return fieldName;
                yield break;
            case UnaryExpression unary:
                foreach (var fieldName in GetScalarFieldDependencies(unary.Operand, schema))
                    yield return fieldName;
                yield break;
            case BinaryExpression binary:
                foreach (var fieldName in GetScalarFieldDependencies(binary.Left, schema))
                    yield return fieldName;
                foreach (var fieldName in GetScalarFieldDependencies(binary.Right, schema))
                    yield return fieldName;
                yield break;
            case CaseExpression caseExpression:
                foreach (var clause in caseExpression.WhenClauses)
                {
                    foreach (var fieldName in GetScalarFieldDependencies(clause.Condition, schema))
                        yield return fieldName;
                    foreach (var fieldName in GetScalarFieldDependencies(clause.Result, schema))
                        yield return fieldName;
                }
                if (caseExpression.Else is not null)
                {
                    foreach (var fieldName in GetScalarFieldDependencies(caseExpression.Else, schema))
                        yield return fieldName;
                }
                yield break;
            case IsNullExpression isNull:
                foreach (var fieldName in GetScalarFieldDependencies(isNull.Operand, schema))
                    yield return fieldName;
                yield break;
            case InExpression inExpression:
                foreach (var fieldName in GetScalarFieldDependencies(inExpression.Value, schema))
                    yield return fieldName;
                foreach (var value in inExpression.Values)
                    foreach (var fieldName in GetScalarFieldDependencies(value, schema))
                        yield return fieldName;
                yield break;
            default:
                yield break;
        }
    }

    /// <summary>
    /// 收集残差谓词引用的 field 列名（#217）——这些列需查询进 fieldLookups 供逐点求值。
    /// 只产出 schema 中确实是 FIELD 角色的列；tag 列（常量于 SeriesEntry）与 <c>time</c> 不产出。
    /// </summary>
    private static IEnumerable<string> GetResidualFieldDependencies(SqlExpression? residual, MeasurementSchema schema)
    {
        if (residual is null)
            yield break;

        foreach (var identifier in CollectIdentifiers(residual))
        {
            if (IsTimePseudoColumn(identifier))
                continue;
            string name = identifier.Name;
            if (schema.TryGetColumn(name) is { Role: MeasurementColumnRole.Field })
                yield return name;
        }
    }

    /// <summary>递归收集表达式中出现的全部标识符名（含残差可能出现的 IS NULL / IN / NOT / 比较等节点）。</summary>
    private static IEnumerable<IdentifierExpression> CollectIdentifiers(SqlExpression expression)
    {
        switch (expression)
        {
            case IdentifierExpression id:
                yield return id;
                yield break;
            case BinaryExpression binary:
                foreach (var n in CollectIdentifiers(binary.Left)) yield return n;
                foreach (var n in CollectIdentifiers(binary.Right)) yield return n;
                yield break;
            case UnaryExpression unary:
                foreach (var n in CollectIdentifiers(unary.Operand)) yield return n;
                yield break;
            case CastExpression cast:
                foreach (var n in CollectIdentifiers(cast.Operand)) yield return n;
                yield break;
            case IsNullExpression isNull:
                foreach (var n in CollectIdentifiers(isNull.Operand)) yield return n;
                yield break;
            case InExpression inExpr:
                foreach (var n in CollectIdentifiers(inExpr.Value)) yield return n;
                foreach (var item in inExpr.Values)
                    foreach (var n in CollectIdentifiers(item)) yield return n;
                yield break;
            case FunctionCallExpression fn:
                foreach (var arg in fn.Arguments)
                    foreach (var n in CollectIdentifiers(arg)) yield return n;
                yield break;
            case CaseExpression caseExpression:
                foreach (var clause in caseExpression.WhenClauses)
                {
                    foreach (var n in CollectIdentifiers(clause.Condition)) yield return n;
                    foreach (var n in CollectIdentifiers(clause.Result)) yield return n;
                }
                if (caseExpression.Else is not null)
                    foreach (var n in CollectIdentifiers(caseExpression.Else)) yield return n;
                yield break;
            default:
                yield break;
        }
    }

    private static readonly Dictionary<string, Dictionary<long, FieldValue>> EmptyResidualLookups =
        new(StringComparer.Ordinal);

    /// <summary>为某 series 构建残差引用 field 列的 ts→FieldValue 查表，供聚合路径逐点残差求值（#217）。</summary>
    private static Dictionary<string, Dictionary<long, FieldValue>> BuildResidualLookups(
        Tsdb tsdb,
        SeriesEntry series,
        TimeRange timeRange,
        IReadOnlyList<string> residualFieldCols)
    {
        // #284：无残差谓词时 residualFieldCols 恒空——短路掉 per-(series,spec) 空字典分配，返回共享只读空表。
        if (residualFieldCols.Count == 0)
            return EmptyResidualLookups;

        var lookups = new Dictionary<string, Dictionary<long, FieldValue>>(StringComparer.Ordinal);
        foreach (var fname in residualFieldCols)
        {
            SqlExecutor.ThrowIfCancellationRequested();
            var pts = QueryPoints(tsdb, series.Id, fname, timeRange);
            var dict = new Dictionary<long, FieldValue>(pts.Count);
            foreach (var dp in pts)
            {
                SqlExecutor.ThrowIfCancellationRequested();
                dict[dp.Timestamp] = dp.Value;
            }
            lookups[fname] = dict;
        }
        return lookups;
    }

    /// <summary>
    /// 收集某 series 上残差 WHERE 谓词逐点求值确定为 TRUE 的时间戳集合（#219 值定向 DELETE 复用）。
    /// 语义与 #217 物化路径完全一致：tag/time 已由 <paramref name="where"/> 下推过滤，此处只对时间窗内
    /// 所有 field 列出现过的时间戳并集逐点求值残差三值 Kleene，仅保留确定 TRUE 的时刻。
    /// </summary>
    internal static IReadOnlyList<long> CollectResidualMatchedTimestamps(
        Tsdb tsdb,
        MeasurementSchema schema,
        SeriesEntry series,
        WhereClause where)
    {
        if (where.Residual is null)
            throw new InvalidOperationException("内部错误：无残差谓词时不应走逐点匹配路径。");

        var residualFieldCols = GetResidualFieldDependencies(where.Residual, schema)
            .Distinct(StringComparer.Ordinal).ToList();
        var residualLookups = BuildResidualLookups(tsdb, series, where.TimeRange, residualFieldCols);

        // 时间窗内该 series 所有 field 列写过的时间戳并集 = 候选行/时刻集合。
        var candidateTimestamps = new HashSet<long>();
        foreach (var col in schema.FieldColumns)
        {
            var geoFilters = where.GeoFilters
                .Where(f => string.Equals(f.FieldName, col.Name, StringComparison.Ordinal))
                .ToArray();
            foreach (var dp in QueryPoints(tsdb, series.Id, col.Name, where.TimeRange, geoFilters))
            {
                SqlExecutor.ThrowIfCancellationRequested();
                candidateTimestamps.Add(dp.Timestamp);
            }
        }

        var matched = new List<long>();
        foreach (var ts in candidateTimestamps)
        {
            if (ResidualHoldsAtPoint(where.Residual, ts, series, residualLookups))
                matched.Add(ts);
        }
        return matched;
    }

    /// <summary>
    /// 校验残差谓词只引用已知列（time / tag / field）。DELETE 用它在无数据时也能对未知列硬报错，
    /// 而非静默零删除（逐点路径在无候选点时不会触发未知列错误）。
    /// </summary>
    internal static void ValidateResidualColumns(SqlExpression residual, MeasurementSchema schema)
    {
        foreach (var identifier in CollectIdentifiers(residual))
        {
            if (IsTimePseudoColumn(identifier))
                continue;
            string name = identifier.Name;
            if (schema.TryGetColumn(name) is null)
                throw new InvalidOperationException($"WHERE 中引用了未知列 '{name}'。");
        }
    }

    private static object? EvaluateScalarProjection(
        Projection projection,
        long timestamp,
        SeriesEntry series,
        IReadOnlyDictionary<string, Dictionary<long, FieldValue>> fieldLookups)
    {
        var expression = projection.ScalarExpression ?? projection.Function
            ?? throw new InvalidOperationException("内部错误：缺少标量投影表达式。");
        return EvaluateScalarArgument(expression, timestamp, series, fieldLookups);
    }

    /// <summary>
    /// 使用共享投影求值器计算当前 measurement 行上的标量表达式。
    /// </summary>
    private static object? EvaluateScalarArgument(
        SqlExpression expression,
        long timestamp,
        SeriesEntry series,
        IReadOnlyDictionary<string, Dictionary<long, FieldValue>> fieldLookups)
        => SqlProjectionExpressionEvaluator.Evaluate(
            expression,
            identifier => ResolveMeasurementProjectionIdentifier(
                identifier, timestamp, series, fieldLookups),
            "measurement SELECT 投影");

    /// <summary>
    /// 从当前 measurement 行解析 time、TAG 和 FIELD 标识符；稀疏 FIELD 在当前时刻缺值时返回 NULL。
    /// </summary>
    private static object? ResolveMeasurementProjectionIdentifier(
        IdentifierExpression identifier,
        long timestamp,
        SeriesEntry series,
        IReadOnlyDictionary<string, Dictionary<long, FieldValue>> fieldLookups)
    {
        if (IsTimePseudoColumn(identifier))
            return timestamp;
        if (series.Tags.TryGetValue(identifier.Name, out var tagValue))
            return tagValue;
        if (fieldLookups.TryGetValue(identifier.Name, out var values))
            return values.TryGetValue(timestamp, out var value) ? UnboxFieldValue(value) : null;
        if (fieldLookups.ContainsKey(identifier.Name))
            return null;
        throw new InvalidOperationException($"SELECT 中引用了未知列 '{identifier.Name}'。");
    }

    private static bool IsTimePseudoColumn(IdentifierExpression identifier)
        => !identifier.IsQuoted
            && string.Equals(identifier.Name, "time", StringComparison.OrdinalIgnoreCase);

    // ── 残差谓词逐点求值（#217，三值 Kleene 逻辑）──────────────────────────────

    /// <summary>
    /// 在某数据点 (timestamp) 上求值残差 WHERE 谓词，仅当结果确定为 TRUE 时保留该点；
    /// UNKNOWN（NULL 传播）与 FALSE 一样丢弃（与 #197 关系路径三值语义一致）。
    /// </summary>
    private static bool ResidualHoldsAtPoint(
        SqlExpression residual,
        long timestamp,
        SeriesEntry series,
        IReadOnlyDictionary<string, Dictionary<long, FieldValue>> fieldLookups)
        => EvaluateResidualKleene(residual, timestamp, series, fieldLookups) == true;

    private static bool? EvaluateResidualKleene(
        SqlExpression expression,
        long timestamp,
        SeriesEntry series,
        IReadOnlyDictionary<string, Dictionary<long, FieldValue>> fieldLookups)
    {
        switch (expression)
        {
            case BinaryExpression binary:
                if (binary.Operator == SqlBinaryOperator.And)
                {
                    var l = EvaluateResidualKleene(binary.Left, timestamp, series, fieldLookups);
                    if (l == false) return false;
                    var r = EvaluateResidualKleene(binary.Right, timestamp, series, fieldLookups);
                    if (r == false) return false;
                    return l is null || r is null ? null : true;
                }
                if (binary.Operator == SqlBinaryOperator.Or)
                {
                    var l = EvaluateResidualKleene(binary.Left, timestamp, series, fieldLookups);
                    if (l == true) return true;
                    var r = EvaluateResidualKleene(binary.Right, timestamp, series, fieldLookups);
                    if (r == true) return true;
                    return l is null || r is null ? null : false;
                }
                if (IsComparisonOperator(binary.Operator))
                    return EvaluateResidualComparison(binary, timestamp, series, fieldLookups);
                break;

            case UnaryExpression { Operator: SqlUnaryOperator.Not } notExpr:
                {
                    var operand = EvaluateResidualKleene(notExpr.Operand, timestamp, series, fieldLookups);
                    return operand is null ? null : !operand;
                }

            case IsNullExpression isNull:
                {
                    var isNullValue = EvaluateScalarArgument(isNull.Operand, timestamp, series, fieldLookups) is null;
                    return isNull.Negated ? !isNullValue : isNullValue;
                }

            case InExpression inExpr:
                return EvaluateResidualIn(inExpr, timestamp, series, fieldLookups);
        }

        var value = EvaluateScalarArgument(expression, timestamp, series, fieldLookups);
        if (value is null)
            return null;
        if (value is bool b)
            return b;
        throw new InvalidOperationException("WHERE 残差谓词必须计算为布尔值。");
    }

    private static bool? EvaluateResidualComparison(
        BinaryExpression binary,
        long timestamp,
        SeriesEntry series,
        IReadOnlyDictionary<string, Dictionary<long, FieldValue>> fieldLookups)
    {
        var left = EvaluateScalarArgument(binary.Left, timestamp, series, fieldLookups);
        var right = EvaluateScalarArgument(binary.Right, timestamp, series, fieldLookups);

        // 三值逻辑：任一操作数为 NULL，比较结果为 UNKNOWN。检测 NULL 用 IS [NOT] NULL。
        if (left is null || right is null)
            return null;

        int? compare = CompareResidualValues(left, right);
        return binary.Operator switch
        {
            SqlBinaryOperator.Equal => ResidualValuesEqual(left, right),
            SqlBinaryOperator.NotEqual => !ResidualValuesEqual(left, right),
            SqlBinaryOperator.LessThan => compare is < 0,
            SqlBinaryOperator.LessThanOrEqual => compare is <= 0,
            SqlBinaryOperator.GreaterThan => compare is > 0,
            SqlBinaryOperator.GreaterThanOrEqual => compare is >= 0,
            SqlBinaryOperator.Like => LikePatternMatcher.IsMatch(left, right),
            SqlBinaryOperator.NotLike => !LikePatternMatcher.IsMatch(left, right),
            SqlBinaryOperator.Regex => RegexPatternMatcher.IsMatch(left, right),
            SqlBinaryOperator.NotRegex => !RegexPatternMatcher.IsMatch(left, right),
            _ => throw new InvalidOperationException($"WHERE 残差不支持比较运算符 {binary.Operator}。"),
        };
    }

    private static bool? EvaluateResidualIn(
        InExpression expression,
        long timestamp,
        SeriesEntry series,
        IReadOnlyDictionary<string, Dictionary<long, FieldValue>> fieldLookups)
    {
        if (expression.Subquery is not null)
            throw new InvalidOperationException("measurement WHERE 不支持 IN 子查询。");

        var value = EvaluateScalarArgument(expression.Value, timestamp, series, fieldLookups);
        if (value is null)
            return null;

        var sawNull = false;
        foreach (var item in expression.Values)
        {
            var candidate = EvaluateScalarArgument(item, timestamp, series, fieldLookups);
            if (candidate is null) { sawNull = true; continue; }
            if (ResidualValuesEqual(value, candidate))
                return expression.Negated ? false : true;
        }

        if (sawNull)
            return null;
        return expression.Negated ? true : false;
    }

    /// <summary>
    /// 判断时序表达式支持的基础比较、LIKE 与正则运算符。
    /// </summary>
    private static bool IsComparisonOperator(SqlBinaryOperator op) => op is
        SqlBinaryOperator.Equal or SqlBinaryOperator.NotEqual or
        SqlBinaryOperator.LessThan or SqlBinaryOperator.LessThanOrEqual or
        SqlBinaryOperator.GreaterThan or SqlBinaryOperator.GreaterThanOrEqual or
        SqlBinaryOperator.Like or SqlBinaryOperator.NotLike or
        SqlBinaryOperator.Regex or SqlBinaryOperator.NotRegex;

    /// <summary>
    /// 使用统一 SQL 标量规则判断 measurement 残差操作数是否相等。
    /// </summary>
    private static bool ResidualValuesEqual(object? left, object? right)
        => SqlScalarComparer.ValuesEqual(left, right);

    /// <summary>
    /// 使用统一 SQL 标量规则比较 measurement 残差操作数。
    /// </summary>
    private static int? CompareResidualValues(object? left, object? right)
        => SqlScalarComparer.Compare(left, right);


    private static object? EvaluateLiteral(LiteralExpression literal) => literal.Kind switch
    {
        SqlLiteralKind.Null => null,
        SqlLiteralKind.Boolean => literal.BooleanValue,
        SqlLiteralKind.Integer => literal.IntegerValue,
        SqlLiteralKind.Float => literal.FloatValue,
        SqlLiteralKind.Decimal => (double)literal.DecimalValue,
        SqlLiteralKind.String => literal.StringValue,
        _ => throw new InvalidOperationException($"不支持的字面量类型 {literal.Kind}。"),
    };

    private static float[] EvaluateVectorLiteral(VectorLiteralExpression vector)
    {
        var result = new float[vector.Components.Count];
        for (int i = 0; i < result.Length; i++)
            result[i] = checked((float)vector.Components[i]);
        return result;
    }

    /// <summary>
    /// 判断时序标量表达式支持的五种数值算术运算符。
    /// </summary>
    private static bool IsArithmeticOperator(SqlBinaryOperator value) => value is
        SqlBinaryOperator.Add or
        SqlBinaryOperator.Subtract or
        SqlBinaryOperator.Multiply or
        SqlBinaryOperator.Divide or
        SqlBinaryOperator.Modulo or
        SqlBinaryOperator.BitwiseAnd or
        SqlBinaryOperator.BitwiseOr;

    private static double RequireDouble(object? value, string functionName)
    {
        return value switch
        {
            byte b => b,
            sbyte sb => sb,
            short s => s,
            ushort us => us,
            int i => i,
            uint ui => ui,
            long l => l,
            ulong ul => ul,
            float f => f,
            double d => d,
            decimal m => (double)m,
            null => throw new InvalidOperationException($"函数/运算 {functionName} 不接受 NULL 参数。"),
            _ => throw new InvalidOperationException($"函数/运算 {functionName} 需要数值参数。"),
        };
    }

    private static TimeBucketSpec? ResolveGroupByTime(IReadOnlyList<SqlExpression> groupBy)
    {
        TimeBucketSpec? result = null;
        foreach (var expression in groupBy)
        {
            if (expression is not FunctionCallExpression fn
                || !string.Equals(fn.Name, "time", StringComparison.OrdinalIgnoreCase))
                continue;

            if (fn.IsStar || fn.Arguments.Count != 1
                || fn.Arguments[0] is not DurationLiteralExpression duration)
                throw new InvalidOperationException("GROUP BY time(...) 必须使用一个 duration 参数。");
            if (duration.Milliseconds <= 0)
                throw new InvalidOperationException("GROUP BY time(...) 桶大小必须 > 0。");
            if (result is not null)
                throw new InvalidOperationException("GROUP BY time(...) 只能出现一次。");
            result = new TimeBucketSpec(duration.Milliseconds);
        }
        return result;
    }

    private static IReadOnlyList<MeasurementColumn> ResolveGroupByTags(
        IReadOnlyList<SqlExpression> groupBy,
        MeasurementSchema schema)
    {
        var tags = new List<MeasurementColumn>();
        foreach (var expression in groupBy)
        {
            if (expression is FunctionCallExpression fn
                && string.Equals(fn.Name, "time", StringComparison.OrdinalIgnoreCase))
                continue;

            if (expression is not IdentifierExpression identifier)
                throw new InvalidOperationException(
                    "measurement GROUP BY 仅支持 TAG 标识符和 time(duration)。");

            var column = schema.TryGetColumn(identifier.Name)
                ?? throw new InvalidOperationException(
                    $"GROUP BY 引用了未知列 '{identifier.Name}'。");
            if (column.Role != MeasurementColumnRole.Tag)
                throw new InvalidOperationException(
                    $"GROUP BY 列 '{column.Name}' 必须是 TAG；FIELD 不能作为 measurement 分组键。");
            if (tags.Any(tag => string.Equals(tag.Name, column.Name, StringComparison.Ordinal)))
                throw new InvalidOperationException($"GROUP BY 列 '{column.Name}' 重复。");
            tags.Add(column);
        }
        return tags;
    }

    // #284：惰性点流。QueryEngine.Execute(PointQuery) 本就是单租约、单趟流式合并的 IEnumerable，
    // 聚合残差 / 跨字段 Geo 路径只需单趟迭代累加 AggSlot，无须先 ToList 物化——内存 O(N)→O(1)、CPU 不变。
    // 物化版 QueryPoints 保留给 raw 路径（时间戳并集 + ts→value 字典需二次遍历）与残差查表构建。
    private static IEnumerable<DataPoint> QueryPointsStream(
        Tsdb tsdb, ulong seriesId, string fieldName, TimeRange range)
    {
        var query = new PointQuery(seriesId, fieldName, range);
        return TrackPointReads(tsdb.Query.Execute(query));
    }

    private static IEnumerable<DataPoint> QueryPointsStream(
        Tsdb tsdb,
        ulong seriesId,
        string fieldName,
        TimeRange range,
        QueryDirection direction,
        QueryEngine.MeasurementReadView? readView)
    {
        var query = new PointQuery(seriesId, fieldName, range)
        {
            Direction = direction,
        };
        return TrackPointReads(readView is null ? tsdb.Query.Execute(query) : readView.Execute(query));
    }

    private static IEnumerable<DataPoint> QueryPointsStream(
        Tsdb tsdb,
        ulong seriesId,
        string fieldName,
        TimeRange range,
        IReadOnlyList<GeoPointWhereFilter>? geoFilters)
    {
        if (geoFilters is null || geoFilters.Count == 0)
            return QueryPointsStream(tsdb, seriesId, fieldName, range);

        var query = new PointQuery(seriesId, fieldName, range, GeoFilter: geoFilters[0].QueryFilter);
        return TrackPointReads(tsdb.Query.Execute(query)
            .Where(dp => MatchesGeoFilters(dp, geoFilters)));
    }

    private static IEnumerable<DataPoint> TrackPointReads(IEnumerable<DataPoint> points)
    {
        foreach (DataPoint point in points)
        {
            SqlExecutionTelemetry.RecordCandidateRows(1);
            yield return point;
        }
    }

    private static IReadOnlyList<DataPoint> QueryPoints(Tsdb tsdb, ulong seriesId, string fieldName, TimeRange range)
        => QueryPointsStream(tsdb, seriesId, fieldName, range).ToList();

    private static IReadOnlyList<DataPoint> QueryPoints(
        Tsdb tsdb,
        ulong seriesId,
        string fieldName,
        TimeRange range,
        IReadOnlyList<GeoPointWhereFilter>? geoFilters)
        => QueryPointsStream(tsdb, seriesId, fieldName, range, geoFilters).ToList();

    private static bool MatchesGeoFilters(DataPoint point, IReadOnlyList<GeoPointWhereFilter> geoFilters)
    {
        var value = point.Value.AsGeoPoint();
        for (int i = 0; i < geoFilters.Count; i++)
        {
            var filter = geoFilters[i];
            if (!FunctionRegistry.TryGetScalar(filter.Predicate.Name, out var scalar))
                return false;

            var args = new object?[filter.Predicate.Arguments.Count];
            args[0] = value;
            for (int a = 1; a < args.Length; a++)
                args[a] = EvaluateLiteral((LiteralExpression)filter.Predicate.Arguments[a]);

            if (scalar.Evaluate(args) is not true)
                return false;
        }
        return true;
    }

    /// <summary>
    /// 计算某 series 上满足全部 Geo 谓词的时间戳集合（#282：跨字段 Geo 作为时间戳级约束）。
    /// Geo 谓词永远挂在 GeoPoint 字段上，而聚合字段常是数值字段；因此不能按聚合字段做 per-field 下推，
    /// 而要先算出「该 GeoPoint 字段命中 box 的时刻」，再让聚合只纳入这些时刻。
    /// 多个 Geo 谓词按字段分组：每字段查出命中时刻集合，跨字段取交集（顶层 AND 语义）。
    /// 无 Geo 谓词返回 <c>null</c>（表示无约束，调用方不应据此过滤）。
    /// </summary>
    private static HashSet<long>? BuildGeoAllowedTimestamps(
        Tsdb tsdb,
        SeriesEntry series,
        TimeRange range,
        IReadOnlyList<GeoPointWhereFilter> geoFilters)
    {
        if (geoFilters.Count == 0)
            return null;

        HashSet<long>? allowed = null;
        foreach (var group in geoFilters.GroupBy(f => f.FieldName, StringComparer.Ordinal))
        {
            var fieldFilters = group.ToArray();
            var matched = new HashSet<long>();
            foreach (var dp in QueryPointsStream(tsdb, series.Id, group.Key, range, fieldFilters))
                matched.Add(dp.Timestamp);

            if (allowed is null)
                allowed = matched;
            else
                allowed.IntersectWith(matched);

            if (allowed.Count == 0)
                break;
        }
        return allowed;
    }

    private static object UnboxFieldValue(FieldValue v) => v.Type switch
    {
        FieldType.Float64 => v.AsDouble(),
        FieldType.Int64 => v.AsLong(),
        FieldType.Boolean => v.AsBool(),
        FieldType.String => v.AsString(),
        FieldType.Vector => v.AsVector().ToArray(),
        FieldType.GeoPoint => v.AsGeoPoint(),
        _ => throw new InvalidOperationException($"不支持的 FieldType {v.Type}。"),
    };

    private static object UnboxFieldValue(MeasurementColumn column, FieldValue value)
    {
        if (column.DataType == FieldType.Float64 && value.Type == FieldType.Int64)
            return (double)value.AsLong();
        return UnboxFieldValue(value);
    }

    // ── 聚合模式 ───────────────────────────────────────────────────────────

    private static SelectExecutionResult ExecuteGroupedAggregate(
        Tsdb tsdb,
        MeasurementSchema schema,
        SelectStatement statement,
        IReadOnlyList<SeriesEntry> matchedSeries,
        WhereClause where)
    {
        var plan = CreateGroupedMeasurementPlan(schema, statement);
        var groupByTags = plan.Tags;
        var groupByTime = plan.Time;
        var aggregateCalls = plan.AggregateCalls;
        var aggSpecs = aggregateCalls
            .Select(fn => ResolveAggregateSpec(fn, FormatFunctionColumnName(fn), schema))
            .ToList();
        if (matchedSeries.Count > 1
            && aggSpecs.Any(static spec => spec.LegacyAggregator is Aggregator.First or Aggregator.Last))
        {
            throw new InvalidOperationException(
                "First/Last 聚合在多 series 场景下尚未支持（v1）；请用 WHERE 过滤到单一 series。");
        }
        var groups = new SortedDictionary<MeasurementGroupKey, AggSlot[]>(MeasurementGroupKeyComparer.Instance);
        long bucketSizeMs = groupByTime?.BucketSizeMs ?? 0;

        foreach (var series in matchedSeries)
        {
            SqlExecutor.ThrowIfCancellationRequested();
            var tagValues = groupByTags
                .Select(column => series.Tags.TryGetValue(column.Name, out var value) ? value : null)
                .ToArray();

            // 分组存在性由完整的行/时刻并集决定，不依赖某个被聚合 FIELD 是否有值。
            // k-way merge 仅保留各 FIELD 的流前沿，避免 count(*) 物化全部时间戳。
            var streams = schema.FieldColumns.Select(column =>
                QueryPointsStream(tsdb, series.Id, column.Name, where.TimeRange));
            foreach (long timestamp in EnumerateDistinctTimestamps(streams))
            {
                SqlExecutor.ThrowIfCancellationRequested();
                var key = CreateMeasurementGroupKey(tagValues, timestamp, bucketSizeMs);
                if (!groups.TryGetValue(key, out var slots))
                    groups[key] = slots = CreateAggSlots(aggSpecs, grouped: true);
                for (int specIdx = 0; specIdx < aggSpecs.Count; specIdx++)
                {
                    if (aggSpecs[specIdx].IsCountStar)
                        slots[specIdx].UpdateCount(timestamp);
                }
            }

            for (int specIdx = 0; specIdx < aggSpecs.Count; specIdx++)
            {
                var spec = aggSpecs[specIdx];
                if (spec.IsCountStar)
                    continue;

                if (spec.FieldName is null)
                    throw new InvalidOperationException(
                        $"聚合函数 '{spec.ColumnName}' 缺少可用于 measurement 分组的 FIELD。");
                var column = schema.TryGetColumn(spec.FieldName)
                    ?? throw new InvalidOperationException(
                        $"聚合函数引用了未知列 '{spec.FieldName}'。");
                foreach (var point in QueryPointsStream(
                    tsdb, series.Id, column.Name, where.TimeRange))
                {
                    SqlExecutor.ThrowIfCancellationRequested();
                    var key = CreateMeasurementGroupKey(tagValues, point.Timestamp, bucketSizeMs);
                    if (!groups.TryGetValue(key, out var slots))
                        groups[key] = slots = CreateAggSlots(aggSpecs, grouped: true);
                    if (spec.LegacyAggregator == Aggregator.Count && !spec.IsDistinct)
                        slots[specIdx].UpdateCount(point.Timestamp);
                    else
                        slots[specIdx].Update(point.Timestamp, point.Value, column);
                }
            }
        }

        var rows = new List<GroupedMeasurementRow>(groups.Count);
        foreach (var (key, slots) in groups)
        {
            SqlExecutor.ThrowIfCancellationRequested();
            var aggregateValues = new object?[slots.Length];
            for (int slotIndex = 0; slotIndex < slots.Length; slotIndex++)
                aggregateValues[slotIndex] = slots[slotIndex].Finalize();

            object? Resolve(IdentifierExpression identifier)
            {
                SqlExecutor.ThrowIfCancellationRequested();
                if (plan.AggregateIdentifiers.TryGetValue(identifier, out int slot))
                    return aggregateValues[slot];
                if (IsTimePseudoColumn(identifier) && groupByTime is not null)
                    return key.TimeBucket;
                return key.TagValues[FindGroupTagIndex(groupByTags, schema.TryGetColumn(identifier.Name)!)];
            }

            if (plan.Having is not null)
            {
                var predicate = SqlProjectionExpressionEvaluator.Evaluate(plan.Having, Resolve, "measurement HAVING");
                if (predicate is not null and not bool)
                    throw new InvalidOperationException("measurement HAVING 必须计算为布尔值。");
                if (predicate is not true)
                    continue;
            }

            var row = plan.Projections.Select(expression =>
                SqlProjectionExpressionEvaluator.Evaluate(expression, Resolve, "measurement 分组投影")).ToArray();
            var orderValues = plan.OrderBy.Select(expression =>
                SqlProjectionExpressionEvaluator.Evaluate(expression,
                    identifier => plan.OutputIdentifiers.TryGetValue(identifier, out int ordinal)
                        ? row[ordinal] : Resolve(identifier), "measurement 分组排序")).ToArray();
            rows.Add(new GroupedMeasurementRow(row, orderValues, rows.Count));
        }

        if (statement.OrderByList.Count != 0)
        {
            try
            {
                rows.Sort((left, right) =>
                {
                    SqlExecutor.ThrowIfCancellationRequested();
                    for (int i = 0; i < statement.OrderByList.Count; i++)
                    {
                        object? a = left.OrderValues[i];
                        object? b = right.OrderValues[i];
                        int comparison = a is null ? b is null ? 0 : -1
                            : b is null ? 1 : SqlScalarComparer.Compare(a, b)!.Value;
                        if (comparison != 0)
                            return statement.OrderByList[i].Direction == SortDirection.Descending
                                ? -comparison : comparison;
                    }
                    return left.Sequence.CompareTo(right.Sequence);
                });
            }
            catch (InvalidOperationException exception) when (exception.InnerException is OperationCanceledException)
            {
                ExceptionDispatchInfo.Capture(exception.InnerException).Throw();
                throw;
            }
        }

        return ApplyPagination(new SelectExecutionResult(plan.Columns,
            rows.Select(static item => item.Values).ToArray()), statement.Pagination);
    }

    // 聚合先绑定到内部槽，再复用普通标量求值器；占位节点仅按对象身份识别，
    // 不占用用户列名，HAVING 与隐藏 ORDER BY 聚合也在扫描前完整校验。
    private static GroupedMeasurementPlan CreateGroupedMeasurementPlan(
        MeasurementSchema schema, SelectStatement statement)
    {
        var tags = ResolveGroupByTags(statement.GroupBy, schema);
        var time = ResolveGroupByTime(statement.GroupBy);
        var aggregates = new List<FunctionCallExpression>();
        var aggregateIdentifiers = new Dictionary<IdentifierExpression, int>(ReferenceEqualityComparer.Instance);
        var outputIdentifiers = new Dictionary<IdentifierExpression, int>(ReferenceEqualityComparer.Instance);
        var projections = statement.Projections.Select(item => Rewrite(item.Expression)).ToArray();
        var having = statement.Having is null ? null : Rewrite(statement.Having);
        var order = statement.OrderByList.Select(item => RewriteOrder(item.Expression)).ToArray();
        if (aggregates.Count == 0)
            throw new InvalidOperationException("GROUP BY TAG/time(...) 仅在聚合查询中有效。");
        return new GroupedMeasurementPlan(tags, time, aggregates, aggregateIdentifiers, outputIdentifiers,
            projections, having, order, ClassifyProjections(statement.Projections, schema)
                .Select(static projection => projection.ColumnName).ToArray());

        bool IsGroupIdentifier(IdentifierExpression identifier)
            => aggregateIdentifiers.ContainsKey(identifier) || outputIdentifiers.ContainsKey(identifier)
                || time is not null && IsTimePseudoColumn(identifier)
                || tags.Any(tag => string.Equals(tag.Name, identifier.Name, StringComparison.Ordinal));

        SqlExpression RewriteOrder(SqlExpression expression)
        {
            if (expression is IdentifierExpression { Qualifier: null } identifier)
            {
                for (int i = 0; i < statement.Projections.Count; i++)
                {
                    if (statement.Projections[i].Alias is { } alias
                        && string.Equals(alias, identifier.Name, StringComparison.Ordinal))
                    {
                        var output = new IdentifierExpression(alias);
                        outputIdentifiers.Add(output, i);
                        return output;
                    }
                }
            }
            return Rewrite(expression);
        }

        SqlExpression Rewrite(SqlExpression expression)
        {
            SqlExecutor.ThrowIfCancellationRequested();
            SqlExpression rewritten = expression switch
            {
                FunctionCallExpression function when FunctionRegistry.GetFunctionKind(function.Name) == FunctionKind.Aggregate
                    => BindAggregate(function),
                FunctionCallExpression function when function.Over is not null || function.IsDistinct
                    => throw new NotSupportedException("measurement 分组表达式不支持窗口或标量 DISTINCT。"),
                FunctionCallExpression function => function with { Arguments = function.Arguments.Select(Rewrite).ToArray() },
                CastExpression cast => cast with { Operand = Rewrite(cast.Operand) },
                UnaryExpression unary => unary with { Operand = Rewrite(unary.Operand) },
                BinaryExpression binary => binary with { Left = Rewrite(binary.Left), Right = Rewrite(binary.Right) },
                IsNullExpression isNull => isNull with { Operand = Rewrite(isNull.Operand) },
                InExpression { Subquery: null } inExpression => inExpression with
                {
                    Value = Rewrite(inExpression.Value),
                    Values = inExpression.Values.Select(Rewrite).ToArray(),
                },
                CaseExpression conditional => conditional with
                {
                    WhenClauses = conditional.WhenClauses.Select(clause => clause with
                    {
                        Condition = Rewrite(clause.Condition),
                        Result = Rewrite(clause.Result),
                    }).ToArray(),
                    Else = conditional.Else is null ? null : Rewrite(conditional.Else),
                },
                _ => expression,
            };
            SqlProjectionExpressionEvaluator.Validate(rewritten, IsGroupIdentifier, "measurement 分组表达式");
            return rewritten;
        }

        IdentifierExpression BindAggregate(FunctionCallExpression function)
        {
            if (function.Over is not null || function.Arguments.Any(ContainsAggregateCall))
                throw new NotSupportedException("measurement 分组表达式不支持窗口或嵌套聚合。");
            _ = ResolveAggregateSpec(function, FormatFunctionColumnName(function), schema);
            var identifier = new IdentifierExpression(function.Name);
            aggregateIdentifiers.Add(identifier, aggregates.Count);
            aggregates.Add(function);
            return identifier;
        }
    }

    private sealed record GroupedMeasurementPlan(
        IReadOnlyList<MeasurementColumn> Tags,
        TimeBucketSpec? Time,
        IReadOnlyList<FunctionCallExpression> AggregateCalls,
        IReadOnlyDictionary<IdentifierExpression, int> AggregateIdentifiers,
        IReadOnlyDictionary<IdentifierExpression, int> OutputIdentifiers,
        IReadOnlyList<SqlExpression> Projections,
        SqlExpression? Having,
        IReadOnlyList<SqlExpression> OrderBy,
        IReadOnlyList<string> Columns);

    private sealed record GroupedMeasurementRow(
        IReadOnlyList<object?> Values, IReadOnlyList<object?> OrderValues, int Sequence);

    private static MeasurementGroupKey CreateMeasurementGroupKey(
        string?[] tagValues,
        long timestamp,
        long bucketSizeMs)
        => new(
            bucketSizeMs > 0 ? TimeBucket.Floor(timestamp, bucketSizeMs) : long.MinValue,
            tagValues);

    private static int FindGroupTagIndex(
        IReadOnlyList<MeasurementColumn> groupByTags,
        MeasurementColumn column)
    {
        for (int i = 0; i < groupByTags.Count; i++)
        {
            if (string.Equals(groupByTags[i].Name, column.Name, StringComparison.Ordinal))
                return i;
        }
        throw new InvalidOperationException($"内部错误：列 '{column.Name}' 不在 measurement 分组键中。");
    }

    private sealed record MeasurementGroupKey(long TimeBucket, string?[] TagValues);

    private sealed class MeasurementGroupKeyComparer : IComparer<MeasurementGroupKey>
    {
        public static MeasurementGroupKeyComparer Instance { get; } = new();

        public int Compare(MeasurementGroupKey? x, MeasurementGroupKey? y)
        {
            if (ReferenceEquals(x, y)) return 0;
            if (x is null) return -1;
            if (y is null) return 1;
            int timeComparison = x.TimeBucket.CompareTo(y.TimeBucket);
            if (timeComparison != 0) return timeComparison;
            int length = Math.Min(x.TagValues.Length, y.TagValues.Length);
            for (int i = 0; i < length; i++)
            {
                int tagComparison = string.CompareOrdinal(x.TagValues[i], y.TagValues[i]);
                if (tagComparison != 0) return tagComparison;
            }
            return x.TagValues.Length.CompareTo(y.TagValues.Length);
        }
    }

    private static SelectExecutionResult ExecuteAggregate(
        Tsdb tsdb,
        MeasurementSchema schema,
        IReadOnlyList<Projection> projections,
        IReadOnlyList<SeriesEntry> matchedSeries,
        WhereClause where,
        TimeBucketSpec? groupByTime)
    {
        long bucketSizeMs = groupByTime?.BucketSizeMs ?? 0;

        // 收集裸聚合及复合表达式中的聚合调用；槽位顺序在整次执行期间保持稳定。
        var aggregateCalls = projections
            .Where(static projection =>
                projection.Kind is ProjectionKind.Aggregate or ProjectionKind.AggregateExpression)
            .SelectMany(static projection => EnumerateAggregateCalls(
                projection.Function ?? projection.ScalarExpression!))
            .ToList();

        var aggSpecs = aggregateCalls.Select(fn =>
        {
            var spec = ResolveAggregateSpec(fn, FormatFunctionColumnName(fn), schema);
            if (spec.LegacyAggregator is Aggregator.First or Aggregator.Last
                && matchedSeries.Count > 1)
            {
                throw new InvalidOperationException(
                    $"{spec.LegacyAggregator} 聚合在多 series 场景下尚未支持（v1）；请用 WHERE 过滤到单一 series。");
            }
            return spec;
        }).ToList();

        // 为每个 (bucketStart, specIdx) 维护 AggSlot：legacy 用 BucketState，扩展聚合用 IAggregateAccumulator。
        var bucketAccumulators = new SortedDictionary<long, AggSlot[]>();

        // #217：残差谓词按数据点过滤——预建每 series 的 ts→FieldValue 查表（含残差引用的 field 列）。
        var residualFieldCols = where.Residual is null
            ? []
            : GetResidualFieldDependencies(where.Residual, schema).Distinct(StringComparer.Ordinal).ToList();

        // #283：同字段多聚合单次扫描——把共享字段、均走 legacy 数值快路径的聚合（count/sum/min/max/avg，≥2 个）
        // 合并为一次块扫描。AggregateState 本就一趟累加全部统计量，投影出的各聚合值与逐聚合单独执行按位一致。
        // 仅当无 Geo/残差谓词（CanUseLegacyAggregateFastPath 已隐含此门控）时启用，故完全不触碰 #282 的逐点 Geo 约束。
        var multiScanHandled = TryAccumulateSharedFieldMultiAggregates(
            tsdb, schema, matchedSeries, where, bucketSizeMs, aggSpecs, bucketAccumulators);
        var parallelAggregateHandled = TryAccumulateLegacyAggregatesParallel(
            tsdb,
            schema,
            matchedSeries,
            where,
            bucketSizeMs,
            aggSpecs,
            multiScanHandled,
            bucketAccumulators);

        for (int specIdx = 0; specIdx < aggSpecs.Count; specIdx++)
        {
            if (multiScanHandled is not null && multiScanHandled.Contains(specIdx))
                continue;
            if (parallelAggregateHandled is not null && parallelAggregateHandled.Contains(specIdx))
                continue;

            var spec = aggSpecs[specIdx];

            if (spec.IsCountStar)
            {
                // count(*) 语义：计"行/时刻"数，而非逐 field 列累加 field 值点。
                AccumulateCountStar(
                    tsdb, schema, matchedSeries, where, bucketSizeMs, aggSpecs, specIdx, bucketAccumulators);
                continue;
            }

            var fields = new[] { spec.FieldName! };

            foreach (var series in matchedSeries)
            {
                SqlExecutor.ThrowIfCancellationRequested();
                // 残差查表（每 series 构建一次，供逐点残差求值）。
                var residualLookups = BuildResidualLookups(tsdb, series, where.TimeRange, residualFieldCols);

                // #282：跨字段 Geo 谓词作为时间戳级约束——先算命中时刻集合，聚合只纳入这些时刻。
                // Geo 谓词挂在 GeoPoint 字段上、聚合字段常是数值字段，故不能按聚合字段做 per-field 下推。
                var geoAllowed = BuildGeoAllowedTimestamps(tsdb, series, where.TimeRange, where.GeoFilters);

                foreach (var fname in fields)
                {
                    var col = schema.TryGetColumn(fname);

                    // #282：整句 Geo 门控——只要 WHERE 带任一 Geo 谓词，就禁用绕过逐点迭代的快路径，
                    // 改走物化路径逐点施加时间戳级 Geo 约束（快路径无法表达跨字段 Geo）。
                    bool hasGeo = where.GeoFilters.Count != 0;

                    // 有残差或 Geo 时禁用扩展聚合 sidecar 快路径（它绕过逐点迭代，无法应用逐点过滤）。
                    if (where.Residual is null && !hasGeo
                        && CanUseExtendedAggregateSketchPath(spec, bucketSizeMs))
                    {
                        bool existed = bucketAccumulators.TryGetValue(long.MinValue, out var slots);
                        slots ??= CreateAggSlots(aggSpecs);

                        if (slots[specIdx].TryUpdateExtendedFromSidecar(
                                tsdb,
                                series.Id,
                                fname,
                                where.TimeRange,
                                out long observedCount))
                        {
                            SqlExecutionTelemetry.RecordCandidateRows(observedCount);
                            if (!existed && observedCount > 0)
                                bucketAccumulators[long.MinValue] = slots;

                            continue;
                        }
                    }

                    if (CanUseLegacyAggregateFastPath(spec, col, where))
                    {
                        AccumulateLegacyAggregateFast(
                            tsdb,
                            series.Id,
                            fname,
                            where.TimeRange,
                            bucketSizeMs,
                            spec,
                            aggSpecs,
                            specIdx,
                            bucketAccumulators);
                        continue;
                    }

                    // #284：残差 / 跨字段 Geo 逐点过滤只需单趟迭代累加 AggSlot，惰性枚举免物化。
                    foreach (var dp in QueryPointsStream(tsdb, series.Id, fname, where.TimeRange))
                    {
                        SqlExecutor.ThrowIfCancellationRequested();
                        // #282：跨字段 Geo 逐点过滤——仅纳入 Geo 谓词命中时刻的聚合字段点。
                        if (geoAllowed is not null && !geoAllowed.Contains(dp.Timestamp))
                            continue;

                        // 残差逐点过滤：仅纳入残差在该时间戳上确定为 TRUE 的点。
                        if (where.Residual is not null
                            && !ResidualHoldsAtPoint(where.Residual, dp.Timestamp, series, residualLookups))
                            continue;

                        long bucketStart = bucketSizeMs > 0
                            ? TimeBucket.Floor(dp.Timestamp, bucketSizeMs)
                            : long.MinValue;

                        if (!bucketAccumulators.TryGetValue(bucketStart, out var slots))
                        {
                            slots = CreateAggSlots(aggSpecs);
                            bucketAccumulators[bucketStart] = slots;
                        }

                        // count(field) 只需时间戳；其他聚合需要把字段值转为 double
                        bool needsValue = spec.LegacyAggregator != Aggregator.Count || spec.IsDistinct;
                        if (!needsValue)
                        {
                            slots[specIdx].UpdateCount(dp.Timestamp);
                        }
                        else
                        {
                            slots[specIdx].Update(dp.Timestamp, dp.Value, col);
                        }
                    }
                }
            }
        }

        var rows = new List<IReadOnlyList<object?>>(bucketAccumulators.Count);
        foreach (var (bucketStart, slots) in bucketAccumulators)
        {
            var row = new object?[projections.Count];
            var aggregateValues = new object?[slots.Length];
            for (int slotIndex = 0; slotIndex < slots.Length; slotIndex++)
                aggregateValues[slotIndex] = slots[slotIndex].Finalize();

            for (int i = 0; i < projections.Count; i++)
            {
                row[i] = projections[i].Kind switch
                {
                    ProjectionKind.Time => bucketStart,
                    ProjectionKind.Aggregate => aggregateValues[
                        FindAggregateCallIndex(aggregateCalls, projections[i].Function!)],
                    ProjectionKind.AggregateExpression => EvaluateAggregateResultExpression(
                        projections[i].ScalarExpression!, aggregateCalls, aggregateValues),
                    _ => throw new InvalidOperationException("内部错误：聚合模式仅支持聚合函数与 GROUP BY time(...) 的 time 投影。"),
                };
            }

            rows.Add(row);
        }

        var columnNames = projections.Select(p => p.ColumnName).ToList();
        return new SelectExecutionResult(columnNames, rows);
    }

    private static HashSet<int>? TryAccumulateLegacyAggregatesParallel(
        Tsdb tsdb,
        MeasurementSchema schema,
        IReadOnlyList<SeriesEntry> matchedSeries,
        WhereClause where,
        long bucketSizeMs,
        IReadOnlyList<AggSpec> aggSpecs,
        HashSet<int>? alreadyHandled,
        SortedDictionary<long, AggSlot[]> bucketAccumulators)
    {
        HashSet<int>? handled = null;
        long estimatedRows = SqlQueryResources.Current?.EstimatedRows ?? matchedSeries.Count;

        for (int specIdx = 0; specIdx < aggSpecs.Count; specIdx++)
        {
            if (alreadyHandled?.Contains(specIdx) == true)
                continue;

            AggSpec spec = aggSpecs[specIdx];
            if (spec.FieldName is null
                || !CanUseLegacyAggregateFastPath(spec, schema.TryGetColumn(spec.FieldName), where))
                continue;

            IReadOnlyList<IReadOnlyList<AggregateBucket>> bucketsBySeries = SqlParallelExecution.MapOrdered(
                matchedSeries,
                series => tsdb.Query.Execute(new AggregateQuery(
                    series.Id,
                    spec.FieldName,
                    where.TimeRange,
                    spec.LegacyAggregator,
                    bucketSizeMs)).Where(static bucket => bucket.Count > 0).ToArray(),
                "aggregate_scan",
                estimatedRows);

            foreach (var buckets in bucketsBySeries)
            {
                foreach (AggregateBucket bucket in buckets)
                {
                    SqlExecutionTelemetry.RecordCandidateRows(bucket.Count);
                    long bucketStart = bucketSizeMs > 0 ? bucket.BucketStart : long.MinValue;
                    if (!bucketAccumulators.TryGetValue(bucketStart, out var slots))
                    {
                        slots = CreateAggSlots(aggSpecs);
                        bucketAccumulators[bucketStart] = slots;
                    }

                    slots[specIdx].MergeLegacyBucket(bucket);
                }
            }

            handled ??= [];
            handled.Add(specIdx);
        }

        return handled;
    }

    /// <summary>
    /// 递归枚举投影表达式中的聚合函数，供聚合执行器为每个调用建立独立累加槽。
    /// </summary>
    private static IEnumerable<FunctionCallExpression> EnumerateAggregateCalls(SqlExpression expression)
    {
        switch (expression)
        {
            case FunctionCallExpression function
                when FunctionRegistry.GetFunctionKind(function.Name) == FunctionKind.Aggregate:
                yield return function;
                yield break;
            case FunctionCallExpression function:
                foreach (var argument in function.Arguments)
                    foreach (var aggregate in EnumerateAggregateCalls(argument))
                        yield return aggregate;
                yield break;
            case UnaryExpression unary:
                foreach (var aggregate in EnumerateAggregateCalls(unary.Operand))
                    yield return aggregate;
                yield break;
            case CastExpression cast:
                foreach (var aggregate in EnumerateAggregateCalls(cast.Operand))
                    yield return aggregate;
                yield break;
            case BinaryExpression binary:
                foreach (var aggregate in EnumerateAggregateCalls(binary.Left))
                    yield return aggregate;
                foreach (var aggregate in EnumerateAggregateCalls(binary.Right))
                    yield return aggregate;
                yield break;
            case CaseExpression caseExpression:
                foreach (var clause in caseExpression.WhenClauses)
                {
                    foreach (var aggregate in EnumerateAggregateCalls(clause.Condition))
                        yield return aggregate;
                    foreach (var aggregate in EnumerateAggregateCalls(clause.Result))
                        yield return aggregate;
                }
                if (caseExpression.Else is not null)
                    foreach (var aggregate in EnumerateAggregateCalls(caseExpression.Else))
                        yield return aggregate;
                yield break;
            case IsNullExpression isNull:
                foreach (var aggregate in EnumerateAggregateCalls(isNull.Operand))
                    yield return aggregate;
                yield break;
            case InExpression inExpression:
                foreach (var aggregate in EnumerateAggregateCalls(inExpression.Value))
                    yield return aggregate;
                foreach (var value in inExpression.Values)
                    foreach (var aggregate in EnumerateAggregateCalls(value))
                        yield return aggregate;
                yield break;
        }
    }

    /// <summary>
    /// 递归判断投影表达式是否包含任意已注册聚合函数。
    /// </summary>
    private static bool ContainsAggregateCall(SqlExpression expression)
        => EnumerateAggregateCalls(expression).Any();

    /// <summary>
    /// 在已完成的聚合槽位上计算外层标量表达式，例如 round(avg(value), 2) 或 count(*) + 1。
    /// </summary>
    private static object? EvaluateAggregateResultExpression(
        SqlExpression expression,
        IReadOnlyList<FunctionCallExpression> aggregateCalls,
        IReadOnlyList<object?> aggregateValues)
    {
        switch (expression)
        {
            case LiteralExpression literal:
                return EvaluateLiteral(literal);
            case DurationLiteralExpression duration:
                return duration.Milliseconds;
            case CastExpression cast:
                return SqlCastOperations.Convert(
                    EvaluateAggregateResultExpression(cast.Operand, aggregateCalls, aggregateValues), cast.TargetType);
            case UnaryExpression { Operator: SqlUnaryOperator.Negate } unary:
                return SqlScalarOperations.Negate(
                    EvaluateAggregateResultExpression(unary.Operand, aggregateCalls, aggregateValues));
            case UnaryExpression { Operator: SqlUnaryOperator.Not } unary:
                return NegateAggregatePredicate(EvaluateAggregatePredicate(
                    unary.Operand, aggregateCalls, aggregateValues));
            case BinaryExpression binary when IsArithmeticOperator(binary.Operator):
                return SqlScalarOperations.EvaluateArithmetic(
                    binary.Operator,
                    EvaluateAggregateResultExpression(binary.Left, aggregateCalls, aggregateValues),
                    EvaluateAggregateResultExpression(binary.Right, aggregateCalls, aggregateValues));
            case BinaryExpression binary when binary.Operator is SqlBinaryOperator.And or SqlBinaryOperator.Or
                || IsComparisonOperator(binary.Operator):
                return EvaluateAggregatePredicate(binary, aggregateCalls, aggregateValues);
            case IsNullExpression isNull:
                return EvaluateAggregatePredicate(isNull, aggregateCalls, aggregateValues);
            case InExpression inExpression:
                return EvaluateAggregatePredicate(inExpression, aggregateCalls, aggregateValues);
            case CaseExpression caseExpression:
                foreach (var clause in caseExpression.WhenClauses)
                {
                    if (EvaluateAggregatePredicate(
                        clause.Condition, aggregateCalls, aggregateValues) == true)
                    {
                        return EvaluateAggregateResultExpression(
                            clause.Result, aggregateCalls, aggregateValues);
                    }
                }
                return caseExpression.Else is null
                    ? null
                    : EvaluateAggregateResultExpression(
                        caseExpression.Else, aggregateCalls, aggregateValues);
            case FunctionCallExpression function
                when FunctionRegistry.GetFunctionKind(function.Name) == FunctionKind.Aggregate:
                return aggregateValues[FindAggregateCallIndex(aggregateCalls, function)];
            case FunctionCallExpression function when !function.IsStar
                && FunctionRegistry.TryGetScalar(function.Name, out var scalarFunction):
                var arguments = SqlJsonObjectArguments.Prepare(function)
                    .Select(argument => EvaluateAggregateResultExpression(
                        argument, aggregateCalls, aggregateValues))
                    .ToArray();
                return scalarFunction.Evaluate(arguments);
            default:
                throw new InvalidOperationException(
                    $"时序聚合结果暂不支持表达式 '{expression.GetType().Name}'。");
        }
    }

    /// <summary>
    /// 按 SQL 三值逻辑计算 measurement 聚合结果外层的逻辑、比较、空值与 IN 谓词。
    /// </summary>
    private static bool? EvaluateAggregatePredicate(
        SqlExpression expression,
        IReadOnlyList<FunctionCallExpression> aggregateCalls,
        IReadOnlyList<object?> aggregateValues)
    {
        switch (expression)
        {
            case BinaryExpression { Operator: SqlBinaryOperator.And } binary:
                {
                    var left = EvaluateAggregatePredicate(binary.Left, aggregateCalls, aggregateValues);
                    if (left == false) return false;
                    var right = EvaluateAggregatePredicate(binary.Right, aggregateCalls, aggregateValues);
                    if (right == false) return false;
                    return left is null || right is null ? null : true;
                }
            case BinaryExpression { Operator: SqlBinaryOperator.Or } binary:
                {
                    var left = EvaluateAggregatePredicate(binary.Left, aggregateCalls, aggregateValues);
                    if (left == true) return true;
                    var right = EvaluateAggregatePredicate(binary.Right, aggregateCalls, aggregateValues);
                    if (right == true) return true;
                    return left is null || right is null ? null : false;
                }
            case BinaryExpression binary when IsComparisonOperator(binary.Operator):
                {
                    var left = EvaluateAggregateResultExpression(
                        binary.Left, aggregateCalls, aggregateValues);
                    var right = EvaluateAggregateResultExpression(
                        binary.Right, aggregateCalls, aggregateValues);
                    if (left is null || right is null)
                        return null;

                    int? comparison = SqlScalarComparer.Compare(left, right);
                    return binary.Operator switch
                    {
                        SqlBinaryOperator.Equal => SqlScalarComparer.ValuesEqual(left, right),
                        SqlBinaryOperator.NotEqual => !SqlScalarComparer.ValuesEqual(left, right),
                        SqlBinaryOperator.LessThan => comparison is < 0,
                        SqlBinaryOperator.LessThanOrEqual => comparison is <= 0,
                        SqlBinaryOperator.GreaterThan => comparison is > 0,
                        SqlBinaryOperator.GreaterThanOrEqual => comparison is >= 0,
                        SqlBinaryOperator.Like => LikePatternMatcher.IsMatch(left, right),
                        SqlBinaryOperator.NotLike => !LikePatternMatcher.IsMatch(left, right),
                        SqlBinaryOperator.Regex => RegexPatternMatcher.IsMatch(left, right),
                        SqlBinaryOperator.NotRegex => !RegexPatternMatcher.IsMatch(left, right),
                        _ => throw new InvalidOperationException(
                            $"时序聚合结果不支持比较运算符 {binary.Operator}。"),
                    };
                }
            case UnaryExpression { Operator: SqlUnaryOperator.Not } unary:
                return NegateAggregatePredicate(EvaluateAggregatePredicate(
                    unary.Operand, aggregateCalls, aggregateValues));
            case IsNullExpression isNull:
                var isNullValue = EvaluateAggregateResultExpression(
                    isNull.Operand, aggregateCalls, aggregateValues) is null;
                return isNull.Negated ? !isNullValue : isNullValue;
            case InExpression inExpression:
                return EvaluateAggregateIn(
                    inExpression, aggregateCalls, aggregateValues);
            default:
                var value = EvaluateAggregateResultExpression(
                    expression, aggregateCalls, aggregateValues);
                return value switch
                {
                    null => null,
                    bool boolean => boolean,
                    _ => throw new InvalidOperationException(
                        "时序聚合结果的谓词必须计算为布尔值。"),
                };
        }
    }

    /// <summary>
    /// 计算不含子查询的 measurement 聚合结果 IN 谓词，并保留 NULL 导致的 UNKNOWN。
    /// </summary>
    private static bool? EvaluateAggregateIn(
        InExpression expression,
        IReadOnlyList<FunctionCallExpression> aggregateCalls,
        IReadOnlyList<object?> aggregateValues)
    {
        if (expression.Subquery is not null)
            throw new InvalidOperationException("时序聚合结果表达式暂不支持 IN 子查询。");

        var value = EvaluateAggregateResultExpression(
            expression.Value, aggregateCalls, aggregateValues);
        if (value is null)
            return null;

        bool sawNull = false;
        foreach (var item in expression.Values)
        {
            var candidate = EvaluateAggregateResultExpression(
                item, aggregateCalls, aggregateValues);
            if (candidate is null)
            {
                sawNull = true;
                continue;
            }
            if (SqlScalarComparer.ValuesEqual(value, candidate))
                return expression.Negated ? false : true;
        }

        if (sawNull)
            return null;
        return expression.Negated ? true : false;
    }

    /// <summary>
    /// 对 measurement 聚合谓词应用 SQL NOT，并保留 UNKNOWN。
    /// </summary>
    private static bool? NegateAggregatePredicate(bool? value)
        => value is null ? null : !value.Value;

    /// <summary>
    /// 按 AST 节点身份定位聚合槽；结构相等仅作为缓存或 AST 重写后的兼容回退。
    /// </summary>
    private static int FindAggregateCallIndex(
        IReadOnlyList<FunctionCallExpression> aggregateCalls,
        FunctionCallExpression target)
    {
        for (int i = 0; i < aggregateCalls.Count; i++)
        {
            if (ReferenceEquals(aggregateCalls[i], target))
                return i;
        }
        for (int i = 0; i < aggregateCalls.Count; i++)
        {
            if (Equals(aggregateCalls[i], target))
                return i;
        }
        throw new InvalidOperationException($"内部错误：未找到聚合函数 '{target.Name}' 的结果槽。");
    }

    /// <summary>
    /// #283 同字段多聚合单次扫描：把多个共享同一字段、且均满足 legacy 数值快路径条件的聚合
    /// （count/sum/min/max/avg）合并为每 (series,field) 一次 <see cref="QueryEngine.ExecuteMultiAggregate"/>
    /// 块扫描，再把每个多聚合桶投影回各 spec。返回被此路径处理掉的 specIdx 集合（主循环据此跳过），
    /// 无可合并分组时返回 <c>null</c>。
    /// </summary>
    /// <remarks>
    /// 单个聚合（分组大小 1）不走此路径——保留其原有最优路径（尤其 count 的 count-only SIMD 捷径），
    /// 零回归。带任一 Geo/残差谓词时 <see cref="CanUseLegacyAggregateFastPath"/> 恒 false，故本分组自然为空，
    /// 逐点 Geo 约束（#282）完全不受影响。
    /// </remarks>
    private static HashSet<int>? TryAccumulateSharedFieldMultiAggregates(
        Tsdb tsdb,
        MeasurementSchema schema,
        IReadOnlyList<SeriesEntry> matchedSeries,
        WhereClause where,
        long bucketSizeMs,
        IReadOnlyList<AggSpec> aggSpecs,
        SortedDictionary<long, AggSlot[]> bucketAccumulators)
    {
        // 按字段名把满足快路径的 legacy 数值聚合分组（保持 specIdx 顺序）。
        Dictionary<string, List<int>>? byField = null;
        for (int specIdx = 0; specIdx < aggSpecs.Count; specIdx++)
        {
            var spec = aggSpecs[specIdx];
            if (spec.IsCountStar || spec.FieldName is null)
                continue;

            var col = schema.TryGetColumn(spec.FieldName);
            if (!CanUseLegacyAggregateFastPath(spec, col, where))
                continue;

            byField ??= new Dictionary<string, List<int>>(StringComparer.Ordinal);
            if (!byField.TryGetValue(spec.FieldName, out var list))
            {
                list = [];
                byField[spec.FieldName] = list;
            }
            list.Add(specIdx);
        }

        if (byField is null)
            return null;

        HashSet<int>? handled = null;
        foreach (var (fname, specIdxs) in byField)
        {
            // 只有 ≥2 个聚合共享该字段才值得单次扫描；单个保留原路径（含 count 的 count-only 捷径）。
            if (specIdxs.Count < 2)
                continue;

            foreach (var series in matchedSeries)
            {
                SqlExecutor.ThrowIfCancellationRequested();
                var query = new AggregateQuery(
                    series.Id, fname, where.TimeRange, Aggregator.None, bucketSizeMs);

                foreach (var multiBucket in tsdb.Query.ExecuteMultiAggregate(query))
                {
                    if (multiBucket.Count <= 0)
                        continue;
                    SqlExecutionTelemetry.RecordCandidateRows(multiBucket.Count);

                    long bucketStart = bucketSizeMs > 0 ? multiBucket.BucketStart : long.MinValue;
                    if (!bucketAccumulators.TryGetValue(bucketStart, out var slots))
                    {
                        slots = CreateAggSlots(aggSpecs);
                        bucketAccumulators[bucketStart] = slots;
                    }

                    foreach (int specIdx in specIdxs)
                        slots[specIdx].MergeLegacyBucket(
                            multiBucket.Project(aggSpecs[specIdx].LegacyAggregator));
                }
            }

            handled ??= [];
            foreach (int specIdx in specIdxs)
                handled.Add(specIdx);
        }

        return handled;
    }

    /// <summary>
    /// <c>count(*)</c> 语义：计"行/时刻"数——把每个 series 下所有 field 列写过的时间戳取并集去重后计数，
    /// 而非旧实现遍历每个 field 列逐点累加（M 个 field × N 时刻会误返 M×N）。多 series 场景下不同
    /// series 的同一时间戳属于不同的行，分别计入。GROUP BY time(...) 时按桶分别取时间戳并集。
    /// </summary>
    private static void AccumulateCountStar(
        Tsdb tsdb,
        MeasurementSchema schema,
        IReadOnlyList<SeriesEntry> matchedSeries,
        WhereClause where,
        long bucketSizeMs,
        IReadOnlyList<AggSpec> aggSpecs,
        int specIdx,
        SortedDictionary<long, AggSlot[]> bucketAccumulators)
    {
        var fieldNames = schema.FieldColumns.Select(c => c.Name).ToList();

        // #285：单字段 schema 的行/时刻数等于该字段的点数。无逐点谓词时直接复用底层 count
        // 聚合，让完整 block 只合并 descriptor.Count；部分 block 也只解码时间戳。
        if (fieldNames.Count == 1
            && where.Residual is null
            && where.GeoFilters.Count == 0)
        {
            foreach (var series in matchedSeries)
            {
                SqlExecutor.ThrowIfCancellationRequested();
                AccumulateLegacyAggregateFast(
                    tsdb,
                    series.Id,
                    fieldNames[0],
                    where.TimeRange,
                    bucketSizeMs,
                    aggSpecs[specIdx],
                    aggSpecs,
                    specIdx,
                    bucketAccumulators);
            }
            return;
        }

        var residualFieldCols = where.Residual is null
            ? []
            : GetResidualFieldDependencies(where.Residual, schema).Distinct(StringComparer.Ordinal).ToList();

        foreach (var series in matchedSeries)
        {
            SqlExecutor.ThrowIfCancellationRequested();
            // #285：无 residual / Geo 时，各 field 的点流均已按时间升序。用最小堆做 k-way merge，
            // 同一时间戳只更新一次 count(*)，把 O(N) HashSet 峰值降为 O(field-count)。
            if (where.Residual is null && where.GeoFilters.Count == 0)
            {
                var streams = fieldNames.Select(fname =>
                    QueryPointsStream(tsdb, series.Id, fname, where.TimeRange));

                foreach (long timestamp in EnumerateDistinctTimestamps(streams))
                {
                    SqlExecutor.ThrowIfCancellationRequested();
                    long bucketStart = bucketSizeMs > 0
                        ? TimeBucket.Floor(timestamp, bucketSizeMs)
                        : long.MinValue;

                    if (!bucketAccumulators.TryGetValue(bucketStart, out var slots))
                    {
                        slots = CreateAggSlots(aggSpecs);
                        bucketAccumulators[bucketStart] = slots;
                    }

                    slots[specIdx].UpdateCount(timestamp);
                }
                continue;
            }

            // 每个 bucket 下该 series 所有 field 列出现过的时间戳并集 = 行/时刻集合。
            var bucketTimestamps = new Dictionary<long, HashSet<long>>();

            // #282：跨字段 Geo 谓词作为时间戳级约束（Geo 挂 GeoPoint 字段，count(*) 覆盖全部字段）。
            var geoAllowed = BuildGeoAllowedTimestamps(tsdb, series, where.TimeRange, where.GeoFilters);

            foreach (var fname in fieldNames)
            {
                SqlExecutor.ThrowIfCancellationRequested();
                // #284：时间戳并集只需单趟迭代，惰性枚举免物化。
                foreach (var dp in QueryPointsStream(tsdb, series.Id, fname, where.TimeRange))
                {
                    SqlExecutor.ThrowIfCancellationRequested();
                    // #282：仅纳入 Geo 谓词命中时刻的行；否则 speed 等非 Geo 字段会把未命中时刻计入并集。
                    if (geoAllowed is not null && !geoAllowed.Contains(dp.Timestamp))
                        continue;

                    long bucketStart = bucketSizeMs > 0
                        ? TimeBucket.Floor(dp.Timestamp, bucketSizeMs)
                        : long.MinValue;

                    if (!bucketTimestamps.TryGetValue(bucketStart, out var set))
                    {
                        set = [];
                        bucketTimestamps[bucketStart] = set;
                    }
                    set.Add(dp.Timestamp);
                }
            }

            // #217：残差谓词过滤——count(*) 只计残差在该时刻确定为 TRUE 的行。
            var residualLookups = BuildResidualLookups(tsdb, series, where.TimeRange, residualFieldCols);

            foreach (var (bucketStart, timestamps) in bucketTimestamps)
            {
                SqlExecutor.ThrowIfCancellationRequested();
                if (!bucketAccumulators.TryGetValue(bucketStart, out var slots))
                {
                    slots = CreateAggSlots(aggSpecs);
                    bucketAccumulators[bucketStart] = slots;
                }

                foreach (var ts in timestamps)
                {
                    SqlExecutor.ThrowIfCancellationRequested();
                    if (where.Residual is not null
                        && !ResidualHoldsAtPoint(where.Residual, ts, series, residualLookups))
                        continue;
                    slots[specIdx].UpdateCount(ts);
                }
            }
        }
    }

    /// <summary>无字段依赖的投影沿用 count(*) 的按序列时间轴，重复时刻只产出一次。</summary>
    private static IEnumerable<long> EnumerateSeriesTimestamps(
        Tsdb tsdb, MeasurementSchema schema, SeriesEntry series, TimeRange range)
        => schema.FieldColumns.Skip(MaxOrderedPointCursors).Any()
            ? EnumerateWideTimeline(tsdb, [series], schema.FieldColumns.Select(static column => column.Name).ToArray(),
                range, QueryDirection.Ascending, readView: null).Select(static key => key.Timestamp)
            : EnumerateDistinctTimestamps(schema.FieldColumns.Select(column =>
                QueryPointsStream(tsdb, series.Id, column.Name, range)));

    /// <summary>
    /// 合并多路同向点流并只产出不同时间戳；工作集只与流数量有关。
    /// </summary>
    internal static IEnumerable<long> EnumerateDistinctTimestamps(
        IEnumerable<IEnumerable<DataPoint>> streams, QueryDirection direction = QueryDirection.Ascending)
    {
        var enumerators = streams.Select(static stream => stream.GetEnumerator()).ToArray();
        var queue = new PriorityQueue<int, (long Timestamp, int StreamIndex)>();

        try
        {
            for (int i = 0; i < enumerators.Length; i++)
            {
                SqlExecutor.ThrowIfCancellationRequested();
                if (enumerators[i].MoveNext())
                    queue.Enqueue(i, RawRowPriority(enumerators[i].Current.Timestamp, i, direction));
            }

            bool hasLast = false;
            long lastTimestamp = 0;
            while (queue.TryDequeue(out int streamIndex, out _))
            {
                SqlExecutor.ThrowIfCancellationRequested();
                long timestamp = enumerators[streamIndex].Current.Timestamp;
                if (enumerators[streamIndex].MoveNext())
                {
                    queue.Enqueue(
                        streamIndex,
                        RawRowPriority(enumerators[streamIndex].Current.Timestamp, streamIndex, direction));
                }

                if (!hasLast || timestamp != lastTimestamp)
                {
                    hasLast = true;
                    lastTimestamp = timestamp;
                    yield return timestamp;
                }
            }
        }
        finally
        {
            foreach (var enumerator in enumerators)
                enumerator.Dispose();
        }
    }

    private static AggSlot[] CreateAggSlots(IReadOnlyList<AggSpec> aggSpecs, bool grouped = false)
    {
        var slots = new AggSlot[aggSpecs.Count];
        for (int i = 0; i < slots.Length; i++)
            slots[i] = AggSlot.Create(aggSpecs[i], grouped);
        return slots;
    }

    private static bool CanUseExtendedAggregateSketchPath(
        AggSpec spec,
        long bucketSizeMs)
    {
        return spec.IsExtended
            && !spec.IsDistinct
            && bucketSizeMs <= 0
            && spec.FieldName is not null
            && spec.FieldType is FieldType.Float64 or FieldType.Int64 or FieldType.Boolean;
    }

    private static bool CanUseLegacyAggregateFastPath(
        AggSpec spec,
        MeasurementColumn? column,
        WhereClause where)
    {
        if (spec.IsExtended
            || spec.IsDistinct
            || spec.IsCountStar
            || where.Residual is not null
            || where.GeoFilters.Count != 0)
        {
            return false;
        }

        if (spec.LegacyAggregator is not (Aggregator.Count or Aggregator.Sum or Aggregator.Min or Aggregator.Max or Aggregator.Avg))
            return false;

        // count(string/vector/geopoint) 仍保留逐点路径；底层聚合快路径当前只保证数值/布尔字段。
        return column?.DataType is FieldType.Float64 or FieldType.Int64 or FieldType.Boolean;
    }

    private static void AccumulateLegacyAggregateFast(
        Tsdb tsdb,
        ulong seriesId,
        string fieldName,
        TimeRange range,
        long bucketSizeMs,
        AggSpec spec,
        IReadOnlyList<AggSpec> aggSpecs,
        int specIdx,
        SortedDictionary<long, AggSlot[]> bucketAccumulators)
    {
        var query = new AggregateQuery(seriesId, fieldName, range, spec.LegacyAggregator, bucketSizeMs);
        foreach (var bucket in tsdb.Query.Execute(query))
        {
            if (bucket.Count <= 0)
                continue;
            SqlExecutionTelemetry.RecordCandidateRows(bucket.Count);

            long bucketStart = bucketSizeMs > 0 ? bucket.BucketStart : long.MinValue;
            if (!bucketAccumulators.TryGetValue(bucketStart, out var slots))
            {
                slots = CreateAggSlots(aggSpecs);
                bucketAccumulators[bucketStart] = slots;
            }

            slots[specIdx].MergeLegacyBucket(bucket);
        }
    }

    private static double FieldValueToDouble(FieldValue v, MeasurementColumn? col)
    {
        if (v.TryGetNumeric(out var d)) return d;
        throw new InvalidOperationException(
            $"聚合仅支持数值字段（列 '{col?.Name ?? "?"}' 的类型为 {v.Type}）。");
    }

    private static object ComputeLegacyAggregateValue(Aggregator agg, BucketState st) => agg switch
    {
        Aggregator.Count => (object)st.Count,
        Aggregator.Sum => st.Sum,
        Aggregator.Min => st.Count == 0 ? 0.0 : st.Min,
        Aggregator.Max => st.Count == 0 ? 0.0 : st.Max,
        Aggregator.Avg => st.Count == 0 ? 0.0 : st.Sum / st.Count,
        Aggregator.First => st.Count == 0 ? 0.0 : st.FirstValue,
        Aggregator.Last => st.Count == 0 ? 0.0 : st.LastValue,
        _ => throw new InvalidOperationException($"不支持的聚合 {agg}。"),
    };

    private static AggSpec ResolveAggregateSpec(
        FunctionCallExpression fn,
        string columnName,
        MeasurementSchema schema)
    {
        if (!FunctionRegistry.TryGetAggregate(fn.Name, out var aggregate))
            throw new InvalidOperationException($"未知聚合函数 '{fn.Name}'。");

        var fieldName = aggregate.ResolveFieldName(fn, schema);
        var fieldColumn = fieldName is null ? null : schema.TryGetColumn(fieldName);
        if (fieldColumn is not null && !aggregate.AcceptedFieldTypes.Supports(fieldColumn.DataType))
        {
            throw new InvalidOperationException(
                $"聚合函数 {aggregate.Name} 不支持 {fieldColumn.DataType} 字段 '{fieldColumn.Name}'。");
        }

        if (aggregate.LegacyAggregator is { } legacy)
        {
            bool requiresFieldValueAccumulator = legacy is Aggregator.First or Aggregator.Last
                || (legacy is Aggregator.Min or Aggregator.Max
                    && fieldColumn?.DataType is FieldType.String or FieldType.Boolean);
            return requiresFieldValueAccumulator
                ? new AggSpec(columnName, legacy, fieldName, fieldColumn?.DataType,
                    ExtendedFunction: aggregate, ExtendedCall: fn, Schema: schema, IsDistinct: fn.IsDistinct)
                : new AggSpec(columnName, legacy, fieldName, fieldColumn?.DataType,
                    ExtendedFunction: null, ExtendedCall: null, Schema: null, IsDistinct: fn.IsDistinct);
        }

        // 扩展聚合：保留函数与 AST 引用以便每个桶按需创建独立累加器。
        return new AggSpec(columnName, default, fieldName, fieldColumn?.DataType,
            ExtendedFunction: aggregate, ExtendedCall: fn, Schema: schema, IsDistinct: fn.IsDistinct);
    }

    private sealed record AggSpec(
        string ColumnName,
        Aggregator LegacyAggregator,
        string? FieldName,
        FieldType? FieldType,
        IAggregateFunction? ExtendedFunction,
        FunctionCallExpression? ExtendedCall,
        MeasurementSchema? Schema,
        bool IsDistinct)
    {
        public bool IsExtended => ExtendedFunction is not null;
        public bool IsCountStar => !IsExtended && !IsDistinct && LegacyAggregator == Aggregator.Count && FieldName is null;
    }

    /// <summary>每个 (bucket × spec) 的累加槽：legacy 走 <see cref="BucketState"/>，扩展聚合走累加器。</summary>
    private sealed class AggSlot
    {
        private readonly AggSpec _spec;
        private BucketState _legacy = BucketState.Empty;
        private readonly IAggregateAccumulator? _extended;
        private readonly HashSet<FieldValue>? _distinctValues;
        private readonly bool _grouped;
        private bool _hasValue;
        private long _integerSum;

        private AggSlot(AggSpec spec, IAggregateAccumulator? extended, bool grouped)
        {
            _spec = spec;
            _extended = extended;
            _distinctValues = spec.IsDistinct ? new HashSet<FieldValue>() : null;
            _grouped = grouped;
        }

        public static AggSlot Create(AggSpec spec, bool grouped = false)
        {
            if (!spec.IsExtended)
                return new AggSlot(spec, extended: null, grouped);

            var accumulator = spec.ExtendedFunction!.CreateAccumulator(spec.ExtendedCall!, spec.Schema!)
                ?? throw new InvalidOperationException(
                    $"扩展聚合 '{spec.ExtendedFunction.Name}' 未返回累加器实例。");
            return new AggSlot(spec, accumulator, grouped);
        }

        public void UpdateCount(long timestamp)
        {
            if (_extended is not null)
                throw new InvalidOperationException("扩展聚合不支持 count-only 更新路径。");
            _hasValue = true;
            _legacy = _legacy.Update(timestamp, 0.0);
        }

        public void Update(long timestamp, FieldValue value, MeasurementColumn? col)
        {
            if (_distinctValues is not null && !_distinctValues.Add(value))
                return;

            _hasValue = true;
            if (_grouped && _spec.FieldType == FieldType.Int64
                && _spec.LegacyAggregator == Aggregator.Sum && _extended is null)
            {
                _integerSum = checked(_integerSum + value.AsLong());
                return;
            }

            if (_extended is null)
            {
                _legacy = _spec.LegacyAggregator == Aggregator.Count
                    ? _legacy.Update(timestamp, 0d)
                    : _legacy.Update(timestamp, FieldValueToDouble(value, col));
            }
            else
            {
                _extended.Add(timestamp, value);
            }
        }

        public void MergeLegacyBucket(AggregateBucket bucket)
        {
            if (_extended is not null)
                throw new InvalidOperationException("扩展聚合不支持 legacy bucket 合并路径。");
            _legacy = _legacy.Merge(_spec.LegacyAggregator, bucket);
        }

        public bool TryUpdateExtendedFromSidecar(
            Tsdb tsdb,
            ulong seriesId,
            string fieldName,
            TimeRange range,
            out long observedCount)
        {
            observedCount = 0;
            if (_extended is null)
                return false;

            return tsdb.Query.TryAddExtendedAggregateSketches(
                seriesId,
                fieldName,
                range,
                _extended,
                out observedCount);
        }

        public object? Finalize()
        {
            if (_grouped && !_hasValue)
                return _spec.LegacyAggregator == Aggregator.Count && _extended is null ? 0L : null;
            if (_grouped && _spec.FieldType == FieldType.Int64
                && _spec.LegacyAggregator == Aggregator.Sum && _extended is null)
                return _integerSum;
            return _extended is not null
                ? _extended.Finalize()
                : ComputeLegacyAggregateValue(_spec.LegacyAggregator, _legacy);
        }
    }

    private readonly record struct BucketState(
        long Count,
        double Sum,
        double Min,
        double Max,
        long FirstTimestamp,
        double FirstValue,
        long LastTimestamp,
        double LastValue)
    {
        public static BucketState Empty => new(0, 0, double.PositiveInfinity, double.NegativeInfinity, long.MaxValue, 0, long.MinValue, 0);

        public BucketState Update(long timestamp, double value)
        {
            return new BucketState(
                Count + 1,
                Sum + value,
                value < Min ? value : Min,
                value > Max ? value : Max,
                timestamp < FirstTimestamp ? timestamp : FirstTimestamp,
                timestamp < FirstTimestamp ? value : FirstValue,
                timestamp > LastTimestamp ? timestamp : LastTimestamp,
                timestamp > LastTimestamp ? value : LastValue);
        }

        public BucketState Merge(Aggregator aggregator, AggregateBucket bucket)
        {
            if (bucket.Count <= 0)
                return this;

            return aggregator switch
            {
                Aggregator.Count => this with { Count = Count + bucket.Count },
                Aggregator.Sum => this with
                {
                    Count = Count + bucket.Count,
                    Sum = Sum + bucket.Value,
                },
                Aggregator.Avg => this with
                {
                    Count = Count + bucket.Count,
                    Sum = Sum + bucket.Value * bucket.Count,
                },
                Aggregator.Min => this with
                {
                    Count = Count + bucket.Count,
                    Min = Count == 0 || bucket.Value < Min ? bucket.Value : Min,
                },
                Aggregator.Max => this with
                {
                    Count = Count + bucket.Count,
                    Max = Count == 0 || bucket.Value > Max ? bucket.Value : Max,
                },
                _ => throw new InvalidOperationException($"不支持通过 bucket 合并的聚合 {aggregator}。"),
            };
        }
    }
}

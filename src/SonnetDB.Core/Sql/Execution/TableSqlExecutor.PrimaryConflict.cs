using SonnetDB.Sql.Ast;
using SonnetDB.Tables;

namespace SonnetDB.Sql.Execution;

internal static partial class TableSqlExecutor
{
    /// <summary>输入行已完成类型转换。定位键按行引用复用，同一语句内后面的候选可看到前面已接受的行。</summary>
    private sealed class PrimaryConflictIndex(Dictionary<object?[], string> inputKeys, Dictionary<string, TableRow> rows)
    {
        internal TableRow? Find(object?[] input)
        {
            if (!rows.TryGetValue(inputKeys[input], out var row))
                return null;
            SqlExecutionTelemetry.RecordExaminedRows(1);
            return row;
        }

        internal void Set(object?[] input, TableRow row) => rows[inputKeys[input]] = row;
    }

    /// <summary>
    /// 对显式、按主键顺序匹配的 DO UPDATE，以一个稳定快照读取本批不同主键。
    /// 只接受物理键与 SQL 相等语义一致的列。浮点正负零、时间精度转换、唯一索引等保留完整冲突查询。
    /// </summary>
    private static PrimaryConflictIndex? LoadPrimaryConflicts(TableStore store, TableSchema schema,
        SqlOnConflictClause clause, IReadOnlyList<object?[]> input, IReadOnlyList<TableRowMutation> buffered)
    {
        if (clause.Action != SqlOnConflictAction.DoUpdate || schema.PrimaryKey.Count == 0
            || !schema.PrimaryKey.SequenceEqual(clause.TargetColumns, StringComparer.Ordinal)
            || !ReferenceEquals(schema, store.Schema))
            return null;
        foreach (string name in schema.PrimaryKey)
        {
            var column = schema.TryGetColumn(name)!;
            if (column.IsRowVersion || column.IsAutoIncrement || column.DataType is not
                (TableColumnType.Int64 or TableColumnType.String or TableColumnType.Boolean or TableColumnType.Blob))
                return null;
        }

        var inputKeys = new Dictionary<object?[], string>(input.Count, ReferenceEqualityComparer.Instance);
        var distinct = new Dictionary<string, byte[]>(input.Count, StringComparer.Ordinal);
        foreach (var values in input)
        {
            SqlExecutor.ThrowIfCancellationRequested();
            byte[] encoded = TableKeyCodec.EncodePrimaryKey(schema, values);
            string key = Convert.ToHexString(encoded);
            inputKeys.Add(values, key);
            distinct.TryAdd(key, encoded);
        }

        var committed = store.GetByEncodedPrimaryKeys(schema, distinct.Values.ToArray());
        SqlExecutionTelemetry.RecordAccessPath("primary_key_in");
        SqlExecutionTelemetry.RecordCandidateRows(committed.Count);
        var rows = new Dictionary<string, TableRow>(distinct.Count, StringComparer.Ordinal);
        foreach (var row in committed)
        {
            SqlExecutor.ThrowIfCancellationRequested();
            SqlRowRetentionBudget.RetainForExecution(row.Values);
            rows.Add(Convert.ToHexString(row.PrimaryKey.Span), row);
        }

        // 与 ApplyMutationOverlay 的顺序一致，先移除旧键，再加入新键，避免事务内主键迁移残留。
        foreach (var mutation in buffered)
        {
            SqlExecutor.ThrowIfCancellationRequested();
            if (mutation.PrimaryKeyValues != null)
                rows.Remove(Convert.ToHexString(TableRowIdentity.TargetKey(schema, mutation)));
            if (mutation.NewValues == null)
                continue;
            byte[] encoded = TableRowIdentity.CurrentKey(schema, mutation);
            string key = Convert.ToHexString(encoded);
            if (!distinct.ContainsKey(key))
                continue;
            SqlRowRetentionBudget.RetainForExecution(mutation.NewValues);
            rows[key] = new TableRow(mutation.NewValues.ToArray(), encoded);
        }
        return new PrimaryConflictIndex(inputKeys, rows);
    }
}

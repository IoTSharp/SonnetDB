using SonnetDB.Kv;
using SonnetDB.Routines;
using SonnetDB.Sql.Ast;
using SonnetDB.Sql.Execution;

namespace SonnetDB.Tables;

public sealed partial class TableStore
{
    internal sealed record InsertPreparation(
        TableStore Store, TableSchema Schema, KvKeyspace Keyspace, long Generation,
        PreparedTableBatch? Batch, RoutineManager Routines)
    {
        internal IReadOnlyList<KvBatchMutation>? EncodedRows { get; init; }
    }

    internal Action? InsertBatchPreparedTestHook { get; set; }
    // false 表示主行已在锁外编码，true 表示已在提交复核中选用预编码结果。
    internal Action<bool>? InsertEncodingTestHook { get; set; }

    // 只处理无自增及二级索引的显式主键表，PrepareBatchLocked 在该范围内仅构造私有行和操作。
    internal InsertPreparation PrepareInsertBeforePublication(
        TableSchema schema, IReadOnlyList<TableRowMutation> mutations, RoutineManager routines)
    {
        InsertPreparation preparation;
        bool encodeRows;
        lock (_sync)
        {
            ThrowIfDisposedLocked();
            if (!ReferenceEquals(schema, _schema))
                throw MutationTargetChanged(schema, SqlTriggerEvent.Insert);
            SqlExecutor.ThrowIfCancellationRequested();
            var batch = TableLockOperation.TryPrepare(RowLocks!, () => PrepareBatchLocked(mutations));
            preparation = new InsertPreparation(this, schema, _keyspace, _keyspace.Generation, batch, routines);
            encodeRows = _keyspace.SharedStore is not null && _onlineIndexBuild is null;
        }
        if (preparation.Batch is { } prepared)
        {
            if (encodeRows)
            {
                preparation = preparation with { EncodedRows = EncodeInsertRows(prepared) };
                InsertEncodingTestHook?.Invoke(false);
            }
            InsertBatchPreparedTestHook?.Invoke();
        }
        return preparation;
    }

    // 已排除显式索引和自增，批次内的主键已去重，预演已确认原行不存在。
    // 仅编码逻辑主行，存储前缀、行数元数据、序号及 WAL 均由共享提交层生成。
    private static KvBatchMutation[] EncodeInsertRows(PreparedTableBatch batch)
    {
        var rows = new KvBatchMutation[batch.Operations.Count];
        for (int index = 0; index < rows.Length; index++)
        {
            SqlExecutor.ThrowIfCancellationRequested();
            TableMutationOperation operation = batch.Operations[index];
            if (operation.OldRow is not null || operation.NewRow is null)
                throw new InvalidOperationException("主行预编码只接受已验证的新增行。");
            rows[index] = KvBatchMutation.Put(operation.RowKey, TableRowCodec.Encode(batch.Schema, operation.NewRow.Values));
        }
        return rows;
    }

    // 只有原预演批次经过了管理锁内的身份、依赖和代际复核才能复用。
    // 在线索引还未进入 schema，必须单独核对，避免遗漏页间 DML 双写。
    internal (KvKeyspace Keyspace, IReadOnlyList<KvBatchMutation> Mutations, long Sequence, long Generation)
        PrepareSharedInsertLocked(PreparedTableBatch batch, InsertPreparation preparation)
    {
        if (!ReferenceEquals(preparation.Batch, batch) || preparation.EncodedRows is not { } rows
            || _onlineIndexBuild is not null)
            return PrepareSharedBatch(batch);
        ValidatePreparedBatchLocked(batch);
        _ = checked(_rowCount + batch.RowCountDelta);
        InsertEncodingTestHook?.Invoke(true);
        return (_keyspace, rows, batch.Sequence, batch.Generation);
    }

    // 此时管理锁和存储锁均已持有。发生普通写入则重新准备；换代不可按旧对象提交。
    internal PreparedTableBatch? RecheckInsertLocked(InsertPreparation preparation)
    {
        ThrowIfDisposedLocked();
        if (!ReferenceEquals(preparation.Store, this) || !ReferenceEquals(preparation.Schema, _schema)
            || !ReferenceEquals(preparation.Keyspace, _keyspace) || preparation.Generation != _keyspace.Generation)
            throw MutationTargetChanged(preparation.Schema, SqlTriggerEvent.Insert);
        if (preparation.Batch is not { } batch || batch.Sequence != _keyspace.LastSequence)
            return null;
        ValidatePreparedBatchLocked(batch);
        return batch;
    }
}

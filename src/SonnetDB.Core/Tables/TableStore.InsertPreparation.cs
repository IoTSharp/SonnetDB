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
        internal IReadOnlyList<KvBatchMutation>? EncodedMutations { get; init; }
    }

    internal Action? InsertBatchPreparedTestHook { get; set; }
    // false 表示主行和已发布索引已在锁外编码，true 表示已在提交复核中选用预编码结果。
    internal Action<bool>? InsertEncodingTestHook { get; set; }

    // 只处理无自增及唯一二级索引的显式主键表，PrepareBatchLocked 在该范围内仅构造私有行和操作。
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
                preparation = preparation with { EncodedMutations = EncodeInsertMutations(prepared) };
                InsertEncodingTestHook?.Invoke(false);
            }
            InsertBatchPreparedTestHook?.Invoke();
        }
        return preparation;
    }

    // 非唯一索引键包含主键后缀。批内主键已去重且预演已确认原行不存在，
    // 因而可一次性生成主行及其索引项，存储前缀、行数元数据、序号及 WAL 仍由共享提交层生成。
    private static IReadOnlyList<KvBatchMutation> EncodeInsertMutations(PreparedTableBatch batch)
    {
        var mutations = new List<KvBatchMutation>(batch.Operations.Count);
        foreach (TableMutationOperation operation in batch.Operations)
        {
            SqlExecutor.ThrowIfCancellationRequested();
            if (operation.OldRow is not null || operation.NewRow is null)
                throw new InvalidOperationException("主行预编码只接受已验证的新增行。");
            mutations.Add(KvBatchMutation.Put(operation.RowKey, TableRowCodec.Encode(batch.Schema, operation.NewRow.Values)));
            foreach (var entry in BuildIndexEntries(batch.Schema, operation.NewRow))
                mutations.Add(KvBatchMutation.Put(entry.Key, entry.Value));
        }
        return mutations;
    }

    // 只有原预演批次经过了管理锁内的身份、依赖和代际复核才能复用。
    // 在线索引还未进入 schema，必须单独核对，避免遗漏页间 DML 双写。
    internal (KvKeyspace Keyspace, IReadOnlyList<KvBatchMutation> Mutations, long Sequence, long Generation)
        PrepareSharedInsertLocked(PreparedTableBatch batch, InsertPreparation preparation)
    {
        if (!ReferenceEquals(preparation.Batch, batch) || preparation.EncodedMutations is not { } mutations
            || _onlineIndexBuild is not null)
            return PrepareSharedBatch(batch);
        ValidatePreparedBatchLocked(batch);
        _ = checked(_rowCount + batch.RowCountDelta);
        InsertEncodingTestHook?.Invoke(true);
        return (_keyspace, mutations, batch.Sequence, batch.Generation);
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

using SonnetDB.Kv;
using SonnetDB.Routines;
using SonnetDB.Sql.Ast;
using SonnetDB.Sql.Execution;

namespace SonnetDB.Tables;

public sealed partial class TableStore
{
    internal sealed record InsertPreparation(
        TableStore Store, TableSchema Schema, KvKeyspace Keyspace, long Generation,
        PreparedTableBatch? Batch, RoutineManager Routines);

    internal Action? InsertBatchPreparedTestHook { get; set; }

    // 只处理无自增及二级索引的显式主键表，PrepareBatchLocked 在该范围内仅构造私有行和操作。
    internal InsertPreparation PrepareInsertBeforePublication(
        TableSchema schema, IReadOnlyList<TableRowMutation> mutations, RoutineManager routines)
    {
        InsertPreparation preparation;
        lock (_sync)
        {
            ThrowIfDisposedLocked();
            if (!ReferenceEquals(schema, _schema))
                throw MutationTargetChanged(schema, SqlTriggerEvent.Insert);
            SqlExecutor.ThrowIfCancellationRequested();
            var batch = TableLockOperation.TryPrepare(RowLocks!, () => PrepareBatchLocked(mutations));
            preparation = new InsertPreparation(this, schema, _keyspace, _keyspace.Generation, batch, routines);
        }
        if (preparation.Batch is not null)
            InsertBatchPreparedTestHook?.Invoke();
        return preparation;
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

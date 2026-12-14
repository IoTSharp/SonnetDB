using SonnetDB.Kv;
using SonnetDB.Sql.Ast;

namespace SonnetDB.Tables;

public sealed partial class TableStore
{
    // 仅在一次 UPDATE 或 DELETE 内传递，空行也需要复核，避免遗漏准备完成后的 INSERT。
    internal readonly record struct MutationRead(
        TableStore Store, KvKeyspace Keyspace, long Generation, long Sequence,
        IReadOnlyList<object?> PrimaryKey, TableRow? Row, SqlTriggerEvent Operation);

    internal Action? MutationReadPreparedTestHook { get; set; }

    /// <summary>在同一表读锁内绑定 keyspace 身份、发布序号和查询结果，退出时释放全部存储锁。</summary>
    internal MutationRead PrepareMutationRead(
        TableSchema plannedSchema, IReadOnlyList<object?> primaryKey, SqlTriggerEvent operation)
    {
        MutationRead read;
        using (AcquireReadLock())
        {
            ThrowIfDisposedLocked();
            if (!ReferenceEquals(plannedSchema, _schema))
                throw MutationTargetChanged(plannedSchema, operation);
            read = new MutationRead(this, _keyspace, _keyspace.Generation, _keyspace.LastSequence,
                primaryKey, GetByPrimaryKey(primaryKey), operation);
        }
        MutationReadPreparedTestHook?.Invoke();
        return read;
    }

    /// <summary>调用方持有表管理锁。目标代际变化要求重新绑定，普通写入仅使预读失效。</summary>
    internal TableRow? ResolveMutationRead(TableSchema plannedSchema, MutationRead read)
    {
        using (AcquireReadLock())
        {
            ThrowIfDisposedLocked();
            if (!ReferenceEquals(plannedSchema, _schema) || !ReferenceEquals(read.Keyspace, _keyspace)
                || read.Generation != _keyspace.Generation)
                throw MutationTargetChanged(plannedSchema, read.Operation);
            return read.Sequence == _keyspace.LastSequence ? read.Row : GetByPrimaryKey(read.PrimaryKey);
        }
    }

    internal static TableConstraintException MutationTargetChanged(TableSchema schema, SqlTriggerEvent operation)
        => new(TableConstraintException.ConcurrencyConflict, schema.Name,
            operation switch
            {
                SqlTriggerEvent.Insert => "insert_target",
                SqlTriggerEvent.Delete => "delete_target",
                _ => "update_target",
            },
            $"table '{schema.Name}' 的写入目标在准备期间发生变化，请重新绑定后重试。");
}

using SonnetDB.Sql.Execution;

namespace SonnetDB.Kv;

/// <summary>
/// 管理同一个 SonnetDB 数据库目录下的 KV Keyspace。
/// </summary>
public sealed class KvKeyspaceManager : IDisposable
{
    private const string MeasurementVectorReplacementDirectoryName = "measurement-vector-replacements";
    private readonly object _sync = new();
    private readonly Dictionary<string, KvKeyspace> _opened = new(StringComparer.Ordinal);
    private readonly KvOptions _options;
    private readonly KvDiskReadBudget _diskReadBudget;
    private KvKeyspace? _measurementVectorReplacements;
    private bool _disposed;
    private int _expirationMaintenanceStart;

    /// <summary>
    /// 初始化 KV Keyspace 管理器。
    /// </summary>
    /// <param name="rootDirectory">KV 根目录。</param>
    /// <param name="options">KV 存储选项。</param>
    public KvKeyspaceManager(string rootDirectory, KvOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(rootDirectory);
        RootDirectory = rootDirectory;
        _options = options ?? KvOptions.Default;
        _diskReadBudget = new KvDiskReadBudget(
            _options.MaxConcurrentStateReads,
            _options.MaxQueuedStateReads,
            TimeSpan.FromMilliseconds(_options.StateReadWaitTimeoutMilliseconds));
        Directory.CreateDirectory(KeyspacesDirectory);
    }

    /// <summary>KV 根目录。</summary>
    public string RootDirectory { get; }

    /// <summary>Keyspace 集合目录。</summary>
    public string KeyspacesDirectory => Path.Combine(RootDirectory, "keyspaces");

    /// <summary>
    /// 打开（不存在则创建）指定 keyspace。
    /// </summary>
    /// <param name="name">Keyspace 名称，只允许字母、数字、点、下划线和短横线。</param>
    /// <returns>已打开的 <see cref="KvKeyspace"/> 实例。</returns>
    public KvKeyspace Open(string name)
        => OpenCore(name);

    internal KvKeyspace? TryGetOpened(string name)
    {
        ValidateName(name);
        SqlRagResourceScope.Demand(name);
        lock (_sync)
        {
            ThrowIfDisposed();
            return _opened.TryGetValue(name, out var keyspace) && !keyspace.IsDisposed ? keyspace : null;
        }
    }

    internal KvKeyspace OpenMeasurementVectorReplacements()
    {
        lock (_sync)
        {
            ThrowIfDisposed();
            if (_measurementVectorReplacements is { IsDisposed: false } existing)
                return existing;
            _measurementVectorReplacements = KvKeyspace.Open(
                MeasurementVectorReplacementDirectoryName,
                MeasurementVectorReplacementDirectory,
                _options with { SyncWalOnEveryWrite = true },
                _diskReadBudget);
            return _measurementVectorReplacements;
        }
    }

    internal string MeasurementVectorReplacementDirectory =>
        Path.Combine(RootDirectory, "internal", MeasurementVectorReplacementDirectoryName);

    private KvKeyspace OpenCore(string name)
    {
        ValidateName(name);
        SqlRagResourceScope.Demand(name);

        lock (_sync)
        {
            ThrowIfDisposed();
            if (_opened.TryGetValue(name, out var existing) && !existing.IsDisposed)
                return existing;

            string root = Path.Combine(KeyspacesDirectory, name);
            var keyspace = KvKeyspace.Open(name, root, _options, _diskReadBudget);
            _opened[name] = keyspace;
            return keyspace;
        }
    }

    /// <summary>
    /// 枚举磁盘上已经存在的 keyspace 名称。
    /// </summary>
    /// <returns>按名称升序排列的 keyspace 名称快照。</returns>
    public IReadOnlyList<string> List()
    {
        lock (_sync)
        {
            ThrowIfDisposed();
            if (!Directory.Exists(KeyspacesDirectory))
                return Array.Empty<string>();

            var names = Directory.EnumerateDirectories(KeyspacesDirectory)
                .Select(Path.GetFileName)
                .Where(static x => x is not null && IsValidName(x))
                .Select(static x => x!)
                .Order(StringComparer.Ordinal)
                .ToArray();
            return names;
        }
    }

    /// <summary>
    /// 为当前已打开的 keyspace 创建一致快照，并返回成功 checkpoint 的 keyspace 名称。
    /// </summary>
    public IReadOnlyList<string> CheckpointOpened()
    {
        lock (_sync)
        {
            ThrowIfDisposed();
            var names = new List<string>(_opened.Count);
            foreach (var pair in _opened.OrderBy(static x => x.Key, StringComparer.Ordinal))
            {
                if (pair.Value.IsDisposed)
                    continue;

                pair.Value.CreateSnapshot();
                names.Add(pair.Key);
            }

            _measurementVectorReplacements?.CreateSnapshot();

            return names.AsReadOnly();
        }
    }

    /// <summary>备份期间稳定已打开的实例集合，阻止新打开或删除目录与版本捕获交错。</summary>
    internal T ExecuteConsistentBackup<T>(Func<T> action)
    {
        lock (_sync)
        {
            ThrowIfDisposed();
            return action();
        }
    }

    /// <summary>删除 generation manager 已确认不再被查询租用的独占 keyspace。</summary>
    /// <param name="name">Keyspace 名称。</param>
    /// <returns>物理目录存在并删除时返回 <see langword="true"/>。</returns>
    internal bool Drop(string name)
    {
        ValidateName(name);
        SqlRagResourceScope.Demand(name);

        lock (_sync)
        {
            ThrowIfDisposed();
            if (_opened.Remove(name, out KvKeyspace? keyspace))
                keyspace.Dispose();

            string root = Path.Combine(KeyspacesDirectory, name);
            if (!Directory.Exists(root))
                return false;
            Directory.Delete(root, recursive: true);
            return true;
        }
    }

    /// <summary>
    /// 清理当前已打开 keyspace 中的过期 key。
    /// </summary>
    /// <param name="utcNow">用于判定过期的 UTC 时间。</param>
    /// <param name="limitPerKeyspace">每个 keyspace 最多清理数量；为空表示不限制。</param>
    /// <returns>实际清理的 key 总数。</returns>
    public int CleanExpiredOpened(DateTimeOffset? utcNow = null, int? limitPerKeyspace = null)
    {
        lock (_sync)
        {
            ThrowIfDisposed();
            int removed = 0;
            foreach (var keyspace in _opened.Values)
            {
                if (!keyspace.IsDisposed)
                    removed += keyspace.CleanExpired(utcNow, limitPerKeyspace);
            }

            return removed;
        }
    }

    /// <summary>后台维护只在管理器锁内取得快照，逐库有界清理并轮换起点，点读其它库无需等待大库扫描。</summary>
    internal int CleanExpiredOpenedMaintenance(DateTimeOffset utcNow, int limitPerKeyspace, CancellationToken cancellationToken)
    {
        KvKeyspace[] opened;
        lock (_sync)
        {
            ThrowIfDisposed();
            opened = _opened.Values.ToArray();
        }
        if (opened.Length == 0)
            return 0;
        int start = (int)((uint)Volatile.Read(ref _expirationMaintenanceStart) % (uint)opened.Length);
        int removed = 0;
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        for (int index = 0; index < opened.Length && elapsed.Elapsed < TimeSpan.FromSeconds(2); index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var keyspace = opened[(start + index) % opened.Length];
            try
            {
                if (!keyspace.IsDisposed)
                    removed += keyspace.CleanExpiredMaintenance(utcNow, limitPerKeyspace, cancellationToken);
            }
            catch (ObjectDisposedException) when (keyspace.IsDisposed)
            {
                // 删除或关闭可在管理器快照之后发生；仅忽略已经确认关闭的实例。
            }
            Volatile.Write(ref _expirationMaintenanceStart, (start + index + 1) % opened.Length);
        }
        return removed;
    }

    /// <summary>按每 keyspace 文件预算执行一轮 generation 旧文件回收。</summary>
    public int CleanupPendingOpened(int? maxFilesPerKeyspace = null)
        => CleanupPendingOpenedWithResult(maxFilesPerKeyspace).ProcessedEntries;

    internal KvCleanupRoundResult CleanupPendingOpenedWithResult(int? maxFilesPerKeyspace = null)
    {
        lock (_sync)
        {
            ThrowIfDisposed();
            DiscoverCleanupKeyspacesLocked();

            KvCleanupRoundResult result = KvCleanupRoundResult.Empty;
            foreach (var keyspace in _opened.Values)
            {
                if (!keyspace.IsDisposed
                    && File.Exists(Path.Combine(keyspace.RootDirectory, KvCleanupManifest.FileName)))
                {
                    result += keyspace.CleanupPendingFilesWithResult(maxFilesPerKeyspace);
                }
            }

            if (_measurementVectorReplacements is { IsDisposed: false } internalStore
                && File.Exists(Path.Combine(internalStore.RootDirectory, KvCleanupManifest.FileName)))
                result += internalStore.CleanupPendingFilesWithResult(maxFilesPerKeyspace);

            return result;
        }
    }

    internal KvCleanupRoundResult GetCleanupStatusOpened()
    {
        lock (_sync)
        {
            ThrowIfDisposed();
            DiscoverCleanupKeyspacesLocked();
            KvCleanupRoundResult result = KvCleanupRoundResult.Empty;
            foreach (var keyspace in _opened.Values.ToArray())
            {
                if (keyspace.IsDisposed
                    || !File.Exists(Path.Combine(keyspace.RootDirectory, KvCleanupManifest.FileName)))
                {
                    continue;
                }
                KvCleanupStatus status = keyspace.GetCleanupStatus();
                result += new KvCleanupRoundResult(0, 0, 0, status.PendingFiles, status.PendingBytes);
            }
            if (_measurementVectorReplacements is { IsDisposed: false } internalStore
                && File.Exists(Path.Combine(internalStore.RootDirectory, KvCleanupManifest.FileName)))
            {
                KvCleanupStatus status = internalStore.GetCleanupStatus();
                result += new KvCleanupRoundResult(0, 0, 0, status.PendingFiles, status.PendingBytes);
            }
            return result;
        }
    }

    /// <summary>
    /// 关闭所有已打开的 keyspace。
    /// </summary>
    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
                return;

            _disposed = true;
            try
            {
                foreach (var keyspace in _opened.Values)
                    keyspace.Dispose();
                _measurementVectorReplacements?.Dispose();
            }
            finally
            {
                _opened.Clear();
                // The manager owns the shared permit pool.  Disk states keep
                // their state references until deferred readers/checkpoints finish,
                // so disposal marks the owner released and lets the pool close
                // only after those references and permits drain.
                _diskReadBudget.Dispose();
            }
        }
    }

    private static void ValidateName(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (!IsValidName(name))
            throw new ArgumentException("Keyspace 名称只允许字母、数字、点、下划线和短横线，且不能为 . 或 ..。", nameof(name));
    }

    private static bool IsValidName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || name is "." or ".." || name.Length > 128)
            return false;

        for (int i = 0; i < name.Length; i++)
        {
            char ch = name[i];
            bool valid =
                ch is >= 'a' and <= 'z' ||
                ch is >= 'A' and <= 'Z' ||
                ch is >= '0' and <= '9' ||
                ch is '_' or '-' or '.';
            if (!valid)
                return false;
        }

        return true;
    }

    private void DiscoverCleanupKeyspacesLocked()
    {
        foreach (string directory in Directory.EnumerateDirectories(KeyspacesDirectory))
        {
            string? name = Path.GetFileName(directory);
            if (!IsValidName(name)
                || !File.Exists(Path.Combine(directory, KvCleanupManifest.FileName)))
            {
                continue;
            }

            if (!_opened.TryGetValue(name!, out var existing) || existing.IsDisposed)
                _opened[name!] = KvKeyspace.Open(name!, directory, _options, _diskReadBudget);
        }
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);
}

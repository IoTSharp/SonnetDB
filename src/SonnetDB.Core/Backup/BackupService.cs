using System.Globalization;
using System.IO.Enumeration;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SonnetDB.Catalog;
using SonnetDB.Documents;
using SonnetDB.Engine;
using SonnetDB.Graphs;
using SonnetDB.Kv;
using SonnetDB.Modbus;
using SonnetDB.ObjectStorage;
using SonnetDB.Storage.Format;
using SonnetDB.Tables;

namespace SonnetDB.Backup;

/// <summary>
/// SonnetDB 多模型备份、校验与离线恢复服务。
/// </summary>
public sealed class BackupService
{
    private const int MaximumGraphVerificationErrors = 100;

    private sealed record BackupCheckpointInfo(IReadOnlySet<string> CheckpointedKeyspaces);

    private static readonly string[] _transientSuffixes =
    [
        ".tmp",
        ".temp",
    ];

    /// <summary>仅供并发备份测试在指定文件复制后建立确定性同步点。</summary>
    internal Action<string>? AfterFileCopiedTestHook { get; set; }

    /// <summary>
    /// 创建当前数据库的一致目录备份。
    /// </summary>
    public BackupManifest Create(Tsdb tsdb, BackupCreateOptions options)
    {
        ArgumentNullException.ThrowIfNull(tsdb);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.DestinationDirectory);

        var (captured, copied) = tsdb.CreateConsistentBackup(options, CaptureAfterCheckpoint);
        string destination = Path.GetFullPath(options.DestinationDirectory);
        // 文件已经固定在备份目录，逐文件校验无需继续持有源库写锁。
        var entries = new List<BackupFileEntry>(copied.Count);
        foreach (string relativePath in copied.Order(StringComparer.Ordinal))
        {
            string path = Path.Combine(destination, relativePath);
            entries.Add(new BackupFileEntry(
                NormalizeRelativePath(relativePath),
                new FileInfo(path).Length,
                ComputeSha256(path),
                Classify(relativePath),
                Required: IsRequired(relativePath)));
        }

        var manifest = captured with
        {
            Files = entries.AsReadOnly(),
            Consistency = captured.Consistency with { TotalBytes = entries.Sum(static entry => entry.SizeBytes) },
        };
        WriteManifest(destination, manifest);
        return manifest;
    }

    /// <summary>
    /// 读取备份 manifest。
    /// </summary>
    public BackupManifest ReadManifest(string backupDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(backupDirectory);
        string manifestPath = ManifestPath(backupDirectory);
        if (!File.Exists(manifestPath))
            throw new FileNotFoundException("备份 manifest 不存在。", manifestPath);

        using var stream = new FileStream(manifestPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        return JsonSerializer.Deserialize(stream, BackupJsonContext.Default.BackupManifest)
            ?? throw new InvalidDataException("备份 manifest 内容无效。");
    }

    /// <summary>
    /// 校验备份 manifest 记录的全部文件大小和 SHA-256。
    /// </summary>
    public BackupVerificationResult Verify(string backupDirectory)
    {
        var errors = new List<string>();
        BackupManifest manifest;
        try
        {
            manifest = ReadManifest(backupDirectory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            return new BackupVerificationResult(false, 0, [ex.Message]);
        }

        ValidateManifestContract(manifest, errors);

        int checkedFiles = 0;
        if (manifest.Files is null)
            return new BackupVerificationResult(false, checkedFiles, errors.AsReadOnly());
        foreach (BackupFileEntry entry in manifest.Files)
        {
            if (entry is null || string.IsNullOrWhiteSpace(entry.Path))
                continue;
            string path;
            try
            {
                path = ResolveManifestPath(backupDirectory, entry.Path);
            }
            catch (InvalidDataException ex)
            {
                errors.Add(ex.Message);
                continue;
            }

            if (!File.Exists(path))
            {
                if (entry.Required)
                    errors.Add($"Missing required file: {entry.Path}");
                continue;
            }

            checkedFiles++;
            try
            {
                VerifyFileContent(path, entry, errors);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                errors.Add($"Failed to read backup file '{entry.Path}': {exception.Message}");
            }
        }

        if (errors.Count == 0)
            VerifyGraphState(backupDirectory, manifest, errors, isolateSource: true);

        return new BackupVerificationResult(errors.Count == 0, checkedFiles, errors.AsReadOnly());
    }

    private static void VerifyFileContent(string path, BackupFileEntry entry, List<string> errors)
    {
        var info = new FileInfo(path);
        if (info.Length != entry.SizeBytes)
            errors.Add($"Size mismatch: {entry.Path} expected {entry.SizeBytes}, actual {info.Length}");

        string actualHash = ComputeSha256(path);
        if (!string.Equals(actualHash, entry.Sha256, StringComparison.OrdinalIgnoreCase))
            errors.Add($"SHA-256 mismatch: {entry.Path}");

        // manifest 的 SHA 只能证明复制结果一致，源文件本身可能已损坏或放在错误的分桶。
        if (IsUnderDirectory(entry.Path, MeasurementReceipt.DirectoryName))
        {
            try
            {
                MeasurementReceipt.ValidateBackupFile(path, entry.Path);
            }
            catch (InvalidDataException exception)
            {
                errors.Add($"Invalid measurement receipt '{entry.Path}': {exception.Message}");
            }
        }
    }

    /// <summary>
    /// 校验备份和恢复目标目录策略，但不复制任何文件。
    /// </summary>
    public BackupRestoreDryRunResult RestoreDryRun(BackupRestoreOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.BackupDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.TargetDirectory);

        var errors = new List<string>();
        var verification = options.VerifyBeforeRestore
            ? Verify(options.BackupDirectory)
            : new BackupVerificationResult(true, 0, Array.Empty<string>());
        if (options.VerifyBeforeRestore && !verification.IsValid)
            errors.AddRange(verification.Errors);

        BackupManifest? manifest = null;
        try
        {
            manifest = ReadManifest(options.BackupDirectory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            errors.Add(ex.Message);
        }

        if (manifest is not null && !options.VerifyBeforeRestore)
            ValidateManifestForRestore(manifest, options.BackupDirectory, errors);

        var target = EvaluateTargetDirectory(options.TargetDirectory, options.Overwrite);
        if (!target.IsAllowed)
            errors.Add($"恢复目标目录 '{Path.GetFullPath(options.TargetDirectory)}' 已存在且不允许覆盖。");

        return new BackupRestoreDryRunResult(
            errors.Count == 0,
            verification,
            manifest?.Files?.Count ?? 0,
            SumFileSizes(manifest?.Files),
            manifest?.Indexes?.Count ?? 0,
            target.Exists,
            target.Empty,
            errors.AsReadOnly());
    }

    /// <summary>
    /// 将备份离线恢复到新的数据库目录。
    /// </summary>
    public BackupManifest Restore(BackupRestoreOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.BackupDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.TargetDirectory);

        var dryRun = RestoreDryRun(options);
        if (!dryRun.IsValid)
            throw new InvalidDataException("恢复预检失败：" + string.Join("; ", dryRun.Errors));

        if (options.VerifyBeforeRestore)
        {
            if (!dryRun.Verification.IsValid)
                throw new InvalidDataException("备份校验失败：" + string.Join("; ", dryRun.Verification.Errors));
        }

        var manifest = ReadManifest(options.BackupDirectory);
        var manifestErrors = new List<string>();
        ValidateManifestForRestore(manifest, options.BackupDirectory, manifestErrors);
        if (manifestErrors.Count != 0)
        {
            throw new InvalidDataException(
                "恢复 manifest 合同校验失败：" + string.Join("; ", manifestErrors));
        }
        IReadOnlyList<BackupFileEntry> files = manifest.Files
            ?? throw new InvalidDataException("Backup manifest is missing its file list.");
        string targetDirectory = NormalizeFullDirectoryPath(options.TargetDirectory);
        string stagingDirectory = CreateRestoreStagingDirectory(targetDirectory);
        try
        {
            var receiptErrors = new List<string>();
            foreach (BackupFileEntry entry in files)
            {
                string source = ResolveManifestPath(options.BackupDirectory, entry.Path);
                if (!entry.Required && !File.Exists(source))
                    continue;
                string target = ResolveManifestPath(stagingDirectory, entry.Path);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                CopyFile(source, target);
                // 回执决定原批次能否再次写入。即使跳过源目录预检，也必须核验即将发布的副本。
                if (IsUnderDirectory(entry.Path, MeasurementReceipt.DirectoryName))
                {
                    VerifyFileContent(target, entry, receiptErrors);
                    if (receiptErrors.Count != 0)
                        throw new InvalidDataException("恢复后的批写回执校验失败：" + string.Join("; ", receiptErrors));
                }
            }

            var graphErrors = new List<string>();
            VerifyGraphState(stagingDirectory, manifest, graphErrors, isolateSource: false);
            if (graphErrors.Count != 0)
            {
                throw new InvalidDataException(
                    "恢复后的 Graph reopen/invariant 校验失败：" + string.Join("; ", graphErrors));
            }

            DeleteRestoreLifecycleLocks(stagingDirectory);
            FlushRestoreStagingDirectories(stagingDirectory);
            PublishRestoreDirectory(stagingDirectory, targetDirectory, options.Overwrite);
            return manifest;
        }
        catch (Exception restoreException)
        {
            try
            {
                if (Directory.Exists(stagingDirectory))
                    Directory.Delete(stagingDirectory, recursive: true);
            }
            catch (Exception cleanupException) when (
                cleanupException is IOException or UnauthorizedAccessException)
            {
                throw new IOException(
                    "恢复失败，且 staging 目录清理失败。",
                    new AggregateException(restoreException, cleanupException));
            }
            throw;
        }
    }

    /// <summary>
    /// 从恢复后的主数据同步补建派生索引。
    /// </summary>
    public BackupIndexRebuildResult RebuildIndexes(Tsdb tsdb)
    {
        ArgumentNullException.ThrowIfNull(tsdb);

        var entries = new List<BackupIndexRebuildEntry>();
        foreach (var schema in tsdb.Tables.PersistentCatalog.Snapshot())
        {
            foreach (var index in schema.Indexes)
            {
                try
                {
                    _ = tsdb.Tables.RebuildIndex(schema.Name, index.Name);
                    entries.Add(new BackupIndexRebuildEntry(
                        "table",
                        schema.Name,
                        index.Name,
                        TableIndexKind(index),
                        "rebuilt",
                        "table index rebuilt from rowstore."));
                }
                catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
                {
                    entries.Add(FailedIndex("table", schema.Name, index.Name, TableIndexKind(index), ex.Message));
                }
            }
        }

        foreach (var schema in tsdb.Documents.Catalog.Snapshot())
        {
            foreach (var index in schema.Indexes)
            {
                try
                {
                    _ = tsdb.Documents.RebuildIndex(schema.Name, index.Name);
                    entries.Add(new BackupIndexRebuildEntry(
                        "document",
                        schema.Name,
                        index.Name,
                        DocumentIndexKind(index),
                        "rebuilt",
                        "document index rebuilt from collection data."));
                }
                catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
                {
                    entries.Add(FailedIndex("document", schema.Name, index.Name, DocumentIndexKind(index), ex.Message));
                }
            }

            foreach (var index in schema.FullTextIndexes)
            {
                try
                {
                    int documentCount = tsdb.Documents.RebuildFullTextIndex(schema.Name, index.Name);
                    entries.Add(new BackupIndexRebuildEntry(
                        "document",
                        schema.Name,
                        index.Name,
                        "fulltext",
                        "rebuilt",
                        "document fulltext index rebuilt/touched from collection data.",
                        documentCount));
                }
                catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
                {
                    entries.Add(FailedIndex("document", schema.Name, index.Name, "fulltext", ex.Message));
                }
            }
        }

        foreach (var graph in tsdb.Graphs.Catalog.Snapshot())
        {
            try
            {
                GraphIndexRebuildResult rebuild = tsdb.Graphs.Open(graph.Name).RebuildIndexes();
                entries.Add(new BackupIndexRebuildEntry(
                    "graph",
                    graph.Name,
                    "__derived__",
                    "adjacency/property/unique",
                    "rebuilt",
                    rebuild.UniqueDeclarationsWereSupplied
                        ? "graph derived indexes rebuilt from element records and supplied unique declarations."
                        : "graph derived indexes rebuilt; unique declarations were limited to discoverable existing keys.",
                    rebuild.RepairedEntries));
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidDataException or InvalidOperationException or IOException or UnauthorizedAccessException)
            {
                entries.Add(FailedIndex("graph", graph.Name, "__derived__", "adjacency/property/unique", ex.Message));
            }
        }

        foreach (var schema in tsdb.Measurements.Snapshot())
        {
            foreach (var column in schema.Columns)
            {
                if (column.DataType != FieldType.Vector || column.VectorIndex is null)
                    continue;

                entries.Add(new BackupIndexRebuildEntry(
                    "measurement",
                    schema.Name,
                    column.Name,
                    "vector:" + column.VectorIndex.Kind,
                    "planned",
                    "measurement vector index is maintained by Segment flush / compaction / restore lifecycle."));
            }
        }

        return new BackupIndexRebuildResult(
            entries.Count,
            entries.Count(static entry => string.Equals(entry.Status, "rebuilt", StringComparison.Ordinal)),
            entries.Count(static entry => string.Equals(entry.Status, "planned", StringComparison.Ordinal)),
            entries.Count(static entry => string.Equals(entry.Status, "failed", StringComparison.Ordinal)),
            entries.AsReadOnly());
    }

    /// <summary>在一致性锁内复制源文件并记录同一时点的数据库摘要。</summary>
    private (BackupManifest Manifest, IReadOnlyList<string> Copied) CaptureAfterCheckpoint(
        Tsdb tsdb,
        BackupCreateOptions options,
        IReadOnlyList<string> checkpointedKeyspaces,
        SonnetDB.Kv.Lsm.KvLsmBackupSet lsmBackup)
    {
        string destination = Path.GetFullPath(options.DestinationDirectory);
        EnsureDirectoryIsOutsideSource(tsdb.RootDirectory, destination);
        BackupScopeInfo scope = CreateScope(options);
        PrepareBackupDirectory(destination, options.Overwrite);

        var graphStorageIds = tsdb.Graphs.Catalog.Snapshot()
            .Where(graph => scope.Graphs.Count == 0 || scope.Graphs.Contains(graph.Name, StringComparer.Ordinal))
            .Select(static graph => graph.StorageId)
            .ToHashSet();
        Predicate<string> includeFile = CreateIncludePredicate(scope, graphStorageIds);
        Predicate<string> includeDirectory = path =>
            (scope.Includes(BackupModelScope.ObjectContent) || !IsUnderDirectory(path, "objects"))
            && (!options.ExcludeObjectMetadata || !IsUnderDirectory(path, ObjectMetadataRelativePath))
            && !IsUnderDirectory(path, ResumableMigrationRelativePath);
        var copied = CopyDatabaseFiles(tsdb.RootDirectory, destination, includeFile, includeDirectory, lsmBackup);
        RewriteSelectedCatalogs(destination, scope);
        var manifest = BuildManifest(
            tsdb,
            scope,
            new BackupCheckpointInfo(new HashSet<string>(checkpointedKeyspaces, StringComparer.Ordinal)),
            options.ExcludeObjectMetadata);
        return (manifest, copied);
    }

    private const string ObjectMetadataRelativePath = TsdbPaths.KvDirName + "/keyspaces/" + SndbObjectStore.MetadataKeyspace;
    private const string ResumableMigrationRelativePath = TsdbPaths.TablesDirName + "/rowstore/"
        + TableResumableSchemaMigrationJournal.DirectoryName;

    /// <summary>把按资源名称选择的关系表和文档集合目录清单收窄到恢复可见集合。</summary>
    private static void RewriteSelectedCatalogs(string destination, BackupScopeInfo scope)
    {
        if (scope.Measurements.Count != 0)
        {
            string path = TsdbPaths.MeasurementSchemaPath(destination);
            IReadOnlyList<MeasurementSchema> schemas = MeasurementSchemaCodec.Load(path)
                .Where(schema => scope.Measurements.Contains(schema.Name, StringComparer.Ordinal))
                .ToArray();
            MeasurementSchemaCodec.Save(path, schemas);
        }

        if (scope.Tables.Count != 0)
        {
            string path = Path.Combine(destination, TsdbPaths.TablesDirName, TableSchemaCodec.FileName);
            IReadOnlyList<TableSchema> schemas = TableSchemaCodec.Load(path)
                .Where(schema => scope.Tables.Contains((string)schema.ObjectName, StringComparer.Ordinal)
                    || scope.Tables.Contains(schema.Name, StringComparer.Ordinal))
                .ToArray();
            TableSchemaCodec.Save(path, schemas);
        }

        if (scope.DocumentCollections.Count != 0)
        {
            string path = Path.Combine(destination, TsdbPaths.DocumentsDirName, DocumentCollectionSchemaCodec.FileName);
            IReadOnlyList<DocumentCollectionSchema> schemas = DocumentCollectionSchemaCodec.Load(path)
                .Where(schema => scope.DocumentCollections.Contains(schema.Name, StringComparer.Ordinal))
                .ToArray();
            DocumentCollectionSchemaCodec.Save(path, schemas);
        }

        if (scope.Graphs.Count != 0)
        {
            string graphPath = Path.Combine(destination, TsdbPaths.GraphsDirName, TsdbPaths.GraphCatalogFileName);
            GraphCatalogState graphState = GraphCatalogCodec.Load(graphPath);
            GraphCatalogCodec.Save(
                graphPath,
                new GraphCatalogState(
                    graphState.Revision,
                    graphState.Definitions
                        .Where(graph => scope.Graphs.Contains(graph.Name, StringComparer.Ordinal))
                        .ToArray()));

            string propertyPath = Path.Combine(destination, TsdbPaths.GraphsDirName, TsdbPaths.PropertyGraphCatalogFileName);
            PropertyGraphCatalogState propertyState = PropertyGraphCatalogCodec.Load(propertyPath);
            PropertyGraphCatalogCodec.Save(
                propertyPath,
                new PropertyGraphCatalogState(
                    propertyState.Revision,
                    propertyState.Definitions
                        .Where(graph => scope.Graphs.Contains(graph.Name, StringComparer.Ordinal))
                        .ToArray()));
        }
    }

    private static BackupManifest BuildManifest(
        Tsdb tsdb,
        BackupScopeInfo scope,
        BackupCheckpointInfo checkpointInfo,
        bool excludeObjectMetadata)
    {
        return new BackupManifest(
            BackupManifest.CurrentFormatVersion,
            BackupManifest.CurrentDatabaseFormat,
            DateTimeOffset.UtcNow,
            Path.GetFullPath(tsdb.RootDirectory),
            new BackupConsistency(
                tsdb.CheckpointLsn,
                tsdb.NextSegmentId,
                tsdb.ListSegments().Count,
                0),
            BuildModelSummary(tsdb, scope, checkpointInfo, excludeObjectMetadata),
            [],
            BuildIndexEntries(tsdb, scope))
        {
            Scope = scope,
        };
    }

    /// <summary>把创建选项归一化为 manifest 中的有效范围。</summary>
    /// <param name="options">备份创建选项。</param>
    /// <returns>移除显式排除类别后的规范范围。</returns>
    private static BackupScopeInfo CreateScope(BackupCreateOptions options)
    {
        BackupModelScope models = options.ModelScope;
        if (!options.IncludeKeyValue)
            models &= ~BackupModelScope.KeyValue;
        if (!options.IncludeObjectContent)
            models &= ~BackupModelScope.ObjectContent;

        const BackupModelScope supported = BackupModelScope.All;
        if ((models & ~supported) != 0)
            throw new ArgumentOutOfRangeException(nameof(options), "备份模型范围包含未知类别。");

        return new BackupScopeInfo(models, options.IncludeFullTextIndexes)
        {
            Tables = NormalizeNames(options.Tables),
            DocumentCollections = NormalizeNames(options.DocumentCollections),
            Keyspaces = NormalizeNames(options.Keyspaces),
            Buckets = NormalizeNames(options.Buckets),
            Graphs = NormalizeNames(options.Graphs),
            Measurements = NormalizeNames(options.Measurements),
        };
    }

    /// <summary>规范化名称选择集合并保持稳定顺序。</summary>
    private static IReadOnlyList<string> NormalizeNames(IReadOnlyList<string> names)
        => names.Count == 0
            ? []
            : names.Where(static name => !string.IsNullOrWhiteSpace(name))
                .Select(static name => name.Trim())
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)
                .ToArray();

    private static Predicate<string> CreateIncludePredicate(
        BackupScopeInfo scope,
        IReadOnlySet<Guid> graphStorageIds)
    {
        ArgumentNullException.ThrowIfNull(graphStorageIds);
        return relativePath =>
        {
            string normalized = NormalizeRelativePath(relativePath);
            if (normalized == BackupManifest.FileName || IsUnderDirectory(normalized, ResumableMigrationRelativePath))
                return false;

            if (!scope.Includes(BackupModelScope.KeyValue)
                && IsUnderDirectory(normalized, TsdbPaths.KvDirName))
                return false;

            if (!scope.Includes(BackupModelScope.ObjectContent)
                && IsUnderDirectory(normalized, "objects"))
                return false;

            if (!IncludesModelPath(normalized, scope.Models))
                return false;

            if (!MatchesSelectedResource(normalized, scope))
                return false;

            string fileName = Path.GetFileName(normalized);
            // 生命周期锁只描述正在运行的实例，不能进入可恢复的数据清单。
            if (IsLifecycleLockFileName(fileName))
                return false;

            for (int i = 0; i < _transientSuffixes.Length; i++)
            {
                if (fileName.EndsWith(_transientSuffixes[i], StringComparison.OrdinalIgnoreCase))
                    return false;
            }

            if (GetGraphFileKind(normalized) == BackupFileKind.GraphData
                && (!TryGetGraphStorageId(normalized, out Guid storageId)
                    || !graphStorageIds.Contains(storageId)))
            {
                return false;
            }

            if (scope.IncludeFullTextIndexes)
                return true;

            return !normalized.StartsWith(
                TsdbPaths.DocumentsDirName + "/fulltext/",
                StringComparison.OrdinalIgnoreCase);
        };
    }

    /// <summary>判断相对路径是否位于指定目录下。</summary>
    /// <param name="relativePath">数据库根目录下的相对路径。</param>
    /// <param name="directoryName">目录名。</param>
    /// <returns>路径位于目录本身或其子目录时返回 true。</returns>
    private static bool IsUnderDirectory(string relativePath, string directoryName)
        => relativePath.Equals(directoryName, StringComparison.OrdinalIgnoreCase)
            || relativePath.StartsWith(directoryName + "/", StringComparison.OrdinalIgnoreCase);

    /// <summary>按文件路径判断模型类别范围。</summary>
    /// <param name="relativePath">数据库根目录下的相对路径。</param>
    /// <param name="models">有效模型范围。</param>
    /// <returns>共享元数据或选中模型文件返回 true。</returns>
    private static bool IncludesModelPath(string relativePath, BackupModelScope models)
    {
        BackupModelScope? category = relativePath switch
        {
            _ when IsUnderDirectory(relativePath, TsdbPaths.SegmentsDirName)
                || IsUnderDirectory(relativePath, MeasurementReceipt.DirectoryName)
                || IsUnderDirectory(relativePath, TsdbPaths.WalDirName)
                || IsUnderDirectory(relativePath, TsdbPaths.GenerationsDirName)
                || Path.GetFileName(relativePath).Equals(TsdbPaths.MeasurementSchemaFileName, StringComparison.OrdinalIgnoreCase)
                || Path.GetFileName(relativePath).Equals(TsdbPaths.TombstoneManifestFileName, StringComparison.OrdinalIgnoreCase)
                || Path.GetFileName(relativePath).Equals(TsdbPaths.SegmentReplacementManifestFileName, StringComparison.OrdinalIgnoreCase)
                => BackupModelScope.Measurements,
            _ when IsUnderDirectory(relativePath, TsdbPaths.TablesDirName) => BackupModelScope.Tables,
            _ when IsUnderDirectory(relativePath, TsdbPaths.DocumentsDirName) => BackupModelScope.Documents,
            _ when IsUnderDirectory(relativePath, TsdbPaths.GraphsDirName) => BackupModelScope.Graphs,
            _ when IsUnderDirectory(relativePath, TsdbPaths.KvDirName) => BackupModelScope.KeyValue,
            _ when IsUnderDirectory(relativePath, "objects") => BackupModelScope.ObjectContent,
            _ => null,
        };

        return category is null || (models & category.Value) != 0;
    }

    /// <summary>按可识别的磁盘目录筛选关系表、文档、KV 和对象资源。</summary>
    private static bool MatchesSelectedResource(string relativePath, BackupScopeInfo scope)
    {
        // 回执按库绑定，限定 measurement 的备份不能带出未选择目标的批次身份。
        if (scope.Measurements.Count != 0 && IsUnderDirectory(relativePath, MeasurementReceipt.DirectoryName))
            return false;

        if (scope.Tables.Count != 0 && IsUnderDirectory(relativePath, TsdbPaths.TablesDirName + "/rowstore"))
        {
            string[] segments = relativePath[(TsdbPaths.TablesDirName.Length + "/rowstore/".Length)..]
                .Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length == 0)
                return false;
            try
            {
                string table = TableObjectNameCodec.DecodeStoragePath(segments).ToString();
                if (!scope.Tables.Contains(table, StringComparer.Ordinal)
                    && !scope.Tables.Contains(TableObjectNameCodec.DecodeStoragePath(segments).Name, StringComparer.Ordinal))
                    return false;
            }
            catch (InvalidDataException)
            {
                return false;
            }
        }

        if (scope.DocumentCollections.Count != 0
            && IsUnderDirectory(relativePath, TsdbPaths.DocumentsDirName + "/collections"))
        {
            string[] segments = relativePath[(TsdbPaths.DocumentsDirName.Length + "/collections/".Length)..]
                .Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length == 0)
                return false;
            string collection = DecodeHexName(segments[0]);
            if (!scope.DocumentCollections.Contains(collection, StringComparer.Ordinal))
                return false;
        }

        if (scope.Keyspaces.Count != 0 && IsUnderDirectory(relativePath, TsdbPaths.KvDirName + "/keyspaces"))
        {
            string[] segments = relativePath[(TsdbPaths.KvDirName.Length + "/keyspaces/".Length)..]
                .Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length == 0 || !scope.Keyspaces.Contains(segments[0], StringComparer.Ordinal))
                return false;
        }

        if (scope.Buckets.Count != 0 && IsUnderDirectory(relativePath, "objects"))
        {
            string[] segments = relativePath["objects/".Length..]
                .Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length == 0)
                return false;
            var hashes = scope.Buckets
                .Select(static bucket => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(bucket)))[..16].ToLowerInvariant())
                .ToHashSet(StringComparer.Ordinal);
            if (!hashes.Contains(segments[0]))
                return false;
        }

        return true;
    }

    /// <summary>解码文档集合目录中的 UTF-8 十六进制名称。</summary>
    private static string DecodeHexName(string value)
    {
        try
        {
            return Encoding.UTF8.GetString(Convert.FromHexString(value));
        }
        catch (FormatException)
        {
            return string.Empty;
        }
    }

    /// <summary>快照源文件清单并按稳定顺序复制，避免枚举期间新文件混入本次备份。</summary>
    private IReadOnlyList<string> CopyDatabaseFiles(
        string sourceRoot,
        string destinationRoot,
        Predicate<string> includeFile,
        Predicate<string> includeDirectory,
        SonnetDB.Kv.Lsm.KvLsmBackupSet lsmBackup)
    {
        var copied = new List<string>();
        var files = new FileSystemEnumerable<string>(sourceRoot, static (ref FileSystemEntry entry) => entry.ToFullPath(),
            new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0, IgnoreInaccessible = false })
        {
            ShouldIncludePredicate = static (ref FileSystemEntry entry) => !entry.IsDirectory,
            ShouldRecursePredicate = (ref FileSystemEntry entry) =>
                includeDirectory(NormalizeRelativePath(Path.GetRelativePath(sourceRoot, entry.ToFullPath()))),
        };
        string[] sourceFiles = files.Order(StringComparer.Ordinal).ToArray();
        foreach (string source in sourceFiles)
        {
            string relative = Path.GetRelativePath(sourceRoot, source);
            if (!includeFile(relative) || lsmBackup.ContainsManagedFile(source))
                continue;

            string target = Path.Combine(destinationRoot, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            CopyFile(source, target);
            copied.Add(relative);
            AfterFileCopiedTestHook?.Invoke(NormalizeRelativePath(relative));
        }

        copied.AddRange(lsmBackup.CopyTo(sourceRoot, destinationRoot, AfterFileCopiedTestHook,
            path => includeFile(path) && includeDirectory(NormalizeRelativePath(path))));

        return copied.AsReadOnly();
    }

    private static BackupModelSummary BuildModelSummary(
        Tsdb tsdb,
        BackupScopeInfo scope,
        BackupCheckpointInfo checkpointInfo,
        bool excludeObjectMetadata)
    {
        var measurements = scope.Includes(BackupModelScope.Measurements)
            ? tsdb.Measurements.Snapshot()
                .Where(schema => scope.Measurements.Count == 0 || scope.Measurements.Contains(schema.Name, StringComparer.Ordinal))
            .Select(static schema =>
            {
                var vectorIndexes = schema.Columns
                    .Where(static column => column.DataType == FieldType.Vector && column.VectorIndex is not null)
                    .Select(column => new BackupVectorIndexEntry(
                        schema.Name,
                        column.Name,
                        column.VectorIndex!.Kind.ToString(),
                        Rebuildable: true))
                    .ToArray();

                return new BackupMeasurementEntry(
                    schema.Name,
                    schema.Columns.Count(static c => c.Role == MeasurementColumnRole.Tag),
                    schema.Columns.Count(static c => c.Role == MeasurementColumnRole.Field),
                    vectorIndexes);
            })
            .ToArray()
            : [];

        var tables = scope.Includes(BackupModelScope.Tables)
            ? tsdb.Tables.PersistentCatalog.Snapshot()
                .Where(schema => scope.Tables.Count == 0
                    || scope.Tables.Contains((string)schema.ObjectName, StringComparer.Ordinal)
                    || scope.Tables.Contains(schema.Name, StringComparer.Ordinal))
            .Select(static schema => new BackupTableEntry(
                schema.Name,
                schema.PrimaryKey.ToArray(),
                schema.Columns.Count,
                schema.Indexes.Select(static index => new BackupSecondaryIndexEntry(
                    index.Name,
                    index.Columns.ToArray(),
                    index.IsUnique,
                    Rebuildable: true,
                    JsonPath: index.JsonPath)).ToArray()))
            .ToArray()
            : [];

        var openedKeyspaces = scope.Includes(BackupModelScope.KeyValue)
            ? tsdb.Keyspaces.List()
                .Where(name => !excludeObjectMetadata || !name.Equals(SndbObjectStore.MetadataKeyspace, StringComparison.Ordinal))
                .Where(name => scope.Keyspaces.Count == 0 || scope.Keyspaces.Contains(name, StringComparer.Ordinal))
            .Select(name => new BackupKeyspaceEntry(name, checkpointInfo.CheckpointedKeyspaces.Contains(name)))
            .ToArray()
            : [];

        var documents = scope.Includes(BackupModelScope.Documents)
            ? tsdb.Documents.Catalog.Snapshot()
                .Where(schema => scope.DocumentCollections.Count == 0 || scope.DocumentCollections.Contains(schema.Name, StringComparer.Ordinal))
            .Select(schema => new BackupDocumentCollectionEntry(
                schema.Name,
                schema.Indexes.Count,
                schema.FullTextIndexes.Select(index => new BackupFullTextIndexEntry(
                    index.Name,
                    index.Fields.ToArray(),
                    index.Tokenizer,
                    Included: scope.IncludeFullTextIndexes,
                    Rebuildable: true)).ToArray()))
            .ToArray()
            : [];

        GraphCatalogState graphCatalogState = scope.Includes(BackupModelScope.Graphs)
            ? tsdb.Graphs.Catalog.CaptureState()
            : new GraphCatalogState(0, []);
        var graphs = graphCatalogState.Definitions
            .Where(graph => scope.Graphs.Count == 0 || scope.Graphs.Contains(graph.Name, StringComparer.Ordinal))
            .OrderBy(static graph => graph.Name, StringComparer.Ordinal)
            .Select(static graph => new BackupGraphEntry(
                graph.Name,
                graph.StorageId,
                graph.RecordFormatVersion,
                CheckpointedDuringBackup: true,
                GraphIndexes()))
            .ToArray();
        PropertyGraphCatalogState propertyGraphCatalogState = scope.Includes(BackupModelScope.Graphs)
            ? tsdb.Graphs.PropertyGraphs.CaptureState()
            : new PropertyGraphCatalogState(0, []);

        return new BackupModelSummary(measurements, tables, openedKeyspaces, documents)
        {
            GraphCatalog = new BackupGraphCatalogEntry(graphCatalogState.Revision, graphs),
            PropertyGraphCatalog = BuildPropertyGraphCatalogEntry(propertyGraphCatalogState, scope.Graphs),
        };
    }

    private static BackupPropertyGraphCatalogEntry BuildPropertyGraphCatalogEntry(
        PropertyGraphCatalogState state,
        IReadOnlyList<string> selectedGraphs)
        => new(
            state.Revision,
            state.Definitions
                .Where(graph => selectedGraphs.Count == 0 || selectedGraphs.Contains(graph.Name, StringComparer.Ordinal))
                .OrderBy(static graph => graph.Name, StringComparer.Ordinal)
                .Select(static graph => new BackupPropertyGraphEntry(
                    graph.Name,
                    graph.CreatedAtUtcTicks,
                    graph.VertexTables.Select(static vertex => new BackupPropertyGraphVertexTableEntry(
                        vertex.TableName,
                        vertex.KeyColumns.ToArray(),
                        vertex.Label,
                        vertex.PropertyColumns.ToArray())).ToArray(),
                    graph.EdgeTables.Select(static edge => new BackupPropertyGraphEdgeTableEntry(
                        edge.TableName,
                        edge.KeyColumns.ToArray(),
                        edge.SourceTable,
                        edge.SourceColumns.ToArray(),
                        edge.SourceReferenceColumns.ToArray(),
                        edge.DestinationTable,
                        edge.DestinationColumns.ToArray(),
                        edge.DestinationReferenceColumns.ToArray(),
                        edge.Label,
                        edge.PropertyColumns.ToArray())).ToArray()))
                .ToArray());

    private static IReadOnlyList<BackupIndexEntry> BuildIndexEntries(Tsdb tsdb, BackupScopeInfo scope)
    {
        var indexes = new List<BackupIndexEntry>();

        if (scope.Includes(BackupModelScope.Tables))
        {
            foreach (var schema in tsdb.Tables.PersistentCatalog.Snapshot()
                .Where(schema => scope.Tables.Count == 0
                    || scope.Tables.Contains((string)schema.ObjectName, StringComparer.Ordinal)
                    || scope.Tables.Contains(schema.Name, StringComparer.Ordinal)))
            {
                foreach (var index in schema.Indexes)
                {
                    indexes.Add(new BackupIndexEntry(
                        "table",
                        schema.Name,
                        index.Name,
                        TableIndexKind(index),
                        Included: true,
                        Rebuildable: true,
                        RelativePath: null));
                }
            }
        }

        if (scope.Includes(BackupModelScope.Documents))
        {
            foreach (var schema in tsdb.Documents.Catalog.Snapshot()
                .Where(schema => scope.DocumentCollections.Count == 0 || scope.DocumentCollections.Contains(schema.Name, StringComparer.Ordinal)))
            {
                foreach (var index in schema.Indexes)
                {
                    indexes.Add(new BackupIndexEntry(
                        "document",
                        schema.Name,
                        index.Name,
                        DocumentIndexKind(index),
                        Included: true,
                        Rebuildable: true,
                        RelativePath: null));
                }

                foreach (var index in schema.FullTextIndexes)
                {
                    indexes.Add(new BackupIndexEntry(
                        "document",
                        schema.Name,
                        index.Name,
                        "fulltext",
                        Included: scope.IncludeFullTextIndexes,
                        Rebuildable: true,
                        RelativePath: "documents/fulltext/" + EncodeName(schema.Name) + "/" + EncodeName(index.Name)));
                }
            }
        }

        if (scope.Includes(BackupModelScope.Measurements))
        {
            foreach (var schema in tsdb.Measurements.Snapshot()
                .Where(schema => scope.Measurements.Count == 0 || scope.Measurements.Contains(schema.Name, StringComparer.Ordinal)))
            {
                foreach (var column in schema.Columns)
                {
                    if (column.DataType != FieldType.Vector || column.VectorIndex is null)
                        continue;

                    indexes.Add(new BackupIndexEntry(
                        "measurement",
                        schema.Name,
                        column.Name,
                        "vector:" + column.VectorIndex.Kind.ToString(),
                        Included: true,
                        Rebuildable: true,
                        RelativePath: null));
                }
            }
        }

        if (scope.Includes(BackupModelScope.Graphs))
        {
            foreach (GraphDefinition graph in tsdb.Graphs.Catalog.Snapshot()
                .Where(graph => scope.Graphs.Count == 0 || scope.Graphs.Contains(graph.Name, StringComparer.Ordinal)))
            {
                string relativePath = TsdbPaths.GraphsDirName
                    + "/" + TsdbPaths.GraphStoresDirName
                    + "/" + graph.StorageId.ToString("N");
                foreach (BackupGraphIndexEntry index in GraphIndexes())
                {
                    indexes.Add(new BackupIndexEntry(
                        "graph",
                        graph.Name,
                        index.Kind,
                        index.Kind,
                        index.Included,
                        index.Rebuildable,
                        relativePath));
                }
            }
        }

        return indexes.AsReadOnly();
    }

    private static IReadOnlyList<BackupGraphIndexEntry> GraphIndexes()
        =>
        [
            new("outgoing-adjacency", Included: true, Rebuildable: false),
            new("incoming-adjacency", Included: true, Rebuildable: false),
            new("vertex-label", Included: true, Rebuildable: false),
            new("edge-label", Included: true, Rebuildable: false),
            new("vertex-property", Included: true, Rebuildable: false),
            new("edge-property", Included: true, Rebuildable: false),
            new("unique-property", Included: true, Rebuildable: false),
        ];

    private static BackupFileKind Classify(string relativePath)
    {
        string normalized = NormalizeRelativePath(relativePath);
        string fileName = Path.GetFileName(normalized);

        if (string.Equals(
                normalized,
                TsdbPaths.GraphsDirName + "/" + TsdbPaths.GraphCatalogFileName,
                StringComparison.OrdinalIgnoreCase))
        {
            return BackupFileKind.GraphCatalog;
        }
        if (string.Equals(
                normalized,
                TsdbPaths.GraphsDirName + "/" + TsdbPaths.PropertyGraphCatalogFileName,
                StringComparison.OrdinalIgnoreCase))
        {
            return BackupFileKind.PropertyGraphCatalog;
        }
        if (normalized.StartsWith(
                TsdbPaths.GraphsDirName + "/" + TsdbPaths.GraphStoresDirName + "/",
                StringComparison.OrdinalIgnoreCase))
        {
            return BackupFileKind.GraphData;
        }

        if (string.Equals(fileName, TsdbPaths.CatalogFileName, StringComparison.OrdinalIgnoreCase))
            return BackupFileKind.Catalog;
        if (string.Equals(fileName, TsdbPaths.MeasurementSchemaFileName, StringComparison.OrdinalIgnoreCase)
            || string.Equals(fileName, TableSchemaCodec.FileName, StringComparison.OrdinalIgnoreCase)
            || string.Equals(fileName, DocumentCollectionSchemaCodec.FileName, StringComparison.OrdinalIgnoreCase)
            || string.Equals(fileName, ModbusCatalogCodec.FileName, StringComparison.OrdinalIgnoreCase))
            return BackupFileKind.Schema;
        if (string.Equals(fileName, TsdbPaths.TombstoneManifestFileName, StringComparison.OrdinalIgnoreCase))
            return BackupFileKind.Tombstone;
        if (normalized.StartsWith(TsdbPaths.WalDirName + "/", StringComparison.OrdinalIgnoreCase))
            return BackupFileKind.Wal;
        if (normalized.StartsWith(TsdbPaths.SegmentsDirName + "/", StringComparison.OrdinalIgnoreCase))
        {
            if (fileName.EndsWith(TsdbPaths.VectorIndexFileExtension, StringComparison.OrdinalIgnoreCase))
                return BackupFileKind.VectorIndex;
            if (fileName.EndsWith(TsdbPaths.AggregateIndexFileExtension, StringComparison.OrdinalIgnoreCase))
                return BackupFileKind.AggregateIndex;
            return BackupFileKind.Segment;
        }
        if (normalized.StartsWith(TsdbPaths.KvDirName + "/", StringComparison.OrdinalIgnoreCase))
            return BackupFileKind.Kv;
        if (normalized.StartsWith(TsdbPaths.TablesDirName + "/", StringComparison.OrdinalIgnoreCase))
            return BackupFileKind.Table;
        if (normalized.StartsWith(TsdbPaths.DocumentsDirName + "/fulltext/", StringComparison.OrdinalIgnoreCase))
            return BackupFileKind.FullTextIndex;
        if (normalized.StartsWith(TsdbPaths.DocumentsDirName + "/", StringComparison.OrdinalIgnoreCase))
            return BackupFileKind.Document;

        return BackupFileKind.Other;
    }

    private static bool IsRequired(string relativePath)
    {
        var kind = Classify(relativePath);
        return kind is not BackupFileKind.FullTextIndex
            and not BackupFileKind.VectorIndex
            and not BackupFileKind.AggregateIndex;
    }

    private static void PrepareBackupDirectory(string destination, bool overwrite)
    {
        if (Directory.Exists(destination))
        {
            bool empty = !Directory.EnumerateFileSystemEntries(destination).Any();
            if (!overwrite || !empty)
                throw new IOException($"备份目录 '{destination}' 已存在且不允许覆盖。");
            return;
        }

        Directory.CreateDirectory(destination);
    }

    private static void EnsureDirectoryIsOutsideSource(string sourceRoot, string destination)
    {
        string source = NormalizeFullDirectoryPath(sourceRoot);
        string target = NormalizeFullDirectoryPath(destination);
        if (string.Equals(source, target, StringComparison.OrdinalIgnoreCase)
            || target.StartsWith(source + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            throw new IOException("备份目标目录不能位于数据库目录内部。");
        }
    }

    private static string NormalizeFullDirectoryPath(string path)
        => Path.GetFullPath(path)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    private static void CopyFile(string source, string target)
    {
        using var input = new FileStream(
            source,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        using var output = new FileStream(
            target,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None);
        input.CopyTo(output);
        output.Flush(flushToDisk: true);
    }

    private static string CreateRestoreStagingDirectory(string target)
    {
        string? parent = Path.GetDirectoryName(target);
        string name = Path.GetFileName(target);
        if (string.IsNullOrEmpty(parent) || string.IsNullOrEmpty(name))
            throw new IOException($"恢复目标目录 '{target}' 无法创建同卷 staging 目录。");

        Directory.CreateDirectory(parent);
        string staging = Path.Combine(parent, name + ".restore-" + Guid.NewGuid().ToString("N") + ".tmp");
        Directory.CreateDirectory(staging);
        return staging;
    }

    private static void PublishRestoreDirectory(string staging, string target, bool overwrite)
    {
        if (Directory.Exists(target))
        {
            bool empty = !Directory.EnumerateFileSystemEntries(target).Any();
            if (!overwrite || !empty)
                throw new IOException($"恢复目标目录 '{target}' 已存在且不允许覆盖。");
            Directory.Delete(target, recursive: false);
        }

        Directory.Move(staging, target);
        SonnetDB.Wal.DirectoryFsync.FlushRequired(Path.GetDirectoryName(target)!);
    }

    private static void FlushRestoreStagingDirectories(string staging)
    {
        foreach (string directory in Directory
                     .EnumerateDirectories(staging, "*", SearchOption.AllDirectories)
                     .OrderByDescending(static path => path.Length))
        {
            SonnetDB.Wal.DirectoryFsync.FlushRequired(directory);
        }
        SonnetDB.Wal.DirectoryFsync.FlushRequired(staging);
    }

    private static void DeleteRestoreLifecycleLocks(string staging)
    {
        foreach (string lifecycleLockFileName in new[]
                 {
                     TsdbPaths.LifecycleLockFileName,
                     KvKeyspace.LifecycleLockFileName,
                 })
        {
            foreach (string path in Directory.EnumerateFiles(
                         staging,
                         lifecycleLockFileName,
                         SearchOption.AllDirectories))
            {
                File.Delete(path);
            }
        }
    }

    private static RestoreTargetEvaluation EvaluateTargetDirectory(string target, bool overwrite)
    {
        bool exists = Directory.Exists(target);
        bool empty = !exists || !Directory.EnumerateFileSystemEntries(target).Any();
        bool allowed = !exists || (overwrite && empty);
        return new RestoreTargetEvaluation(exists, empty, allowed);
    }

    private static void WriteManifest(string destination, BackupManifest manifest)
    {
        string path = ManifestPath(destination);
        string tmpPath = path + ".tmp";
        using (var stream = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, manifest, BackupJsonContext.Default.BackupManifest);
            stream.Flush(flushToDisk: true);
        }

        File.Move(tmpPath, path, overwrite: true);
    }

    private static string ManifestPath(string backupDirectory)
        => Path.Combine(backupDirectory, BackupManifest.FileName);

    private static bool IsLifecycleLockFileName(string fileName)
        => string.Equals(
                fileName,
                TsdbPaths.LifecycleLockFileName,
                StringComparison.OrdinalIgnoreCase)
            || string.Equals(
                fileName,
                KvKeyspace.LifecycleLockFileName,
                StringComparison.OrdinalIgnoreCase);

    private static string ComputeSha256(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        byte[] hash = SHA256.HashData(stream);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static void ValidateManifestForRestore(
        BackupManifest manifest,
        string backupDirectory,
        List<string> errors)
    {
        ValidateManifestContract(manifest, errors);

        if (manifest.Files is null)
            return;
        foreach (BackupFileEntry entry in manifest.Files)
        {
            if (entry is null || string.IsNullOrWhiteSpace(entry.Path))
                continue;
            try
            {
                _ = ResolveManifestPath(backupDirectory, entry.Path);
            }
            catch (InvalidDataException ex)
            {
                errors.Add(ex.Message);
            }
        }
    }

    private static void ValidateManifestContract(BackupManifest manifest, List<string> errors)
    {
        if (!IsSupportedFormatVersion(manifest.FormatVersion))
            errors.Add($"Unsupported manifest format version {manifest.FormatVersion}.");

        if (manifest.Models is null)
        {
            errors.Add("Backup manifest is missing models.");
            return;
        }
        if (manifest.Consistency is null)
            errors.Add("Backup manifest is missing consistency metadata.");
        else if (manifest.Consistency.CheckpointLsn < 0
            || manifest.Consistency.NextSegmentId < 0
            || manifest.Consistency.SegmentCount < 0
            || manifest.Consistency.TotalBytes < 0)
        {
            errors.Add("Backup manifest consistency metadata contains a negative counter.");
        }
        if (!string.Equals(
                manifest.DatabaseFormat,
                BackupManifest.CurrentDatabaseFormat,
                StringComparison.Ordinal))
        {
            errors.Add($"Unsupported database format '{manifest.DatabaseFormat}'.");
        }
        if (manifest.Scope is null)
        {
            errors.Add("Backup manifest is missing its scope.");
        }
        else if ((manifest.Scope.Models & ~BackupModelScope.All) != 0)
        {
            errors.Add("Backup manifest scope contains unknown model categories.");
        }
        if (manifest.Models.Measurements is null
            || manifest.Models.Tables is null
            || manifest.Models.Keyspaces is null
            || manifest.Models.DocumentCollections is null)
        {
            errors.Add("Backup manifest models contains a null model collection.");
        }
        if (manifest.Files is null)
            errors.Add("Backup manifest is missing its file list.");
        else
        {
            var filePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (BackupFileEntry entry in manifest.Files)
            {
                if (entry is null)
                    errors.Add("Backup manifest file list contains a null entry.");
                else
                {
                    if (string.IsNullOrWhiteSpace(entry.Path))
                        errors.Add("Backup manifest file entry has an empty path.");
                    else
                    {
                        try
                        {
                            string normalizedPath = ValidateManifestRelativePath(entry.Path);
                            if (!filePaths.Add(normalizedPath))
                                errors.Add($"Backup manifest contains duplicate file path '{entry.Path}'.");
                            if (IsLifecycleLockFileName(Path.GetFileName(normalizedPath)))
                            {
                                errors.Add(
                                    $"Backup manifest cannot contain lifecycle lock file '{entry.Path}'.");
                            }
                            if (IsUnderDirectory(normalizedPath, MeasurementReceipt.DirectoryName))
                            {
                                if (!entry.Required)
                                    errors.Add($"Backup manifest must mark measurement receipt '{entry.Path}' as required.");
                                if (manifest.Scope is null || !manifest.Scope.Includes(BackupModelScope.Measurements)
                                    || manifest.Scope.Measurements is not { Count: 0 })
                                {
                                    errors.Add($"Backup manifest scope excludes database-wide measurement receipt '{entry.Path}'.");
                                }
                            }
                            if (manifest.Scope is not null
                                && !manifest.Scope.Includes(BackupModelScope.KeyValue)
                                && IsUnderDirectory(normalizedPath, TsdbPaths.KvDirName))
                            {
                                errors.Add($"Backup manifest scope excludes KV but contains '{entry.Path}'.");
                            }
                            if (manifest.Scope is not null
                                && !manifest.Scope.Includes(BackupModelScope.ObjectContent)
                                && IsUnderDirectory(normalizedPath, "objects"))
                            {
                                errors.Add($"Backup manifest scope excludes object content but contains '{entry.Path}'.");
                            }
                        }
                        catch (InvalidDataException exception)
                        {
                            errors.Add(exception.Message);
                        }
                    }
                    if (entry.SizeBytes < 0)
                        errors.Add($"Backup manifest file '{entry.Path}' has a negative size.");
                    if (!IsSha256(entry.Sha256))
                        errors.Add($"Backup manifest file '{entry.Path}' has an invalid SHA-256 digest.");
                    if (!Enum.IsDefined(entry.Kind))
                        errors.Add($"Backup manifest file '{entry.Path}' has an unknown file kind.");
                }
            }
            if (FileSizesOverflow(manifest.Files))
                errors.Add("Backup manifest file sizes exceed the supported Int64 total.");
        }
        if (manifest.Indexes is null)
            errors.Add("Backup manifest is missing its index list.");
        else
        {
            foreach (BackupIndexEntry index in manifest.Indexes)
            {
                if (index is null)
                {
                    errors.Add("Backup manifest index list contains a null entry.");
                    continue;
                }
                if (string.IsNullOrWhiteSpace(index.Model)
                    || string.IsNullOrWhiteSpace(index.Owner)
                    || string.IsNullOrWhiteSpace(index.Name)
                    || string.IsNullOrWhiteSpace(index.Kind))
                {
                    errors.Add("Backup manifest index entry contains an empty model, owner, name, or kind.");
                }
            }
        }

        BackupGraphCatalogEntry? graphCatalog = manifest.Models.GraphCatalog;
        BackupPropertyGraphCatalogEntry? propertyGraphCatalog = manifest.Models.PropertyGraphCatalog;
        if (manifest.FormatVersion >= 2 && graphCatalog is null)
            errors.Add("Backup manifest v2 is missing models.graphCatalog.");
        if (graphCatalog is not null)
        {
            if (graphCatalog.Graphs is null)
                errors.Add("Backup manifest Graph catalog is missing its graph list.");
            if (graphCatalog.Revision < 0)
                errors.Add("Backup manifest Graph catalog revision cannot be negative.");
        }
        if (propertyGraphCatalog is not null)
        {
            if (propertyGraphCatalog.Graphs is null)
                errors.Add("Backup manifest Property Graph catalog is missing its graph list.");
            if (propertyGraphCatalog.Revision < 0)
                errors.Add("Backup manifest Property Graph catalog revision cannot be negative.");
        }

        if (manifest.FormatVersion < 2)
        {
            bool containsGraphContent = graphCatalog is not null
                || propertyGraphCatalog is not null
                || manifest.Files?.Any(static entry => entry is not null
                    && !string.IsNullOrWhiteSpace(entry.Path)
                    && (entry.Kind is BackupFileKind.GraphCatalog
                        or BackupFileKind.GraphData
                        or BackupFileKind.PropertyGraphCatalog
                        || NormalizeRelativePath(entry.Path).StartsWith(
                            TsdbPaths.GraphsDirName + "/",
                            StringComparison.OrdinalIgnoreCase))) == true
                || manifest.Indexes?.Any(static index => index is not null
                    && string.Equals(index.Model, "graph", StringComparison.Ordinal)) == true;
            if (containsGraphContent)
                errors.Add("Graph backups require manifest format version 2 or later.");
            return;
        }

        if (graphCatalog?.Graphs is not null && manifest.Indexes is not null)
            ValidateGraphCatalogContract(graphCatalog, manifest.Indexes, errors);
        if (propertyGraphCatalog?.Graphs is not null)
            ValidatePropertyGraphCatalogContract(propertyGraphCatalog, errors);

        if (manifest.Files is null)
            return;
        foreach (BackupFileEntry entry in manifest.Files)
        {
            if (entry is null || string.IsNullOrWhiteSpace(entry.Path))
                continue;
            string normalized = NormalizeRelativePath(entry.Path);
            BackupFileKind? expectedKind = GetGraphFileKind(normalized);
            bool declaredGraph = entry.Kind is BackupFileKind.GraphCatalog
                or BackupFileKind.GraphData
                or BackupFileKind.PropertyGraphCatalog;
            if (expectedKind is null && !declaredGraph)
                continue;
            if (expectedKind != entry.Kind)
            {
                errors.Add(
                    $"Graph backup file classification does not match its path: '{entry.Path}' "
                    + $"(declared {entry.Kind}, expected {expectedKind?.ToString() ?? "non-Graph"}).");
            }
        }

        if (graphCatalog?.Graphs is not null)
            ValidateGraphFileOwnership(graphCatalog, propertyGraphCatalog, manifest.Files, errors);
    }

    private static void ValidateGraphFileOwnership(
        BackupGraphCatalogEntry graphCatalog,
        BackupPropertyGraphCatalogEntry? propertyGraphCatalog,
        IReadOnlyList<BackupFileEntry> files,
        List<string> errors)
    {
        var storageIds = graphCatalog.Graphs
            .Where(static graph => graph is not null && graph.StorageId != Guid.Empty)
            .Select(static graph => graph.StorageId)
            .ToHashSet();
        var markerStorageIds = new HashSet<Guid>();
        int graphCatalogFiles = 0;
        int propertyGraphCatalogFiles = 0;
        foreach (BackupFileEntry entry in files)
        {
            if (entry is null || string.IsNullOrWhiteSpace(entry.Path))
                continue;
            string normalized = NormalizeRelativePath(entry.Path);
            BackupFileKind? kind = GetGraphFileKind(normalized);
            if (kind == BackupFileKind.GraphCatalog)
            {
                graphCatalogFiles++;
                if (!entry.Required)
                    AddGraphVerificationError(errors, "The Graph catalog backup file must be required.");
                continue;
            }
            if (kind == BackupFileKind.PropertyGraphCatalog)
            {
                propertyGraphCatalogFiles++;
                if (!entry.Required)
                    AddGraphVerificationError(errors, "The Property Graph catalog backup file must be required.");
                continue;
            }
            if (kind != BackupFileKind.GraphData)
                continue;

            if (!TryGetGraphStorageId(normalized, out Guid storageId))
            {
                AddGraphVerificationError(
                    errors,
                    $"Graph data path does not contain a valid storage ID: '{entry.Path}'.");
                continue;
            }
            if (!storageIds.Contains(storageId))
            {
                AddGraphVerificationError(
                    errors,
                    $"Graph data path '{entry.Path}' is not owned by a graph in models.graphCatalog.");
            }
            if (!entry.Required)
            {
                AddGraphVerificationError(
                    errors,
                    $"Graph data backup file '{entry.Path}' must be required.");
            }

            string markerPath = TsdbPaths.GraphsDirName
                + "/" + TsdbPaths.GraphStoresDirName
                + "/" + storageId.ToString("N")
                + "/" + GraphStore.MarkerFileName;
            if (string.Equals(normalized, markerPath, StringComparison.OrdinalIgnoreCase))
                markerStorageIds.Add(storageId);
        }

        if (graphCatalogFiles > 1)
            AddGraphVerificationError(errors, "Backup manifest contains duplicate Graph catalog files.");
        if ((graphCatalog.Revision > 0 || storageIds.Count > 0) && graphCatalogFiles != 1)
            AddGraphVerificationError(errors, "Backup manifest is missing its required Graph catalog file.");
        if (propertyGraphCatalogFiles > 1)
            AddGraphVerificationError(errors, "Backup manifest contains duplicate Property Graph catalog files.");
        if (propertyGraphCatalog is null && propertyGraphCatalogFiles != 0)
            AddGraphVerificationError(errors, "Backup manifest contains a Property Graph catalog file without models.propertyGraphCatalog.");
        if (propertyGraphCatalog is { } propertyCatalog
            && (propertyCatalog.Revision > 0 || propertyCatalog.Graphs.Count > 0)
            && propertyGraphCatalogFiles != 1)
        {
            AddGraphVerificationError(errors, "Backup manifest is missing its required Property Graph catalog file.");
        }
        foreach (Guid storageId in storageIds)
        {
            if (!markerStorageIds.Contains(storageId))
            {
                AddGraphVerificationError(
                    errors,
                    $"Backup manifest is missing Graph store marker for storage ID '{storageId:N}'.");
            }
        }
    }

    private static bool TryGetGraphStorageId(string normalizedPath, out Guid storageId)
    {
        string prefix = TsdbPaths.GraphsDirName + "/" + TsdbPaths.GraphStoresDirName + "/";
        ReadOnlySpan<char> remainder = normalizedPath.AsSpan(prefix.Length);
        int separator = remainder.IndexOf('/');
        ReadOnlySpan<char> storageSegment = separator < 0 ? remainder : remainder[..separator];
        return Guid.TryParseExact(storageSegment, "N", out storageId);
    }

    private static bool IsSha256(string? value)
    {
        if (value is not { Length: 64 })
            return false;
        try
        {
            return Convert.FromHexString(value).Length == 32;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static long SumFileSizes(IReadOnlyList<BackupFileEntry>? files)
    {
        if (files is null)
            return 0;

        long total = 0;
        foreach (BackupFileEntry entry in files)
        {
            if (entry is null || entry.SizeBytes <= 0)
                continue;
            if (entry.SizeBytes > long.MaxValue - total)
                return long.MaxValue;
            total += entry.SizeBytes;
        }
        return total;
    }

    private static bool FileSizesOverflow(IReadOnlyList<BackupFileEntry> files)
    {
        long total = 0;
        foreach (BackupFileEntry entry in files)
        {
            if (entry is null || entry.SizeBytes <= 0)
                continue;
            if (entry.SizeBytes > long.MaxValue - total)
                return true;
            total += entry.SizeBytes;
        }
        return false;
    }

    private static void ValidateGraphCatalogContract(
        BackupGraphCatalogEntry graphCatalog,
        IReadOnlyList<BackupIndexEntry> topLevelIndexes,
        List<string> errors)
    {
        IReadOnlyList<BackupGraphIndexEntry> requiredIndexes = GraphIndexes();
        var requiredKinds = requiredIndexes
            .Select(static index => index.Kind)
            .ToHashSet(StringComparer.Ordinal);
        var graphNames = new HashSet<string>(StringComparer.Ordinal);
        var storageIds = new HashSet<Guid>();
        var validGraphs = new List<BackupGraphEntry>(graphCatalog.Graphs.Count);
        foreach (BackupGraphEntry graph in graphCatalog.Graphs)
        {
            if (graph is null)
            {
                AddGraphVerificationError(errors, "Backup manifest Graph catalog contains a null graph entry.");
                continue;
            }

            bool validIdentity = true;
            if (string.IsNullOrWhiteSpace(graph.Name))
            {
                AddGraphVerificationError(errors, "Backup manifest Graph name cannot be null or whitespace.");
                validIdentity = false;
            }
            else
            {
                try
                {
                    GraphDefinition.ValidateName(graph.Name);
                }
                catch (ArgumentException exception)
                {
                    AddGraphVerificationError(errors, "Backup manifest Graph name is invalid: " + exception.Message);
                    validIdentity = false;
                }
            }
            if (graph.StorageId == Guid.Empty)
            {
                AddGraphVerificationError(errors, $"Backup manifest Graph '{graph.Name}' has an empty storage ID.");
                validIdentity = false;
            }
            if (graph.RecordFormatVersion != GraphDefinition.CurrentRecordFormatVersion)
            {
                AddGraphVerificationError(
                    errors,
                    $"Backup manifest Graph '{graph.Name}' has unsupported record format version {graph.RecordFormatVersion}.");
                validIdentity = false;
            }
            if (!graph.CheckpointedDuringBackup)
            {
                AddGraphVerificationError(
                    errors,
                    $"Backup manifest Graph '{graph.Name}' was not checkpointed during backup.");
            }
            if (graph.Name is not null && !graphNames.Add(graph.Name))
            {
                AddGraphVerificationError(errors, $"Backup manifest contains duplicate Graph name '{graph.Name}'.");
                validIdentity = false;
            }
            if (graph.StorageId != Guid.Empty && !storageIds.Add(graph.StorageId))
            {
                AddGraphVerificationError(
                    errors,
                    $"Backup manifest contains duplicate Graph storage ID '{graph.StorageId:N}'.");
                validIdentity = false;
            }

            ValidatePerGraphIndexes(graph, requiredKinds, errors);
            if (validIdentity)
                validGraphs.Add(graph);
        }

        ValidateTopLevelGraphIndexes(validGraphs, requiredKinds, topLevelIndexes, errors);
    }

    private static void ValidatePropertyGraphCatalogContract(
        BackupPropertyGraphCatalogEntry catalog,
        List<string> errors)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (BackupPropertyGraphEntry graph in catalog.Graphs)
        {
            if (graph is null)
            {
                AddGraphVerificationError(errors, "Backup manifest Property Graph catalog contains a null graph entry.");
                continue;
            }
            if (!names.Add(graph.Name))
            {
                AddGraphVerificationError(
                    errors,
                    $"Backup manifest Property Graph catalog contains duplicate graph '{graph.Name}'.");
                continue;
            }
            try
            {
                if (graph.VertexTables is null || graph.EdgeTables is null)
                    throw new InvalidDataException("vertexTables or edgeTables is missing.");
                PropertyGraphVertexTable[] vertices = graph.VertexTables
                    .Select(static vertex => vertex is null
                        ? throw new InvalidDataException("vertexTables contains a null entry.")
                        : new PropertyGraphVertexTable(
                            vertex.TableName,
                            vertex.KeyColumns,
                            vertex.Label,
                            vertex.PropertyColumns))
                    .ToArray();
                PropertyGraphEdgeTable[] edges = graph.EdgeTables
                    .Select(static edge => edge is null
                        ? throw new InvalidDataException("edgeTables contains a null entry.")
                        : new PropertyGraphEdgeTable(
                            edge.TableName,
                            edge.KeyColumns,
                            edge.SourceTable,
                            edge.SourceColumns,
                            edge.SourceReferenceColumns,
                            edge.DestinationTable,
                            edge.DestinationColumns,
                            edge.DestinationReferenceColumns,
                            edge.Label,
                            edge.PropertyColumns))
                    .ToArray();
                PropertyGraphDefinition definition = PropertyGraphDefinition.Restore(
                    graph.Name,
                    vertices,
                    edges,
                    graph.CreatedAtUtcTicks);
                var vertexNames = definition.VertexTables
                    .Select(static vertex => vertex.TableName)
                    .ToHashSet(StringComparer.Ordinal);
                foreach (PropertyGraphEdgeTable edge in definition.EdgeTables)
                {
                    if (!vertexNames.Contains(edge.SourceTable)
                        || !vertexNames.Contains(edge.DestinationTable))
                    {
                        throw new InvalidDataException(
                            $"edge table '{edge.TableName}' references an unmapped vertex table.");
                    }
                }
            }
            catch (Exception exception) when (exception is ArgumentException or InvalidDataException)
            {
                AddGraphVerificationError(
                    errors,
                    $"Backup manifest Property Graph '{graph.Name}' is invalid: {exception.Message}");
            }
        }
    }

    private static void ValidatePerGraphIndexes(
        BackupGraphEntry graph,
        IReadOnlySet<string> requiredKinds,
        List<string> errors)
    {
        if (graph.Indexes is null)
        {
            AddGraphVerificationError(errors, $"Backup manifest Graph '{graph.Name}' is missing its index summary.");
            return;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (BackupGraphIndexEntry index in graph.Indexes)
        {
            if (index is null)
            {
                AddGraphVerificationError(
                    errors,
                    $"Backup manifest Graph '{graph.Name}' contains a null index entry.");
                continue;
            }
            if (!requiredKinds.Contains(index.Kind))
            {
                AddGraphVerificationError(
                    errors,
                    $"Backup manifest Graph '{graph.Name}' contains unknown index kind '{index.Kind}'.");
                continue;
            }
            if (!seen.Add(index.Kind))
            {
                AddGraphVerificationError(
                    errors,
                    $"Backup manifest Graph '{graph.Name}' contains duplicate index kind '{index.Kind}'.");
            }
            if (!index.Included || index.Rebuildable)
            {
                AddGraphVerificationError(
                    errors,
                    $"Backup manifest Graph '{graph.Name}' index '{index.Kind}' must be included and non-rebuildable.");
            }
        }

        foreach (string requiredKind in requiredKinds)
        {
            if (!seen.Contains(requiredKind))
            {
                AddGraphVerificationError(
                    errors,
                    $"Backup manifest Graph '{graph.Name}' is missing index kind '{requiredKind}'.");
            }
        }
    }

    private static void ValidateTopLevelGraphIndexes(
        IReadOnlyList<BackupGraphEntry> graphs,
        IReadOnlySet<string> requiredKinds,
        IReadOnlyList<BackupIndexEntry> indexes,
        List<string> errors)
    {
        var graphsByName = graphs.ToDictionary(static graph => graph.Name, StringComparer.Ordinal);
        var seen = new HashSet<(string Owner, string Kind)>();
        foreach (BackupIndexEntry index in indexes)
        {
            if (index is null)
            {
                AddGraphVerificationError(errors, "Backup manifest contains a null top-level index entry.");
                continue;
            }
            if (!string.Equals(index.Model, "graph", StringComparison.Ordinal))
                continue;
            if (string.IsNullOrWhiteSpace(index.Owner)
                || string.IsNullOrWhiteSpace(index.Name)
                || string.IsNullOrWhiteSpace(index.Kind))
            {
                AddGraphVerificationError(errors, "Backup manifest contains a malformed top-level Graph index entry.");
                continue;
            }
            if (!graphsByName.TryGetValue(index.Owner, out BackupGraphEntry? graph)
                || !requiredKinds.Contains(index.Kind)
                || !string.Equals(index.Name, index.Kind, StringComparison.Ordinal))
            {
                AddGraphVerificationError(
                    errors,
                    $"Backup manifest contains an unexpected top-level Graph index '{index.Owner}/{index.Name}'.");
                continue;
            }

            if (!seen.Add((index.Owner, index.Kind)))
            {
                AddGraphVerificationError(
                    errors,
                    $"Backup manifest contains duplicate top-level Graph index '{index.Owner}/{index.Kind}'.");
            }
            string expectedPath = TsdbPaths.GraphsDirName
                + "/" + TsdbPaths.GraphStoresDirName
                + "/" + graph.StorageId.ToString("N");
            if (!index.Included
                || index.Rebuildable
                || !string.Equals(
                    NormalizeRelativePath(index.RelativePath ?? string.Empty),
                    expectedPath,
                    StringComparison.OrdinalIgnoreCase))
            {
                AddGraphVerificationError(
                    errors,
                    $"Backup manifest top-level Graph index '{index.Owner}/{index.Kind}' has an invalid lifecycle or path.");
            }
        }

        foreach (BackupGraphEntry graph in graphs)
        {
            foreach (string kind in requiredKinds)
            {
                if (!seen.Contains((graph.Name, kind)))
                {
                    AddGraphVerificationError(
                        errors,
                        $"Backup manifest is missing top-level Graph index '{graph.Name}/{kind}'.");
                }
            }
        }
    }

    private static string ResolveManifestPath(string rootDirectory, string relativePath)
    {
        try
        {
            string normalized = ValidateManifestRelativePath(relativePath);

            string root = NormalizeFullDirectoryPath(rootDirectory);
            string path = Path.GetFullPath(Path.Combine(root, normalized));
            if (!path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(path, root, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"备份 manifest 路径越界：{relativePath}");
            }

            return path;
        }
        catch (Exception exception) when (
            exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new InvalidDataException("备份 manifest 包含无效路径。", exception);
        }
    }

    private static string ValidateManifestRelativePath(string relativePath)
    {
        string normalized = NormalizeRelativePath(relativePath);
        string[] segments = normalized.Split('/');
        if (Path.IsPathRooted(normalized)
            || segments.Any(static part => part == ".."))
        {
            throw new InvalidDataException($"备份 manifest 包含不安全路径：{relativePath}");
        }
        if (!string.Equals(relativePath, normalized, StringComparison.Ordinal)
            || segments.Any(static part => part.Length == 0
                || part == "."
                || part.EndsWith('.')
                || part.EndsWith(' ')))
        {
            throw new InvalidDataException($"备份 manifest 包含非规范路径：{relativePath}");
        }
        return normalized;
    }

    private static bool IsSupportedFormatVersion(int formatVersion)
        => formatVersion >= BackupManifest.MinimumSupportedFormatVersion
            && formatVersion <= BackupManifest.CurrentFormatVersion;

    private static void VerifyGraphState(
        string databaseRoot,
        BackupManifest manifest,
        List<string> errors,
        bool isolateSource)
    {
        BackupGraphCatalogEntry? expectedCatalog = manifest.Models.GraphCatalog;
        BackupPropertyGraphCatalogEntry? expectedPropertyCatalog = manifest.Models.PropertyGraphCatalog;
        if (expectedCatalog is null)
        {
            if (manifest.FormatVersion >= 2)
                AddGraphVerificationError(errors, "Backup manifest v2 is missing models.graphCatalog.");
            return;
        }
        if (expectedCatalog.Graphs is null)
        {
            AddGraphVerificationError(errors, "Backup manifest Graph catalog is missing its graph list.");
            return;
        }
        if (expectedCatalog.Revision < 0)
        {
            AddGraphVerificationError(errors, "Backup manifest Graph catalog revision cannot be negative.");
            return;
        }
        if (expectedPropertyCatalog is { Graphs: null })
        {
            AddGraphVerificationError(errors, "Backup manifest Property Graph catalog is missing its graph list.");
            return;
        }

        string graphRoot = TsdbPaths.GraphsDir(databaseRoot);
        bool nativeCatalogEmpty = expectedCatalog.Revision == 0
            && expectedCatalog.Graphs.Count == 0
            && !File.Exists(TsdbPaths.GraphCatalogPath(databaseRoot));
        bool propertyCatalogEmpty = expectedPropertyCatalog is null
            || (expectedPropertyCatalog.Revision == 0
                && expectedPropertyCatalog.Graphs.Count == 0
                && !File.Exists(TsdbPaths.PropertyGraphCatalogPath(databaseRoot)));
        if (nativeCatalogEmpty && propertyCatalogEmpty)
        {
            return;
        }

        string? temporaryGraphRoot = null;
        try
        {
            if (isolateSource)
            {
                temporaryGraphRoot = Path.Combine(
                    Path.GetTempPath(),
                    "sonnetdb-graph-backup-verify-" + Guid.NewGuid().ToString("N"));
                CopyGraphFiles(databaseRoot, temporaryGraphRoot, manifest);
                graphRoot = temporaryGraphRoot;
            }

            using var manager = new GraphManager(graphRoot, KvOptions.Default);
            GraphCatalogState actualCatalog = manager.Catalog.CaptureState();
            if (actualCatalog.Revision != expectedCatalog.Revision)
            {
                AddGraphVerificationError(
                    errors,
                    $"Graph catalog revision mismatch: expected {expectedCatalog.Revision}, actual {actualCatalog.Revision}.");
            }

            var expectedByName = expectedCatalog.Graphs.ToDictionary(
                static graph => graph.Name,
                StringComparer.Ordinal);
            var actualByName = actualCatalog.Definitions.ToDictionary(
                static graph => graph.Name,
                StringComparer.Ordinal);
            foreach (BackupGraphEntry expected in expectedCatalog.Graphs)
            {
                if (!expected.CheckpointedDuringBackup)
                {
                    AddGraphVerificationError(
                        errors,
                        $"Graph '{expected.Name}' was not checkpointed during backup.");
                }
                if (!actualByName.TryGetValue(expected.Name, out GraphDefinition? actual))
                {
                    AddGraphVerificationError(errors, $"Graph '{expected.Name}' is missing from restored catalog.");
                    continue;
                }
                if (actual.StorageId != expected.StorageId
                    || actual.RecordFormatVersion != expected.RecordFormatVersion)
                {
                    AddGraphVerificationError(
                        errors,
                        $"Graph '{expected.Name}' catalog identity or record version does not match the manifest.");
                    continue;
                }

                GraphStore store = manager.Open(expected.Name);
                GraphInvariantReport report = GraphInvariantChecker.Check(store);
                if (report.IsValid)
                    continue;

                AddGraphVerificationError(
                    errors,
                    $"Graph '{expected.Name}' invariant check failed: complete={report.IsComplete}, issues={report.TotalIssueCount}.");
                foreach (GraphInvariantIssue issue in report.Issues)
                {
                    AddGraphVerificationError(
                        errors,
                        $"Graph '{expected.Name}' {issue.Kind}: {issue.Message}");
                }
            }

            foreach (GraphDefinition actual in actualCatalog.Definitions)
            {
                if (!expectedByName.ContainsKey(actual.Name))
                {
                    AddGraphVerificationError(
                        errors,
                        $"Graph '{actual.Name}' exists in the restored catalog but not in the manifest summary.");
                }
            }

            if (expectedPropertyCatalog is not null)
                VerifyPropertyGraphCatalog(manager.PropertyGraphs, expectedPropertyCatalog, errors);
        }
        catch (Exception exception) when (
            exception is IOException
                or UnauthorizedAccessException
                or InvalidDataException
                or InvalidOperationException
                or ArgumentException)
        {
            AddGraphVerificationError(errors, "Graph reopen failed: " + exception.Message);
        }
        finally
        {
            if (temporaryGraphRoot is not null)
                DeleteVerificationDirectory(temporaryGraphRoot, errors);
        }
    }

    private static void VerifyPropertyGraphCatalog(
        PropertyGraphCatalog actualCatalog,
        BackupPropertyGraphCatalogEntry expectedCatalog,
        List<string> errors)
    {
        PropertyGraphCatalogState actualState = actualCatalog.CaptureState();
        if (actualState.Revision != expectedCatalog.Revision)
        {
            AddGraphVerificationError(
                errors,
                $"Property Graph catalog revision mismatch: expected {expectedCatalog.Revision}, actual {actualState.Revision}.");
        }

        var expectedByName = expectedCatalog.Graphs.ToDictionary(
            static graph => graph.Name,
            StringComparer.Ordinal);
        var actualByName = actualState.Definitions.ToDictionary(
            static graph => graph.Name,
            StringComparer.Ordinal);
        foreach (BackupPropertyGraphEntry expected in expectedCatalog.Graphs)
        {
            if (!actualByName.TryGetValue(expected.Name, out PropertyGraphDefinition? actual))
            {
                AddGraphVerificationError(
                    errors,
                    $"Property Graph '{expected.Name}' is missing from restored catalog.");
                continue;
            }
            if (!PropertyGraphDefinitionMatches(expected, actual))
            {
                AddGraphVerificationError(
                    errors,
                    $"Property Graph '{expected.Name}' restored mapping does not match the manifest summary.");
            }
        }
        foreach (PropertyGraphDefinition actual in actualState.Definitions)
        {
            if (!expectedByName.ContainsKey(actual.Name))
            {
                AddGraphVerificationError(
                    errors,
                    $"Property Graph '{actual.Name}' exists in the restored catalog but not in the manifest summary.");
            }
        }
    }

    private static bool PropertyGraphDefinitionMatches(
        BackupPropertyGraphEntry expected,
        PropertyGraphDefinition actual)
    {
        if (!string.Equals(expected.Name, actual.Name, StringComparison.Ordinal)
            || expected.CreatedAtUtcTicks != actual.CreatedAtUtcTicks
            || expected.VertexTables.Count != actual.VertexTables.Count
            || expected.EdgeTables.Count != actual.EdgeTables.Count)
        {
            return false;
        }
        for (int i = 0; i < expected.VertexTables.Count; i++)
        {
            BackupPropertyGraphVertexTableEntry left = expected.VertexTables[i];
            PropertyGraphVertexTable right = actual.VertexTables[i];
            if (!string.Equals(left.TableName, right.TableName, StringComparison.Ordinal)
                || !string.Equals(left.Label, right.Label, StringComparison.Ordinal)
                || !left.KeyColumns.SequenceEqual(right.KeyColumns, StringComparer.Ordinal)
                || !left.PropertyColumns.SequenceEqual(right.PropertyColumns, StringComparer.Ordinal))
            {
                return false;
            }
        }
        for (int i = 0; i < expected.EdgeTables.Count; i++)
        {
            BackupPropertyGraphEdgeTableEntry left = expected.EdgeTables[i];
            PropertyGraphEdgeTable right = actual.EdgeTables[i];
            if (!string.Equals(left.TableName, right.TableName, StringComparison.Ordinal)
                || !string.Equals(left.SourceTable, right.SourceTable, StringComparison.Ordinal)
                || !string.Equals(left.DestinationTable, right.DestinationTable, StringComparison.Ordinal)
                || !string.Equals(left.Label, right.Label, StringComparison.Ordinal)
                || !left.KeyColumns.SequenceEqual(right.KeyColumns, StringComparer.Ordinal)
                || !left.SourceColumns.SequenceEqual(right.SourceColumns, StringComparer.Ordinal)
                || !left.SourceReferenceColumns.SequenceEqual(right.SourceReferenceColumns, StringComparer.Ordinal)
                || !left.DestinationColumns.SequenceEqual(right.DestinationColumns, StringComparer.Ordinal)
                || !left.DestinationReferenceColumns.SequenceEqual(right.DestinationReferenceColumns, StringComparer.Ordinal)
                || !left.PropertyColumns.SequenceEqual(right.PropertyColumns, StringComparer.Ordinal))
            {
                return false;
            }
        }
        return true;
    }

    private static void AddGraphVerificationError(List<string> errors, string error)
    {
        if (errors.Count < MaximumGraphVerificationErrors)
            errors.Add(error);
    }

    private static void CopyGraphFiles(
        string databaseRoot,
        string destinationGraphRoot,
        BackupManifest manifest)
    {
        Directory.CreateDirectory(destinationGraphRoot);
        string graphPrefix = TsdbPaths.GraphsDirName + "/";
        foreach (BackupFileEntry entry in manifest.Files)
        {
            string normalized = NormalizeRelativePath(entry.Path);
            BackupFileKind? expectedKind = GetGraphFileKind(normalized);
            bool declaredGraph = entry.Kind is BackupFileKind.GraphCatalog
                or BackupFileKind.GraphData
                or BackupFileKind.PropertyGraphCatalog;
            if (expectedKind is null && !declaredGraph)
                continue;
            if (expectedKind != entry.Kind)
            {
                throw new InvalidDataException(
                    $"Graph backup file classification does not match its path: '{entry.Path}'.");
            }

            string sourcePath = ResolveManifestPath(databaseRoot, entry.Path);
            string relativeGraphPath = normalized[graphPrefix.Length..];
            string destinationPath = Path.Combine(destinationGraphRoot, relativeGraphPath);
            Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
            File.Copy(sourcePath, destinationPath, overwrite: false);
        }
    }

    private static BackupFileKind? GetGraphFileKind(string normalizedPath)
    {
        if (string.Equals(
                normalizedPath,
                TsdbPaths.GraphsDirName + "/" + TsdbPaths.GraphCatalogFileName,
                StringComparison.OrdinalIgnoreCase))
        {
            return BackupFileKind.GraphCatalog;
        }
        if (string.Equals(
                normalizedPath,
                TsdbPaths.GraphsDirName + "/" + TsdbPaths.PropertyGraphCatalogFileName,
                StringComparison.OrdinalIgnoreCase))
        {
            return BackupFileKind.PropertyGraphCatalog;
        }
        if (normalizedPath.StartsWith(
                TsdbPaths.GraphsDirName + "/" + TsdbPaths.GraphStoresDirName + "/",
                StringComparison.OrdinalIgnoreCase))
        {
            return BackupFileKind.GraphData;
        }
        return null;
    }

    private static void DeleteVerificationDirectory(string directory, List<string> errors)
    {
        try
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            AddGraphVerificationError(
                errors,
                $"Temporary Graph verification directory cleanup failed: {exception.Message}");
        }
    }

    private static string TableIndexKind(SonnetDB.Tables.TableIndex index)
        => string.IsNullOrWhiteSpace(index.JsonPath)
            ? index.IsUnique ? "unique_secondary" : "secondary"
            : "json_path";

    private static string DocumentIndexKind(DocumentPathIndex index)
    {
        if (index.IsTtl)
            return "ttl";
        if (index.IsUnique)
            return "unique_document";
        if (index.PartialFilter is not null)
            return "partial_document";
        if (index.IsSparse)
            return "sparse_document";
        return index.Paths.Count > 1 ? "compound_document" : "document";
    }

    private static BackupIndexRebuildEntry FailedIndex(string model, string owner, string name, string kind, string message)
        => new(model, owner, name, kind, "failed", message);

    private static string NormalizeRelativePath(string path)
        => path.Replace(Path.DirectorySeparatorChar, '/').Replace(Path.AltDirectorySeparatorChar, '/');

    private static string EncodeName(string name)
        => Convert.ToHexString(System.Text.Encoding.UTF8.GetBytes(name)).ToLowerInvariant();

    private readonly record struct RestoreTargetEvaluation(bool Exists, bool Empty, bool IsAllowed);
}

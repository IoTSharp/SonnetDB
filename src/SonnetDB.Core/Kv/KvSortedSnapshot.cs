using SonnetDB.Kv.Lsm;
using SonnetDB.Wal;

namespace SonnetDB.Kv;

/// <summary>Builds a standalone keyspace from unique records in unsigned byte order.</summary>
public static class KvSortedSnapshot
{
    private const long SstBytes = 64L * 1024 * 1024;
    private const int MaxFiles = 4096;

    /// <summary>Creates a new named keyspace and returns the exact number of imported records.</summary>
    /// <remarks>
    /// The source is consumed once. A staging directory on the same filesystem is published
    /// only after its SSTs, manifest and marker have been persisted. Existing keyspaces are
    /// never replaced. The caller must exclusively own the destination name while it builds.
    /// </remarks>
    public static long Create(string keyspacesDirectory, string name, IEnumerable<KvEntry> source,
        long expectedRows, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(keyspacesDirectory);
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(expectedRows);
        if (name is "." or ".." || name.Any(static ch => !char.IsAsciiLetterOrDigit(ch) && ch is not ('.' or '_' or '-')))
            throw new ArgumentException("Invalid keyspace name.", nameof(name));

        string directory = Path.GetFullPath(keyspacesDirectory);
        Directory.CreateDirectory(directory);
        string destination = Path.Combine(directory, name);
        if (Directory.Exists(destination) || File.Exists(destination))
            throw new IOException("The destination keyspace already exists.");

        string stage = Path.Combine(directory, "~sorted-" + Guid.NewGuid().ToString("N"));
        try
        {
            long rows = Build(stage, source, expectedRows, cancellationToken);
            KvLsmLayoutMarkerFile.Write(stage, new KvLsmLayoutMarker(KvLsmLayoutKind.Standalone, 0));
            DirectoryFsync.FlushRequired(stage);
            cancellationToken.ThrowIfCancellationRequested();
            Directory.Move(stage, destination);
            DirectoryFsync.FlushRequired(directory);
            return rows;
        }
        finally
        {
            if (Directory.Exists(stage))
                Directory.Delete(stage, recursive: true);
        }
    }

    private static long Build(string stage, IEnumerable<KvEntry> source, long expectedRows, CancellationToken token)
    {
        using KvVersionSet versions = KvVersionSet.Create(stage);
        const long sequence = 1;
        var edit = new KvVersionEdit { LastSequence = sequence };
        KvSstWriter? writer = null;
        long fileNumber = 0;
        byte[]? previous = null;
        long rows = 0;
        try
        {
            foreach (KvEntry row in source)
            {
                token.ThrowIfCancellationRequested();
                if (++rows > expectedRows || row.Key.IsEmpty || row.Key.Length > KvOptions.Default.MaxKeyBytes
                    || row.Value.Length > KvOptions.Default.MaxValueBytes)
                    throw new InvalidDataException("Record count or key/value bytes exceed the import budget.");
                if (previous is not null && KvInternalKey.UserKey(previous).SequenceCompareTo(row.Key.Span) >= 0)
                    throw new InvalidDataException("Snapshot contains unsorted or duplicate keys.");
                if (writer is null)
                {
                    if (edit.AddedFiles.Count >= MaxFiles)
                        throw new InvalidDataException("Snapshot exceeds the SST file budget.");
                    fileNumber = versions.NewFileNumber();
                    writer = new KvSstWriter(KvLsmPaths.SstPath(stage, fileNumber));
                }
                byte[] internalKey = KvInternalKey.Encode(row.Key.Span, sequence, KvEntryKind.Put);
                writer.Add(internalKey, row.Value.Span, row.ExpiresAtUtc?.UtcTicks ?? 0);
                // The encoded key outlives the caller's current enumerator buffer.
                previous = internalKey;
                if (writer.EstimatedFileSize >= SstBytes) FinishFile();
            }
            if (rows != expectedRows)
                throw new InvalidDataException("Snapshot row count differs from the expected count.");
            FinishFile();
            token.ThrowIfCancellationRequested();
            versions.LogAndApply(edit);
            return rows;
        }
        finally
        {
            writer?.Dispose();
        }

        void FinishFile()
        {
            if (writer is null) return;
            KvSstProperties properties = writer.Finish();
            writer.Dispose();
            writer = null;
            string path = KvLsmPaths.SstPath(stage, fileNumber);
            edit.AddedFiles.Add(KvLsmFileMetadata.FromProperties(fileNumber, KvVersion.LevelCount - 1,
                new FileInfo(path).Length, properties));
        }
    }
}

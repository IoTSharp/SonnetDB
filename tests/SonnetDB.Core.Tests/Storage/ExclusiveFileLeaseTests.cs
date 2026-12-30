using SonnetDB.Storage;
using Xunit;

namespace SonnetDB.Core.Tests.Storage;

public sealed class ExclusiveFileLeaseTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("sonnetdb-file-lease-");

    [Fact]
    public void OpenOrCreate_RejectsSecondLeaseUntilFirstIsDisposed()
    {
        string path = Path.Combine(_root.FullName, "lifecycle.lock");

        using (ExclusiveFileLease.OpenOrCreate(path))
        {
            Assert.Throws<IOException>(() => ExclusiveFileLease.OpenOrCreate(path));
        }

        using var reopened = ExclusiveFileLease.OpenOrCreate(path);
    }

    public void Dispose()
    {
        if (_root.Parent?.FullName == Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()))
            && _root.Name.StartsWith("sonnetdb-file-lease-", StringComparison.Ordinal))
            _root.Delete(recursive: true);
    }
}

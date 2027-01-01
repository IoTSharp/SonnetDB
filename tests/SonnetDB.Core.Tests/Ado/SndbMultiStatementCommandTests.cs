using System.Data;
using SonnetDB.Data;
using Xunit;

namespace SonnetDB.Core.Tests.Ado;

/// <summary>GH-Issue #496 的嵌入式 ADO.NET 多语句 CommandText 合同回归。</summary>
public sealed class SndbMultiStatementCommandTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "sndb-multi-command-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void ExecuteNonQuery_MixedDdlAndDml_ExecutesInOrder()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE items (id INT, value STRING, PRIMARY KEY(id)); "
            + "INSERT INTO items (id, value) VALUES (1, 'first'); "
            + "INSERT INTO items (id, value) VALUES (2, 'second')";

        Assert.Equal(1, command.ExecuteNonQuery());
        command.CommandText = "SELECT count(*) FROM items";
        Assert.Equal(2L, command.ExecuteScalar());
    }

    [Fact]
    public void ExecuteReader_MixedDmlAndSelect_ExposesEachResultInOrder()
    {
        using var connection = Open();
        Execute(connection, "CREATE TABLE items (id INT, value STRING, PRIMARY KEY(id))");
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO items (id, value) VALUES (1, 'first'); "
            + "SELECT id, value FROM items ORDER BY id";

        using var reader = command.ExecuteReader();
        Assert.Equal(0, reader.FieldCount);
        Assert.False(reader.Read());
        Assert.Equal(1, reader.RecordsAffected);
        Assert.True(reader.NextResult());
        Assert.Equal(2, reader.FieldCount);
        Assert.True(reader.Read());
        Assert.Equal(1L, reader.GetInt64(0));
        Assert.Equal("first", reader.GetString(1));
        Assert.False(reader.Read());
        Assert.False(reader.NextResult());
    }

    [Fact]
    public void ExecuteNonQuery_ScriptTransaction_CommitsAndRollsBack()
    {
        using var connection = Open();
        Execute(connection, "CREATE TABLE items (id INT, value STRING, PRIMARY KEY(id))");
        using var command = connection.CreateCommand();

        command.CommandText = "START TRANSACTION; INSERT INTO items (id, value) VALUES (1, 'committed'); COMMIT";
        command.ExecuteNonQuery();
        command.CommandText = "SELECT count(*) FROM items";
        Assert.Equal(1L, command.ExecuteScalar());

        command.CommandText = "BEGIN; INSERT INTO items (id, value) VALUES (2, 'rolled back'); ROLLBACK";
        command.ExecuteNonQuery();
        command.CommandText = "SELECT count(*) FROM items";
        Assert.Equal(1L, command.ExecuteScalar());
    }

    [Fact]
    public void ExecuteNonQuery_ScriptFailure_StopsSuffixAndKeepsCommittedPrefix()
    {
        using var connection = Open();
        Execute(connection, "CREATE TABLE items (id INT, value STRING, PRIMARY KEY(id))");
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO items (id, value) VALUES (1, 'prefix'); "
            + "INSERT INTO items (missing_column) VALUES ('failure'); "
            + "INSERT INTO items (id, value) VALUES (2, 'suffix')";

        Assert.ThrowsAny<Exception>(() => command.ExecuteNonQuery());
        command.CommandText = "SELECT id FROM items ORDER BY id";
        using var reader = command.ExecuteReader();
        Assert.True(reader.Read());
        Assert.Equal(1L, reader.GetInt64(0));
        Assert.False(reader.Read());
    }

    [Fact]
    public void ExecuteReader_ScriptTransactionControl_ConflictsWithBoundTransaction()
    {
        using var connection = Open();
        Execute(connection, "CREATE TABLE items (id INT, value STRING, PRIMARY KEY(id))");
        using var transaction = connection.BeginTransaction(IsolationLevel.ReadCommitted);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "BEGIN; INSERT INTO items (id, value) VALUES (1, 'conflict')";

        var exception = Assert.Throws<InvalidOperationException>(() => command.ExecuteReader());
        Assert.Contains("不能与 SndbTransaction 同时使用", exception.Message, StringComparison.Ordinal);
        transaction.Rollback();
    }

    [Fact]
    public void ExecuteReader_BoundTransaction_AllowsMultiStatementReadScript()
    {
        using var connection = Open();
        Execute(connection, "CREATE TABLE items (id INT, value STRING, PRIMARY KEY(id))");
        Execute(connection, "INSERT INTO items (id, value) VALUES (1, 'first')");
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT id FROM items; SELECT value FROM items";

        using var reader = command.ExecuteReader();
        Assert.True(reader.Read());
        Assert.Equal(1L, reader.GetInt64(0));
        Assert.True(reader.NextResult());
        Assert.True(reader.Read());
        Assert.Equal("first", reader.GetString(0));
        transaction.Rollback();
    }

    private SndbConnection Open()
    {
        var connection = new SndbConnection($"Data Source={_root}");
        connection.Open();
        return connection;
    }

    private static void Execute(SndbConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }
}

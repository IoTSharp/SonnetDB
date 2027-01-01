using SonnetDB.Engine;
using SonnetDB.Engine.Compaction;
using SonnetDB.Sql;
using SonnetDB.Sql.Execution;
using SonnetDB.Tables;
using Xunit;

namespace SonnetDB.Core.Tests.Sql;

/// <summary>验证关系表 CHECK 约束中的 NULL-safe distinct 比较。</summary>
public sealed class SqlDistinctFromCheckTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "sndb-distinct-from-check-" + Guid.NewGuid().ToString("N"));
    private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(30));

    [Fact]
    public void Check_IsDistinctFrom_UsesSqlNullSemanticsAndSurvivesReopen()
    {
        using (var database = Open())
        {
            Execute(database, """
                CREATE TABLE t_dispatch_data_maintenance (
                    Id STRING NOT NULL,
                    IsRepaired BOOL,
                    UnrepairedReason STRING,
                    PRIMARY KEY (Id),
                    CONSTRAINT CK_repaired_reason CHECK (
                        IsRepaired IS DISTINCT FROM FALSE
                        OR NULLIF(BTRIM(UnrepairedReason), '') IS NOT NULL
                    )
                )
                """);

            Execute(database, """
                INSERT INTO t_dispatch_data_maintenance (Id, IsRepaired, UnrepairedReason)
                VALUES
                    ('null-state', NULL, NULL),
                    ('repaired', TRUE, NULL),
                    ('reason', FALSE, 'manual repair'),
                    ('padded-reason', FALSE, '  manual repair  ')
                """);

            AssertCheckViolation(database,
                "INSERT INTO t_dispatch_data_maintenance (Id, IsRepaired, UnrepairedReason) "
                + "VALUES ('false-null', FALSE, NULL)");
            AssertCheckViolation(database,
                "INSERT INTO t_dispatch_data_maintenance (Id, IsRepaired, UnrepairedReason) "
                + "VALUES ('false-empty', FALSE, '')");
            AssertCheckViolation(database,
                "INSERT INTO t_dispatch_data_maintenance (Id, IsRepaired, UnrepairedReason) "
                + "VALUES ('false-whitespace', FALSE, '   ')");

            var rows = Rows(database,
                "SELECT Id FROM t_dispatch_data_maintenance ORDER BY Id");
            Assert.Equal(
                new object?[] { "null-state", "padded-reason", "reason", "repaired" },
                rows.Select(row => row[0]));
        }

        using var reopened = Open();
        AssertCheckViolation(reopened,
            "INSERT INTO t_dispatch_data_maintenance (Id, IsRepaired, UnrepairedReason) "
            + "VALUES ('reopened-false-empty', FALSE, '')");
        Assert.Equal(4, Rows(reopened,
            "SELECT Id FROM t_dispatch_data_maintenance").Count);
    }

    [Fact]
    public void Check_IsDistinctFrom_BindsParametersBeforePersisting()
    {
        using var database = Open();
        Execute(
            database,
            "CREATE TABLE parameterized_check (Id INT, Value BOOL, PRIMARY KEY (Id), "
            + "CHECK (Value IS DISTINCT FROM @blocked))",
            new SqlParameters().AddNamed("blocked", false));

        Execute(database, "INSERT INTO parameterized_check (Id, Value) VALUES (1, NULL), (2, TRUE)");
        AssertCheckViolation(database,
            "INSERT INTO parameterized_check (Id, Value) VALUES (3, FALSE)");
        Assert.Equal(2, Rows(database, "SELECT Id FROM parameterized_check").Count);
    }

    private Tsdb Open() => Tsdb.Open(new TsdbOptions
    {
        RootDirectory = _root,
        BackgroundFlush = new BackgroundFlushOptions { Enabled = false },
        Compaction = new CompactionPolicy { Enabled = false },
    });

    private object? Execute(Tsdb database, string sql, SqlParameters? parameters = null)
    {
        _timeout.Token.ThrowIfCancellationRequested();
        return SqlExecutor.Execute(
            database,
            null,
            sql,
            parameters,
            null,
            new SqlExecutionOptions { CancellationToken = _timeout.Token });
    }

    private IReadOnlyList<IReadOnlyList<object?>> Rows(Tsdb database, string sql)
        => Assert.IsType<SelectExecutionResult>(Execute(database, sql)).Rows;

    private void AssertCheckViolation(Tsdb database, string sql)
    {
        var exception = Assert.Throws<TableConstraintException>(() => Execute(database, sql));
        Assert.Equal(TableConstraintException.CheckViolation, exception.ErrorCode);
    }

    public void Dispose()
    {
        _timeout.Dispose();
        if (!Directory.Exists(_root))
            return;

        var absolute = Path.GetFullPath(_root);
        var temp = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
        if (!string.Equals(Path.GetDirectoryName(absolute), temp, StringComparison.OrdinalIgnoreCase)
            || !Path.GetFileName(absolute).StartsWith("sndb-distinct-from-check-", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("拒绝删除不属于本测试的临时目录。");
        }

        Directory.Delete(absolute, recursive: true);
    }
}

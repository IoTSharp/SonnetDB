using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using SonnetDB.EntityFrameworkCore.Extensions;
using SonnetDB.Tables;
using Xunit;

namespace SonnetDB.EntityFrameworkCore.Tests;

/// <summary>验证 EF Core 生成的 IS DISTINCT FROM CHECK 约束可以创建并执行。</summary>
public sealed class DistinctFromConstraintTests : IDisposable
{
    private readonly string _directory = Path.Combine(
        Path.GetTempPath(), "sndb-ef-distinct-from-" + Guid.NewGuid().ToString("N"));
    private readonly CancellationTokenSource _timeout = new(TimeSpan.FromMinutes(2));

    [Fact]
    public async Task EnsureCreated_WithDistinctFromCheck_EnforcesConstraintAndNullSemantics()
    {
        await using var context = CreateContext();
        Assert.True(await context.Database.EnsureCreatedAsync(_timeout.Token));

        context.Items.AddRange(
            new DispatchDataMaintenance { Id = "null-state", IsRepaired = null },
            new DispatchDataMaintenance { Id = "repaired", IsRepaired = true },
            new DispatchDataMaintenance { Id = "reason", IsRepaired = false, UnrepairedReason = "manual repair" });
        await context.SaveChangesAsync(_timeout.Token);

        context.Items.Add(new DispatchDataMaintenance { Id = "empty", IsRepaired = false, UnrepairedReason = "" });
        var exception = await Assert.ThrowsAsync<DbUpdateException>(
            () => context.SaveChangesAsync(_timeout.Token));
        Assert.Equal(
            TableConstraintException.CheckViolation,
            Assert.IsType<TableConstraintException>(exception.InnerException).ErrorCode);

        context.ChangeTracker.Clear();
        Assert.Equal(3, await context.Items.CountAsync(_timeout.Token));

        var rawException = await Assert.ThrowsAsync<TableConstraintException>(() =>
            context.Database.ExecuteSqlRawAsync(
                "INSERT INTO \"t_dispatch_data_maintenance\" (\"Id\", \"IsRepaired\", \"UnrepairedReason\") VALUES ('whitespace', FALSE, '   ')",
                _timeout.Token));
        Assert.Equal(TableConstraintException.CheckViolation, rawException.ErrorCode);
    }

    [Fact]
    public void MigrationsSqlGenerator_PreservesDistinctFromCheckExpression()
    {
        using var context = CreateContext();
        var generator = context.GetService<IMigrationsSqlGenerator>();
        var add = new AddCheckConstraintOperation
        {
            Name = "CK_repaired_reason",
            Table = "t_dispatch_data_maintenance",
            Sql = "IsRepaired IS DISTINCT FROM FALSE OR NULLIF(BTRIM(UnrepairedReason), '') IS NOT NULL",
        };

        var command = Assert.Single(generator.Generate([add]));
        Assert.Contains("IS DISTINCT FROM FALSE", command.CommandText, StringComparison.Ordinal);
        Assert.Contains("BTRIM(UnrepairedReason)", command.CommandText, StringComparison.Ordinal);
    }

    private DispatchContext CreateContext()
        => new(new DbContextOptionsBuilder<DispatchContext>()
            .UseSonnetDB($"Data Source={_directory}")
            .Options);

    public void Dispose()
    {
        _timeout.Dispose();
        if (!Directory.Exists(_directory))
            return;

        var absolute = Path.GetFullPath(_directory);
        var temp = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
        if (!string.Equals(Path.GetDirectoryName(absolute), temp, StringComparison.OrdinalIgnoreCase)
            || !Path.GetFileName(absolute).StartsWith("sndb-ef-distinct-from-", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("拒绝删除不属于本测试的临时目录。");
        }

        Directory.Delete(absolute, recursive: true);
    }

    private sealed class DispatchContext(DbContextOptions<DispatchContext> options) : DbContext(options)
    {
        internal DbSet<DispatchDataMaintenance> Items => Set<DispatchDataMaintenance>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<DispatchDataMaintenance>(entity =>
            {
                entity.ToTable("t_dispatch_data_maintenance", table =>
                    table.HasCheckConstraint(
                        "CK_repaired_reason",
                        "IsRepaired IS DISTINCT FROM FALSE OR NULLIF(BTRIM(UnrepairedReason), '') IS NOT NULL"));
                entity.HasKey(item => item.Id);
                entity.Property(item => item.Id).ValueGeneratedNever();
            });
        }
    }

    private sealed class DispatchDataMaintenance
    {
        public string Id { get; set; } = string.Empty;

        public bool? IsRepaired { get; set; }

        public string? UnrepairedReason { get; set; }
    }
}

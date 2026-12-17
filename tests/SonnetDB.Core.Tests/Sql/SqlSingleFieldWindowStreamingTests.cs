using SonnetDB.Engine;
using SonnetDB.Engine.Compaction;
using SonnetDB.Exceptions;
using SonnetDB.Model;
using SonnetDB.Sql.Execution;
using Xunit;

namespace SonnetDB.Core.Tests.Sql;

/// <summary>单字段窗口的序列边界、同时间戳合并及通用执行路径回归。</summary>
public sealed class SqlSingleFieldWindowStreamingTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("sndb-single-window-").FullName;
    private readonly CancellationTokenSource _deadline = new(TimeSpan.FromSeconds(30));

    /// <summary>同戳稳定次序、序列内状态和全局分页均与通用排序相同。</summary>
    [Theory]
    [InlineData("ASC")]
    [InlineData("DESC")]
    public void OrderedWindows_MergeTiesAndPageAcrossSeries(string direction)
    {
        using var db = Open();
        SqlExecutor.Execute(db, "INSERT INTO cpu (time, host, usage) VALUES " +
            "(0, 'a', 10), (0, 'b', 3), (1, 'b', 8), (2, 'a', 20), (2, 'c', 9), (2, 'b', 11), (2, 'a', 30)");
        const string sql = "SELECT host, time, usage, difference(usage), running_sum(usage) FROM cpu ORDER BY time ";
        var full = Select(db, sql + direction);
        Assert.Equal(6, full.Rows.Count);
        // 显式排序预算强制走原排序器，防止默认与实验组同时使用相同归并而掩盖错误。
        var reference = Assert.IsType<SelectExecutionResult>(SqlExecutor.Execute(db, null, sql + direction,
            null, null, new SqlExecutionOptions
            {
                CancellationToken = _deadline.Token,
                BlockingOperatorMemoryLimitBytes = 1024 * 1024,
            }));
        Assert.Equal(full.Rows.Count, reference.Rows.Count);
        for (int i = 0; i < 6; i++)
        {
            _deadline.Token.ThrowIfCancellationRequested();
            Assert.Equal(reference.Rows[i], full.Rows[i]);
        }
        var page = Select(db, sql + direction + " LIMIT 3 OFFSET 1");
        Assert.Equal(3, page.Rows.Count);
        Assert.Equal(full.Rows[1], page.Rows[0]);
        Assert.Equal(full.Rows[3], page.Rows[2]);
        Assert.Empty(Select(db, sql + direction + " LIMIT 2 OFFSET 9000000000").Rows);
        Assert.Equal(0, db.SqlMemoryBudget.ReservedBytes);
    }

    /// <summary>全量窗口先求值，归并只处理请求前缀，空页无需构造归并队列。</summary>
    [Theory]
    [InlineData(false, "ASC")]
    [InlineData(false, "DESC")]
    [InlineData(true, "ASC")]
    [InlineData(true, "DESC")]
    public void OrderedPage_StopsMergingAfterRequestedPrefix(bool stream, string direction)
    {
        using var db = Open();
        SqlExecutor.Execute(db, "INSERT INTO cpu (time, host, usage) VALUES " +
            "(0, 'a', 1), (0, 'b', 3), (1, 'a', 4), (1, 'b', 7), (2, 'a', 9), (2, 'b', 12)");
        string sql = "SELECT time, host, running_sum(usage) FROM cpu ORDER BY time " + direction;
        var options = new SqlExecutionOptions
        {
            CancellationToken = _deadline.Token,
            EnableSingleFieldWindowStreaming = stream,
        };
        var reference = Assert.IsType<SelectExecutionResult>(SqlExecutor.Execute(db, null, sql, null, null,
            options with { BlockingOperatorMemoryLimitBytes = 1024 * 1024 }));
        Assert.Equal(6, reference.Rows.Count);
        var canceled = Assert.Throws<RoutineExecutionException>(() => SqlExecutor.Execute(db, null,
            sql + " LIMIT 1 OFFSET 1", null, null, options with { CancellationToken = new CancellationToken(canceled: true) }));
        Assert.IsAssignableFrom<OperationCanceledException>(canceled.InnerException);
        Assert.Equal(0, db.SqlMemoryBudget.ReservedBytes);

        SqlExecutionMetricsSnapshot Measure(string page, int start, int count)
        {
            var metrics = new SqlExecutionMetrics();
            var result = Assert.IsType<SelectExecutionResult>(SqlExecutor.Execute(db, null, sql + page, null, null,
                options with { Metrics = metrics }));
            Assert.Equal(reference.Columns, result.Columns);
            Assert.Equal(count, result.Rows.Count);
            for (int i = 0; i < count; i++)
            {
                _deadline.Token.ThrowIfCancellationRequested();
                Assert.Equal(reference.Rows[start + i], result.Rows[i]);
            }
            Assert.Equal(0, db.SqlMemoryBudget.ReservedBytes);
            return metrics.Complete();
        }

        var full = Measure("", 0, 6);
        var small = Measure(" LIMIT 1 OFFSET 1", 1, 1);
        Assert.Equal(6, full.CandidateRows);
        Assert.Equal(full.CandidateRows, small.CandidateRows);
        Assert.InRange(small.SortComparisons, 1, full.SortComparisons - 1);
        Assert.Equal(0, Measure(" LIMIT 0", 0, 0).SortComparisons);
        Assert.Equal(0, Measure(" LIMIT 1 OFFSET 9223372036854775807", 0, 0).SortComparisons);
        Measure(" LIMIT 9223372036854775807 OFFSET 1", 1, 5);
    }

    /// <summary>单序列分页按最终方向定位，倒序读取仍返回从首点开始累加的结果。</summary>
    [Theory]
    [InlineData("ASC", 1L, 5d)]
    [InlineData("DESC", 2L, 12d)]
    public void OrderedPage_SingleSeriesPreservesWindowState(string direction, long time, double sum)
    {
        using var db = Open();
        SqlExecutor.Execute(db, "INSERT INTO cpu (time, host, usage) VALUES " +
            "(0, 'a', 2), (1, 'a', 3), (2, 'a', 7), (3, 'a', 11)");
        string sql = "SELECT time, running_sum(usage) FROM cpu ORDER BY time " + direction;
        Assert.Equal(new object?[] { time, sum }, Assert.Single(Select(db, sql + " LIMIT 1 OFFSET 1").Rows));
        Assert.Empty(Select(db, sql + " LIMIT 0").Rows);
        Assert.Empty(Select(db, sql + " LIMIT 1 OFFSET 4").Rows);
        Assert.Equal(0, db.SqlMemoryBudget.ReservedBytes);
    }

    /// <summary>批末和下一批首点都有重复值，窗口状态只推进一次且不能在换批时重置。</summary>
    [Theory]
    [InlineData(16)]
    [InlineData(8192)]
    public void DuplicateBoundary_CarriesStateAcrossBatches(int boundary)
    {
        using var db = Open();
        var tags = new Dictionary<string, string> { ["host"] = "a" };
        Point Create(int time, int value) => Point.Create("cpu", time, tags, new Dictionary<string, FieldValue>
        {
            ["usage"] = FieldValue.FromDouble(value),
        });

        Assert.InRange(boundary, 2, 8192);
        var points = new Point[boundary + 4];
        for (int i = 0; i < boundary; i++)
        {
            _deadline.Token.ThrowIfCancellationRequested();
            points[i] = Create(i, 1);
        }
        points[boundary] = Create(boundary - 1, 3);
        points[boundary + 1] = Create(boundary, 5);
        points[boundary + 2] = Create(boundary, 7);
        points[boundary + 3] = Create(boundary + 1, 11);
        Assert.Equal(points.Length, db.WriteMany(points.AsSpan(), _deadline.Token));

        const string sql = "SELECT time, usage, difference(usage), moving_average(usage, 2), running_sum(usage) FROM cpu";
        var result = Select(db, sql);
        Assert.Equal(boundary + 2, result.Rows.Count);
        Assert.Equal(new object?[] { boundary - 1L, 3d, 2d, 2d, boundary + 2d }, result.Rows[boundary - 1]);
        Assert.Equal(new object?[] { (long)boundary, 7d, 4d, 5d, boundary + 9d }, result.Rows[boundary]);
        Assert.Equal(new object?[] { boundary + 1L, 11d, 4d, 9d, boundary + 20d }, result.Rows[boundary + 1]);
    }

    /// <summary>多个窗口分别维护状态，每条序列从首个可见点开始计算。</summary>
    [Fact]
    public void MixedProjections_ResetEachWindowPerSeries()
    {
        using var db = Open();
        SqlExecutor.Execute(db, "INSERT INTO cpu (time, host, usage) VALUES " +
            "(0, 'a', 10), (500, 'b', 40), (1000, 'a', 14), (1500, 'b', 8)");

        var result = Select(db, "SELECT time, host, usage, moving_average(usage, 2) AS mean2, " +
            "running_sum(usage) AS total, row_number() OVER () AS rn FROM cpu ORDER BY time");

        Assert.Equal(["time", "host", "usage", "mean2", "total", "rn"], result.Columns);
        Assert.Collection(result.Rows,
            row => Assert.Equal(new object?[] { 0L, "a", 10d, null, 10d, 1L }, row),
            row => Assert.Equal(new object?[] { 500L, "b", 40d, null, 40d, 1L }, row),
            row => Assert.Equal(new object?[] { 1000L, "a", 14d, 12d, 24d, 2L }, row),
            row => Assert.Equal(new object?[] { 1500L, "b", 8d, 24d, 48d, 2L }, row));
    }

    /// <summary>跨段和内存的重复点只以最后可见值推进一次窗口，墓碑覆盖的点不参与计算。</summary>
    [Fact]
    public void OverlappingSegmentsAndMemory_AdvanceOncePerVisibleTimestamp()
    {
        using var db = Open();
        const string insert = "INSERT INTO cpu (time, host, usage) VALUES ";
        SqlExecutor.Execute(db, insert + "(0, 'a', 10), (1000, 'a', 81), (3000, 'a', 30)");
        db.FlushNow();
        SqlExecutor.Execute(db, insert + "(500, 'a', 99), (1000, 'a', 82), (3000, 'a', 32)");
        db.FlushNow();
        Assert.Equal(2, db.Segments.SegmentCount);
        SqlExecutor.Execute(db, insert + "(2000, 'a', 20), (1000, 'a', 12)");
        Assert.True(db.Delete("cpu", new Dictionary<string, string> { ["host"] = "a" }, "usage", 500, 500));

        var result = Select(db, "SELECT time, usage, cumulative_sum(usage), moving_average(usage, 2) FROM cpu");

        Assert.Collection(result.Rows,
            row => Assert.Equal(new object?[] { 0L, 10d, 10d, null }, row),
            row => Assert.Equal(new object?[] { 1000L, 12d, 22d, 11d }, row),
            row => Assert.Equal(new object?[] { 2000L, 20d, 42d, 16d }, row),
            row => Assert.Equal(new object?[] { 3000L, 32d, 74d, 26d }, row));
    }

    /// <summary>只在选定时间范围内计算差分，重置时保留 SQL 原有的负值和空值规则。</summary>
    [Fact]
    public void Differences_RespectRangeAndCounterReset()
    {
        using var db = Open();
        const string query = "SELECT time, difference(usage), derivative(usage, 1s), rate(usage), irate(usage) FROM cpu";
        Assert.Empty(Select(db, query).Rows);
        SqlExecutor.Execute(db, "INSERT INTO cpu (time, host, usage) VALUES " +
            "(0, 'a', 1), (500, 'a', 10), (1000, 'a', 2), (3000, 'a', 8)");

        Assert.Empty(Select(db, query + " WHERE time = 501").Rows);
        Assert.Equal(new object?[] { 500L, null, null, null, null },
            Assert.Single(Select(db, query + " WHERE time = 500").Rows));
        Assert.Collection(Select(db, query + " WHERE time >= 500 AND time <= 3000").Rows,
            row => Assert.Equal(new object?[] { 500L, null, null, null, null }, row),
            row => Assert.Equal(new object?[] { 1000L, -8d, -16d, null, null }, row),
            row => Assert.Equal(new object?[] { 3000L, 6d, 3d, 3d, 3d }, row));
    }

    /// <summary>多字段保持时间并集，残差在窗口计算后过滤，非流式函数可与流式函数混用。</summary>
    [Fact]
    public void Fallbacks_PreserveAlignmentAndFilterOrder()
    {
        using var db = Open();
        SqlExecutor.Execute(db, "INSERT INTO cpu (time, host, usage) VALUES (0, 'a', 2), (1000, 'a', 6)");
        SqlExecutor.Execute(db, "INSERT INTO cpu (time, host, other) VALUES (500, 'a', 9)");

        var sparse = Select(db, "SELECT time, other, running_sum(usage), rate(usage) FROM cpu");
        Assert.Collection(sparse.Rows,
            row => Assert.Equal(new object?[] { 0L, null, 2d, null }, row),
            row => Assert.Equal(new object?[] { 500L, 9d, 2d, null }, row),
            row => Assert.Equal(new object?[] { 1000L, null, 8d, 4d }, row));

        var filtered = Select(db, "SELECT time, running_sum(usage) FROM cpu WHERE usage > 3.0");
        Assert.Equal(new object?[] { 1000L, 8d }, Assert.Single(filtered.Rows));
        var mixed = Select(db, "SELECT time, running_sum(usage), integral(usage, 1s) FROM cpu");
        Assert.Collection(mixed.Rows,
            row => Assert.Equal(new object?[] { 0L, 2d, 0d }, row),
            row => Assert.Equal(new object?[] { 1000L, 8d, 4d }, row));
    }

    /// <summary>已取消的调用不遗留内存预留，也不影响下次查询的初始状态。</summary>
    [Fact]
    public void CanceledQuery_CanRetryWithFreshState()
    {
        using var db = Open();
        SqlExecutor.Execute(db, "INSERT INTO cpu (time, host, usage) VALUES (0, 'a', 2), (1, 'a', 6)");
        const string query = "SELECT running_sum(usage) FROM cpu";
        var error = Assert.Throws<RoutineExecutionException>(() => SqlExecutor.Execute(db, null, query, null, null,
            new SqlExecutionOptions
            {
                CancellationToken = new CancellationToken(canceled: true),
                EnableSingleFieldWindowStreaming = true,
            }));
        Assert.IsAssignableFrom<OperationCanceledException>(error.InnerException);
        Assert.Equal(0, db.SqlMemoryBudget.ReservedBytes);
        Assert.Collection(Select(db, query).Rows,
            row => Assert.Equal(2d, row[0]),
            row => Assert.Equal(8d, row[0]));
    }

    /// <summary>同一 MemTable 内保留的重复点也只按最后值推进一次，倒序分页在计算后执行。</summary>
    [Fact]
    public void KeepAll_UsesLastValueBeforeOrderingAndPagination()
    {
        using var db = Open();
        SqlExecutor.Execute(db, "INSERT INTO cpu (time, host, usage) VALUES " +
            "(1, 'a', 3), (1, 'a', 5), (2, 'a', 11), (3, 'a', 20), (3, 'a', 28)");
        const string sql = "SELECT time, usage, difference(usage), cumulative_sum(usage) FROM cpu ORDER BY time DESC LIMIT 2";
        var result = Select(db, sql);
        Assert.Collection(result.Rows,
            row => Assert.Equal(new object?[] { 3L, 28d, 17d, 44d }, row),
            row => Assert.Equal(new object?[] { 2L, 11d, 6d, 16d }, row));
    }

    /// <summary>既有物化预算不支持窗口，启用点流也必须在读取前明确拒绝。</summary>
    [Fact]
    public void MaterializationLimit_StillRejectsBeforeReading()
    {
        using var db = Open();
        SqlExecutor.Execute(db, "INSERT INTO cpu (time, host, usage) VALUES (0, 'a', 2)");
        var metrics = new SqlExecutionMetrics();
        var options = new SqlExecutionOptions
        {
            Metrics = metrics,
            EnableSingleFieldWindowStreaming = true,
            MaxMaterializedRows = 100,
        };
        Assert.Throws<NotSupportedException>(() => SqlExecutor.Execute(db, null,
            "SELECT moving_average(usage, 2) FROM cpu", null, null, options));
        Assert.Equal(0, metrics.Complete().CandidateRows);
        Assert.Equal(0, db.SqlMemoryBudget.ReservedBytes);
    }

    /// <summary>在同一个库上验证默认值、显式启用、分配减少、扫描成本和再次关闭。</summary>
    [Fact]
    public void OptIn_ReducesAllocationWithoutExtraScans()
    {
        Assert.False(SqlExecutionOptions.Default.EnableSingleFieldWindowStreaming);
        using var db = Open();
        var tags = new Dictionary<string, string> { ["host"] = "a" };
        for (int i = 0; i < 4096; i++)
        {
            _deadline.Token.ThrowIfCancellationRequested();
            db.Write(Point.Create("cpu", i, tags, new Dictionary<string, FieldValue>
            {
                ["usage"] = FieldValue.FromDouble(i % 101),
            }));
        }
        db.FlushNow();
        const string sql = "SELECT time, usage, moving_average(usage, 8), difference(usage), rate(usage) FROM cpu";
        SqlExecutionMetricsSnapshot Measure(bool enable)
        {
            var metrics = new SqlExecutionMetrics();
            var options = new SqlExecutionOptions
            {
                CancellationToken = _deadline.Token,
                Metrics = metrics,
                EnableSingleFieldWindowStreaming = enable,
            };
            var result = Assert.IsType<SelectExecutionResult>(SqlExecutor.Execute(db, null, sql, null, null, options));
            Assert.Equal(4096, result.Rows.Count);
            return metrics.Complete();
        }

        Measure(false);
        Measure(true);
        var baseline = Measure(false);
        var streamed = Measure(true);
        var restored = Measure(false);
        Assert.Equal(4096, streamed.CandidateRows);
        Assert.Equal(baseline.CandidateRows, streamed.CandidateRows);
        Assert.True(baseline.PhysicalReadSnapshotComplete && streamed.PhysicalReadSnapshotComplete);
        Assert.Equal(baseline.PhysicalReadBytes, streamed.PhysicalReadBytes);
        Assert.Equal(baseline.PhysicalReads, streamed.PhysicalReads);
        Assert.InRange(streamed.AllocatedBytes, 1, Math.Min(baseline.AllocatedBytes, restored.AllocatedBytes) * 3 / 4);
    }

    private Tsdb Open()
    {
        var db = Tsdb.Open(new TsdbOptions
        {
            RootDirectory = _root,
            DuplicateTimestampPolicy = DuplicateTimestampPolicy.KeepAll,
            BackgroundFlush = new BackgroundFlushOptions { Enabled = false },
            Compaction = new CompactionPolicy { Enabled = false },
        });
        try
        {
            SqlExecutor.Execute(db, "CREATE MEASUREMENT cpu (host TAG, usage FIELD FLOAT, other FIELD FLOAT)");
            return db;
        }
        catch
        {
            db.Dispose();
            throw;
        }
    }

    private SelectExecutionResult Select(Tsdb db, string sql)
    {
        var options = new SqlExecutionOptions { CancellationToken = _deadline.Token };
        var expected = Assert.IsType<SelectExecutionResult>(SqlExecutor.Execute(db, null, sql, null, null, options));
        var actual = Assert.IsType<SelectExecutionResult>(SqlExecutor.Execute(db, null, sql, null, null,
            options with { EnableSingleFieldWindowStreaming = true }));
        Assert.Equal(expected.Columns, actual.Columns);
        Assert.Equal(expected.Rows.Count, actual.Rows.Count);
        for (int i = 0; i < expected.Rows.Count; i++)
            Assert.Equal(expected.Rows[i], actual.Rows[i]);
        return actual;
    }

    /// <summary>仅回收本用例创建的临时目录和计时器。</summary>
    public void Dispose()
    {
        _deadline.Dispose();
        Assert.Equal(Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())),
            Path.GetDirectoryName(_root), ignoreCase: true);
        Directory.Delete(_root, recursive: true);
    }
}

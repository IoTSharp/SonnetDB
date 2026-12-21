using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Quartz;
using SonnetDB.Configuration;
using SonnetDB.Data;
using SonnetDB.Tests;
using Xunit;

namespace SonnetDB.Quartz.Tests;

public sealed class SonnetDbQuartzTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RestartPreservesJobAndPausedSimpleTriggerWithoutDuplicates(bool useRemoteServer)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var cancellationToken = timeout.Token;
        string directory = Directory.CreateTempSubdirectory("sonnetdb-quartz-").FullName;
        WebApplication? server = null;
        string schedulerName = $"sonnetdb-test-{Guid.NewGuid():N}";
        var jobKey = new JobKey("device-check", "platform");
        var triggerKey = new TriggerKey("device-check", "platform");
        DateTimeOffset scheduled = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 1800);

        try
        {
            string connectionString = $"Data Source={directory};Timeout=10";
            string? externalConnectionString = Environment.GetEnvironmentVariable("SONNETDB_QUARTZ_TEST_CONNECTION");
            if (useRemoteServer && !string.IsNullOrWhiteSpace(externalConnectionString))
            {
                connectionString = externalConnectionString;
            }
            else if (useRemoteServer)
            {
                var token = Guid.NewGuid().ToString("N");
                server = TestServerHost.Build(new ServerOptions
                {
                    DataRoot = directory,
                    Tokens = new Dictionary<string, string>(StringComparer.Ordinal) { [token] = "admin" },
                });
                await server.StartAsync(cancellationToken);
                var addresses = server.Services.GetRequiredService<IServer>().Features
                    .Get<IServerAddressesFeature>() ?? throw new InvalidOperationException("Kestrel 未暴露监听地址。");
                connectionString = $"Data Source=sonnetdb+{addresses.Addresses.Single()}/quartz;Token={token};Timeout=10;Protocol=rest";
            }

            await SonnetDbQuartzSchema.EnsureCreatedAsync(connectionString, cancellationToken);
            var scheduler = await CreateSchedulerAsync(schedulerName, connectionString);
            try
            {
                var metadata = await scheduler.GetMetadata(cancellationToken);
                Assert.True(metadata.JobStorePersistent);
                Assert.False(metadata.JobStoreClustered);
                var job = JobBuilder.Create<NoOpJob>().WithIdentity(jobKey).UsingJobData("probe", "present").Build();
                var trigger = TriggerBuilder.Create().WithIdentity(triggerKey).ForJob(jobKey)
                    .StartAt(scheduled).WithSimpleSchedule(value => value.WithInterval(TimeSpan.FromMinutes(1)).RepeatForever()).Build();

                await scheduler.ScheduleJob(job, trigger, cancellationToken: cancellationToken);
                await scheduler.PauseTrigger(triggerKey, cancellationToken);
                await scheduler.Start(cancellationToken);
            }
            finally
            {
                await StopSchedulerAsync(scheduler);
            }

            await SonnetDbQuartzSchema.EnsureCreatedAsync(connectionString, cancellationToken);
            scheduler = await CreateSchedulerAsync(schedulerName, connectionString);
            try
            {
                await scheduler.Start(cancellationToken);
                var job = await scheduler.GetJobDetail(jobKey, cancellationToken);
                Assert.NotNull(job);
                Assert.Equal("present", job.JobDataMap.GetString("probe"));
                var trigger = Assert.IsAssignableFrom<ISimpleTrigger>(await scheduler.GetTrigger(triggerKey, cancellationToken));
                Assert.Equal(scheduled, trigger.NextFireTimeUtc);
                Assert.Equal(TimeSpan.FromMinutes(1), trigger.RepeatInterval);
                Assert.Equal(TriggerState.Paused, await scheduler.GetTriggerState(triggerKey, cancellationToken));
                Assert.Single(await scheduler.GetTriggersOfJob(jobKey, cancellationToken));
                await scheduler.ResumeTrigger(triggerKey, cancellationToken);
                Assert.Equal(TriggerState.Normal, await scheduler.GetTriggerState(triggerKey, cancellationToken));

                var listener = new CompletionListener();
                scheduler.ListenerManager.AddJobListener(listener);
                var dueTrigger = trigger.GetTriggerBuilder().StartNow().Build();
                Assert.NotNull(await scheduler.RescheduleJob(triggerKey, dueTrigger, cancellationToken));
                Assert.Null(await listener.Completed.Task.WaitAsync(cancellationToken));
            }
            finally
            {
                await StopSchedulerAsync(scheduler);
            }
        }
        finally
        {
            if (server is not null)
            {
                using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await server.StopAsync(shutdown.Token);
                await server.DisposeAsync();
            }

            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task SchemaInitializationHonorsPreCancellation()
    {
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            SonnetDbQuartzSchema.EnsureCreatedAsync("Data Source=unused", new CancellationToken(canceled: true)));
    }

    [Fact]
    public async Task SchemaInitializationPreservesLegacyPauseAndFiredRowsOnRetry()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        CancellationToken cancellationToken = timeout.Token;
        string directory = Directory.CreateTempSubdirectory("sonnetdb-quartz-upgrade-").FullName;
        string connectionString = $"Data Source={directory}";
        try
        {
            await using (var legacy = new SndbConnection(connectionString))
            {
                await legacy.OpenAsync(cancellationToken);
                await using var create = new SndbCommand("""
                    CREATE TABLE QRTZ_PAUSED_TRIGGER_GRPS (
                        SCHED_NAME STRING NOT NULL,
                        TRIGGER_GROUP STRING NOT NULL,
                        PAUSE_REASON STRING,
                        PRIMARY KEY (SCHED_NAME, TRIGGER_GROUP)
                    )
                    """, legacy);
                await create.ExecuteNonQueryAsync(cancellationToken);
                await using var insert = new SndbCommand("""
                    INSERT INTO QRTZ_PAUSED_TRIGGER_GRPS (SCHED_NAME, TRIGGER_GROUP, PAUSE_REASON)
                    VALUES ('platform', 'devices', 'maintenance')
                    """, legacy);
                await insert.ExecuteNonQueryAsync(cancellationToken);
                await using var fired = new SndbCommand("""
                    CREATE TABLE QRTZ_FIRED_TRIGGERS (
                        SCHED_NAME STRING NOT NULL, ENTRY_ID STRING NOT NULL, INSTANCE_NAME STRING NOT NULL,
                        TRIGGER_NAME STRING NOT NULL, TRIGGER_GROUP STRING NOT NULL, JOB_NAME STRING,
                        JOB_GROUP STRING, SCHED_TIME INT NOT NULL, PRIMARY KEY (SCHED_NAME, ENTRY_ID)
                    )
                    """, legacy);
                await fired.ExecuteNonQueryAsync(cancellationToken);
                await using var previous = new SndbCommand("""
                    INSERT INTO QRTZ_FIRED_TRIGGERS
                        (SCHED_NAME, ENTRY_ID, INSTANCE_NAME, TRIGGER_NAME, TRIGGER_GROUP, SCHED_TIME)
                    VALUES ('platform', 'legacy', 'node', 'check', 'devices', 1797796970160)
                    """, legacy);
                await previous.ExecuteNonQueryAsync(cancellationToken);
            }

            await SonnetDbQuartzSchema.EnsureCreatedAsync(connectionString, cancellationToken);
            await SonnetDbQuartzSchema.EnsureCreatedAsync(connectionString, cancellationToken);

            await using var reopened = new SndbConnection(connectionString);
            await reopened.OpenAsync(cancellationToken);
            await using (var fired = new SndbCommand("""
                SELECT SCHED_TIME, OCCURRENCE_TIME, RETRY_ATTEMPT FROM QRTZ_FIRED_TRIGGERS WHERE ENTRY_ID = 'legacy'
                """, reopened))
            await using (var previous = await fired.ExecuteReaderAsync(cancellationToken))
            {
                Assert.True(await previous.ReadAsync(cancellationToken));
                Assert.Equal(1797796970160L, previous.GetInt64(0));
                Assert.True(previous.IsDBNull(1));
                Assert.True(previous.IsDBNull(2));
                Assert.False(await previous.ReadAsync(cancellationToken));
            }
            await using var select = new SndbCommand("""
                SELECT SCHED_NAME, TRIGGER_GROUP, PAUSE_REASON, PAUSED_BY, PAUSED_AT
                FROM QRTZ_PAUSED_TRIGGER_GRPS
                """, reopened);
            await using var rows = await select.ExecuteReaderAsync(cancellationToken);
            Assert.True(await rows.ReadAsync(cancellationToken));
            Assert.Equal("platform", rows.GetString(0));
            Assert.Equal("devices", rows.GetString(1));
            Assert.Equal("maintenance", rows.GetString(2));
            Assert.True(rows.IsDBNull(3));
            Assert.True(rows.IsDBNull(4));
            Assert.False(await rows.ReadAsync(cancellationToken));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static async Task<IScheduler> CreateSchedulerAsync(string schedulerName, string connectionString)
    {
        var builder = QuartzSchedulerBuilder.Create(quartz =>
        {
            quartz.ConfigureScheduler(options => options.InstanceName = schedulerName);
            quartz.UsePersistentStore(store => store.UseSonnetDB(connectionString));
        });
        return await builder.BuildScheduler();
    }

    private static async Task StopSchedulerAsync(IScheduler scheduler)
    {
        using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await scheduler.Shutdown(waitForJobsToComplete: true, shutdown.Token);
    }

    public sealed class NoOpJob : IJob
    {
        public ValueTask Execute(IJobExecutionContext context, CancellationToken cancellationToken = default) =>
            ValueTask.CompletedTask;
    }

    private sealed class CompletionListener : IJobListener
    {
        public TaskCompletionSource<JobExecutionException?> Completed { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask JobWasExecuted(
            IJobExecutionContext context,
            JobExecutionException? jobException,
            CancellationToken cancellationToken = default)
        {
            Completed.TrySetResult(jobException);
            return ValueTask.CompletedTask;
        }
    }
}

using ITNavet.Infrastructure.Work;
using ITNavet.TestSupport;
using Microsoft.Extensions.DependencyInjection;

namespace ITNavet.IntegrationTests;

/// <summary>Jobbhanterare för tester: en som alltid fallerar (som ett trasigt plugin) och en som lyckas.</summary>
public sealed class AlwaysFailingJob : IJobHandler
{
    public string Kind => "test.plugin.broken";

    public Task HandleAsync(JobContext context, CancellationToken ct) => throw new InvalidOperationException("Pluginet är trasigt");
}

public sealed class CountingJob : IJobHandler
{
    public static int Runs;

    public string Kind => "test.ok";

    public Task HandleAsync(JobContext context, CancellationToken ct)
    {
        Interlocked.Increment(ref Runs);
        return Task.CompletedTask;
    }
}

public sealed class JobApp : ItNavetApp
{
    public JobApp() => TestServices = s =>
    {
        s.AddScoped<IJobHandler, AlwaysFailingJob>();
        s.AddScoped<IJobHandler, CountingJob>();
    };
}

/// <summary>SEC-17 och schemaläggning: retry, isolering mellan jobb, lease och skydd mot dubbel körning.</summary>
public class JobTests(JobApp app) : IClassFixture<JobApp>
{
    private JobQueue Queue => app.Factory.Services.GetRequiredService<JobQueue>();

    [Fact]
    public async Task Failing_plugin_job_is_retried_with_backoff_and_does_not_block_others()
    {
        var broken = await Queue.EnqueueAsync(new JobRequest("test.plugin.broken", "se.test.plugin", MaxAttempts: 3), CancellationToken.None);
        var ok = await Queue.EnqueueAsync(new JobRequest("test.ok", "core"), CancellationToken.None);
        await app.RunJobsAsync();

        Assert.Equal("succeeded", await app.Database.ScalarAsync<string>("SELECT status FROM core_job WHERE id = @ok", new { ok }));
        Assert.Equal("pending", await app.Database.ScalarAsync<string>("SELECT status FROM core_job WHERE id = @broken", new { broken }));
        Assert.Equal(1, await app.Database.ScalarAsync<int>("SELECT attempts FROM core_job WHERE id = @broken", new { broken }));
        Assert.True(await app.Database.ScalarAsync<DateTime>("SELECT run_after FROM core_job WHERE id = @broken", new { broken }) > DateTime.UtcNow);
        Assert.Contains("trasigt", await app.Database.ScalarAsync<string>("SELECT last_error FROM core_job WHERE id = @broken", new { broken }), StringComparison.Ordinal);

        for (var i = 0; i < 2; i++)
        {
            await app.Database.ExecuteAsync("UPDATE core_job SET run_after = UTC_TIMESTAMP(6) WHERE id = @broken", new { broken });
            await app.RunJobsAsync();
        }

        Assert.Equal("dead", await app.Database.ScalarAsync<string>("SELECT status FROM core_job WHERE id = @broken", new { broken }));
    }

    [Fact]
    public async Task Same_idempotency_key_enqueues_once()
    {
        Assert.NotNull(await Queue.EnqueueAsync(new JobRequest("test.ok", "core", IdempotencyKey: "en-gang"), CancellationToken.None));
        Assert.Null(await Queue.EnqueueAsync(new JobRequest("test.ok", "core", IdempotencyKey: "en-gang"), CancellationToken.None));
    }

    [Fact]
    public async Task Expired_lease_is_reclaimed_after_crash()
    {
        var id = await Queue.EnqueueAsync(new JobRequest("test.ok", "core"), CancellationToken.None);
        await app.Database.ExecuteAsync(
            "UPDATE core_job SET status = 'running', locked_by = 'kraschad', locked_until = UTC_TIMESTAMP(6) - INTERVAL 1 SECOND, attempts = 1 WHERE id = @id", new { id });
        await app.RunJobsAsync();
        Assert.Equal("succeeded", await app.Database.ScalarAsync<string>("SELECT status FROM core_job WHERE id = @id", new { id }));
    }

    [Fact]
    public async Task Schedule_survives_restart_and_never_runs_twice_for_same_slot()
    {
        await app.Database.ExecuteAsync(
            "INSERT INTO core_schedule (schedule_key, job_kind, owner_component, interval_seconds, next_run_at) VALUES ('test.tick', 'test.ok', 'core', 60, UTC_TIMESTAMP(6) - INTERVAL 1 SECOND)");
        var runner1 = app.Factory.Services.GetRequiredService<JobRunner>();
        var runner2 = ActivatorUtilities.CreateInstance<JobRunner>(app.Factory.Services);
        await Task.WhenAll(runner1.RunOnceAsync(CancellationToken.None), runner2.RunOnceAsync(CancellationToken.None), app.RunJobsAsync());

        Assert.Equal(1, await app.Database.ScalarAsync<long>("SELECT COUNT(*) FROM core_job WHERE idempotency_key LIKE 'test.tick@%'"));
        Assert.True(await app.Database.ScalarAsync<DateTime>("SELECT next_run_at FROM core_schedule WHERE schedule_key = 'test.tick'") > DateTime.UtcNow);
    }
}

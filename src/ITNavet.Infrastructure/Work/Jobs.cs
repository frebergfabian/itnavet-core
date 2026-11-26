using System.Text.Json;
using Dapper;
using ITNavet.Core.Security;
using ITNavet.Infrastructure.Data;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MySqlConnector;

namespace ITNavet.Infrastructure.Work;

public sealed class JobOptions
{
    public const string Section = "Jobs";

    /// <summary>Kör bakgrundsarbetaren i appen. Kan stängas av för t.ex. tester som driver kön själva.</summary>
    public bool Enabled { get; set; } = true;

    public int PollIntervalMilliseconds { get; set; } = 2000;

    public int LeaseSeconds { get; set; } = 300;

    public int TimeoutSeconds { get; set; } = 240;

    public int BatchSize { get; set; } = 20;
}

public sealed record JobRequest(
    string Kind,
    string OwnerComponent,
    object? Payload = null,
    PrincipalRef? Principal = null,
    string? IdempotencyKey = null,
    DateTime? RunAfter = null,
    int MaxAttempts = 5);

public sealed record JobContext(Guid JobId, string Kind, JsonElement Payload, PrincipalRef? Principal, int Attempt, IServiceProvider Services);

/// <summary>
/// Hanterare för en jobbtyp. Ett jobb som agerar för en principal ska verifiera principalens
/// åtkomst vid exekvering – rättigheter kan ha ändrats sedan jobbet lades. Långa externa anrop
/// görs här, utanför databastransaktioner.
/// </summary>
public interface IJobHandler
{
    string Kind { get; }

    Task HandleAsync(JobContext context, CancellationToken ct);
}

public sealed record JobInfo(
    Guid Id, string Kind, string OwnerComponent, string Status, int Attempts, int MaxAttempts, DateTime RunAfter, string? LastError,
    DateTime CreatedAt, DateTime? CompletedAt);

/// <summary>
/// MySQL-baserad jobbkö: claim med FOR UPDATE SKIP LOCKED och lease, retry med exponentiell
/// backoff, idempotensnyckel. Ett jobb vars lease gått ut (krasch) kan tas av en annan arbetare.
/// </summary>
public sealed class JobQueue
{
    private readonly IDbConnectionFactory _db;
    private readonly TimeProvider _time;

    public JobQueue(IDbConnectionFactory db, TimeProvider time)
    {
        DapperConfiguration.EnsureConfigured();
        _db = db;
        _time = time;
    }

    /// <summary>Lägger ett jobb. Finns redan ett jobb med samma idempotensnyckel returneras null.</summary>
    public async Task<Guid?> EnqueueAsync(JobRequest request, CancellationToken ct, MySqlConnection? connection = null, MySqlTransaction? tx = null)
    {
        var id = Guid.NewGuid();
        var now = _time.GetUtcNow().UtcDateTime;
        var args = new
        {
            id,
            request.Kind,
            request.OwnerComponent,
            payload = request.Payload is null ? null : JsonSerializer.Serialize(request.Payload),
            principalKind = request.Principal is null ? "system" : request.Principal.Kind == PrincipalKind.User ? "user" : "service",
            principalId = request.Principal?.Id,
            request.MaxAttempts,
            runAfter = request.RunAfter ?? now,
            request.IdempotencyKey,
            now,
        };
        const string sql =
            """
            INSERT IGNORE INTO core_job (id, kind, owner_component, payload, principal_kind, principal_id, status, max_attempts, run_after, idempotency_key, created_at, updated_at)
            VALUES (@id, @Kind, @OwnerComponent, @payload, @principalKind, @principalId, 'pending', @MaxAttempts, @runAfter, @IdempotencyKey, @now, @now)
            """;
        int rows;
        if (connection is not null)
        {
            rows = await connection.ExecuteAsync(sql, args, tx);
        }
        else
        {
            await using var c = await _db.OpenAsync(ct);
            rows = await c.ExecuteAsync(sql, args);
        }

        return rows == 1 ? id : null;
    }

    internal sealed record ClaimedJob(Guid Id, string Kind, string? Payload, string PrincipalKind, Guid? PrincipalId, int Attempts, int MaxAttempts);

    internal async Task<ClaimedJob?> ClaimAsync(string worker, IReadOnlyCollection<string> kinds, TimeSpan lease, CancellationToken ct)
    {
        if (kinds.Count == 0)
        {
            return null;
        }

        var now = _time.GetUtcNow().UtcDateTime;
        await using var c = await _db.OpenAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        var job = await c.QuerySingleOrDefaultAsync<ClaimedJob>(
            """
            SELECT id AS Id, kind AS Kind, CAST(payload AS CHAR) AS Payload, principal_kind AS PrincipalKind, principal_id AS PrincipalId,
                   attempts AS Attempts, max_attempts AS MaxAttempts
            FROM core_job
            WHERE kind IN @kinds AND ((status = 'pending' AND run_after <= @now) OR (status = 'running' AND locked_until < @now))
            ORDER BY run_after, id LIMIT 1 FOR UPDATE SKIP LOCKED
            """, new { kinds, now }, tx);
        if (job is null)
        {
            await tx.RollbackAsync(ct);
            return null;
        }

        await c.ExecuteAsync(
            "UPDATE core_job SET status = 'running', attempts = attempts + 1, locked_by = @worker, locked_until = @until, updated_at = @now WHERE id = @Id",
            new { job.Id, worker, until = now + lease, now }, tx);
        await tx.CommitAsync(ct);
        return job with { Attempts = job.Attempts + 1 };
    }

    internal async Task CompleteAsync(Guid id, CancellationToken ct)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        await using var c = await _db.OpenAsync(ct);
        await c.ExecuteAsync(
            "UPDATE core_job SET status = 'succeeded', completed_at = @now, updated_at = @now, locked_by = NULL, locked_until = NULL, last_error = NULL WHERE id = @id",
            new { id, now });
    }

    /// <summary>Misslyckat försök: ny körning efter backoff, eller 'dead' när försöken är slut. Felet lagras utan hemligheter.</summary>
    internal async Task FailAsync(ClaimedJob job, string error, CancellationToken ct)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        var dead = job.Attempts >= job.MaxAttempts;
        var delay = TimeSpan.FromSeconds(Math.Min(3600, 5 * Math.Pow(2, job.Attempts - 1)));
        await using var c = await _db.OpenAsync(ct);
        await c.ExecuteAsync(
            """
            UPDATE core_job SET status = @status, run_after = @runAfter, last_error = @error, updated_at = @now,
                locked_by = NULL, locked_until = NULL, completed_at = CASE WHEN @dead THEN @now ELSE NULL END
            WHERE id = @id
            """,
            new { id = job.Id, status = dead ? "dead" : "pending", runAfter = now + delay, error = error.Length > 1000 ? error[..1000] : error, now, dead });
    }

    public async Task<IReadOnlyList<JobInfo>> ListAsync(string? status, int limit, CancellationToken ct)
    {
        await using var c = await _db.OpenAsync(ct);
        return (await c.QueryAsync<JobInfo>(
            """
            SELECT id AS Id, kind AS Kind, owner_component AS OwnerComponent, status AS Status, attempts AS Attempts, max_attempts AS MaxAttempts,
                   run_after AS RunAfter, last_error AS LastError, created_at AS CreatedAt, completed_at AS CompletedAt
            FROM core_job WHERE (@status IS NULL OR status = @status) ORDER BY updated_at DESC LIMIT @limit
            """, new { status, limit = Math.Clamp(limit, 1, 200) })).ToList();
    }
}

/// <summary>Händelse från outboxen till prenumeranter i processen (t.ex. notifieringar).</summary>
public sealed record OutboxEvent(long Id, Guid EventId, string EventType, Guid? ResourceId, JsonElement Payload);

public interface IOutboxSubscriber
{
    Task HandleAsync(OutboxEvent outboxEvent, CancellationToken ct);
}

/// <summary>
/// En körning av bakgrundsarbetet: schemalagda jobb, outbox och jobbkö. Används av
/// <see cref="JobWorkerService"/> och direkt av tester.
/// </summary>
public sealed class JobRunner
{
    private readonly IDbConnectionFactory _db;
    private readonly JobQueue _queue;
    private readonly IServiceScopeFactory _scopes;
    private readonly TimeProvider _time;
    private readonly JobOptions _options;
    private readonly ILogger<JobRunner> _logger;
    private readonly string _worker = Truncate($"{Environment.MachineName}:{Environment.ProcessId}:{Guid.NewGuid():N}", 100);

    private static string Truncate(string v, int max) => v.Length <= max ? v : v[..max];

    public JobRunner(IDbConnectionFactory db, JobQueue queue, IServiceScopeFactory scopes, TimeProvider time, IOptions<JobOptions> options, ILogger<JobRunner> logger)
    {
        DapperConfiguration.EnsureConfigured();
        _db = db;
        _queue = queue;
        _scopes = scopes;
        _time = time;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<int> RunOnceAsync(CancellationToken ct)
    {
        using (var maintenanceScope = _scopes.CreateScope())
        {
            if ((await maintenanceScope.ServiceProvider.GetRequiredService<MaintenanceState>().GetAsync(ct)).On)
            {
                return 0;
            }
        }

        await EnqueueDueSchedulesAsync(ct);
        await DispatchOutboxAsync(ct);
        var processed = 0;
        using var scope = _scopes.CreateScope();
        var handlers = scope.ServiceProvider.GetServices<IJobHandler>().ToDictionary(h => h.Kind, StringComparer.Ordinal);
        while (processed < _options.BatchSize)
        {
            var job = await _queue.ClaimAsync(_worker, handlers.Keys, TimeSpan.FromSeconds(_options.LeaseSeconds), ct);
            if (job is null)
            {
                break;
            }

            processed++;
            await ExecuteAsync(job, handlers[job.Kind], scope.ServiceProvider, ct);
        }

        return processed;
    }

    /// <summary>Ett fel i ett jobb fångas och ger retry; det stoppar aldrig andra jobb.</summary>
    private async Task ExecuteAsync(JobQueue.ClaimedJob job, IJobHandler handler, IServiceProvider services, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(_options.TimeoutSeconds));
        try
        {
            using var payload = JsonDocument.Parse(job.Payload ?? "{}");
            PrincipalRef? principal = job.PrincipalId is { } pid
                ? job.PrincipalKind == "user" ? PrincipalRef.User(pid) : PrincipalRef.Service(pid)
                : null;
            await handler.HandleAsync(new JobContext(job.Id, job.Kind, payload.RootElement.Clone(), principal, job.Attempts, services), timeout.Token);
            await _queue.CompleteAsync(job.Id, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Jobb {JobId} ({Kind}) misslyckades, försök {Attempt}", job.Id, job.Kind, job.Attempts);
            await _queue.FailAsync(job, $"{ex.GetType().Name}: {ex.Message}", ct);
        }
    }

    /// <summary>
    /// Schemalagt arbete: next_run_at flyttas med compare-and-set och jobbet läggs i samma
    /// transaktion, med periodens tid i idempotensnyckeln. Två instanser kan aldrig köra samma period.
    /// </summary>
    private async Task EnqueueDueSchedulesAsync(CancellationToken ct)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        await using var c = await _db.OpenAsync(ct);
        var due = (await c.QueryAsync<(string Key, string Kind, string Owner, int Interval, DateTime Next)>(
            "SELECT schedule_key, job_kind, owner_component, interval_seconds, next_run_at FROM core_schedule WHERE is_enabled = 1 AND next_run_at <= @now",
            new { now })).ToList();
        foreach (var s in due)
        {
            await using var tx = await c.BeginTransactionAsync(ct);
            var moved = await c.ExecuteAsync(
                "UPDATE core_schedule SET next_run_at = @upcoming, last_enqueued_at = @now WHERE schedule_key = @Key AND next_run_at = @Next",
                new { s.Key, s.Next, upcoming = now.AddSeconds(s.Interval), now }, tx);
            if (moved == 1)
            {
                await _queue.EnqueueAsync(new JobRequest(s.Kind, s.Owner, new { schedule = s.Key }, IdempotencyKey: $"{s.Key}@{s.Next:yyyyMMddTHHmmss.ffffff}"), ct, c, tx);
            }

            await tx.CommitAsync(ct);
        }
    }

    private async Task DispatchOutboxAsync(CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var subscribers = scope.ServiceProvider.GetServices<IOutboxSubscriber>().ToList();
        await using var c = await _db.OpenAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        var rows = (await c.QueryAsync<(long Id, Guid EventId, string EventType, Guid? ResourceId, string Payload, int Attempts)>(
            """
            SELECT id, event_id, event_type, resource_id, CAST(payload AS CHAR), attempts FROM core_outbox
            WHERE dispatched_at IS NULL ORDER BY id LIMIT 100 FOR UPDATE SKIP LOCKED
            """, transaction: tx)).ToList();
        var now = _time.GetUtcNow().UtcDateTime;
        foreach (var row in rows)
        {
            try
            {
                using var doc = JsonDocument.Parse(row.Payload);
                var e = new OutboxEvent(row.Id, row.EventId, row.EventType, row.ResourceId, doc.RootElement.Clone());
                foreach (var s in subscribers)
                {
                    await s.HandleAsync(e, ct);
                }

                await c.ExecuteAsync("UPDATE core_outbox SET dispatched_at = @now, attempts = attempts + 1 WHERE id = @Id", new { now, row.Id }, tx);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Outbox-händelse {EventId} misslyckades", row.EventId);
                // Efter tio försök markeras händelsen som hanterad med fel så att den inte blockerar.
                await c.ExecuteAsync(
                    "UPDATE core_outbox SET attempts = attempts + 1, last_error = @error, dispatched_at = CASE WHEN attempts + 1 >= 10 THEN @now ELSE NULL END WHERE id = @Id",
                    new { row.Id, now, error = ex.Message.Length > 1000 ? ex.Message[..1000] : ex.Message }, tx);
            }
        }

        await tx.CommitAsync(ct);
    }
}

public sealed class JobWorkerService(JobRunner runner, IOptions<JobOptions> options, ILogger<JobWorkerService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Enabled)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await runner.RunOnceAsync(stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(ex, "Bakgrundsarbetet misslyckades; försöker igen");
            }

            await Task.Delay(options.Value.PollIntervalMilliseconds, stoppingToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }
}

/// <summary>Jobb: skanna en bilaga som väntar på skanning.</summary>
public sealed class AttachmentScanJob(AttachmentService attachments) : IJobHandler
{
    public string Kind => "core.attachments.scan";

    public async Task HandleAsync(JobContext context, CancellationToken ct)
    {
        var id = context.Payload.GetProperty("attachmentId").GetGuid();
        if (await attachments.ScanAsync(id, ct) == ScanVerdict.Unavailable)
        {
            throw new InvalidOperationException("Skannern är otillgänglig.");
        }
    }
}

/// <summary>Schemalagt: försök skanna alla väntande bilagor (t.ex. efter att skannern varit nere).</summary>
public sealed class ScanPendingAttachmentsJob(AttachmentService attachments) : IJobHandler
{
    public string Kind => "core.attachments.scan_pending";

    public async Task HandleAsync(JobContext context, CancellationToken ct)
    {
        foreach (var id in await attachments.PendingAsync(ct))
        {
            await attachments.ScanAsync(id, ct);
        }
    }
}

/// <summary>
/// Underhållsläge som uppdateraren slår på under installation. Läses från databasen med kort
/// cache. I underhållsläge avvisas ändrande API-anrop och bakgrundsjobb pausas.
/// </summary>
public sealed class MaintenanceState(IDbConnectionFactory db, TimeProvider time)
{
    private (DateTime At, bool On, string? Reason) _cached;

    public async Task<(bool On, string? Reason)> GetAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow().UtcDateTime;
        if (now - _cached.At < TimeSpan.FromSeconds(2))
        {
            return (_cached.On, _cached.Reason);
        }

        try
        {
            await using var c = await db.OpenAsync(ct);
            var row = await c.QuerySingleOrDefaultAsync<(bool On, string? Reason)>(
                "SELECT maintenance_mode, maintenance_reason FROM core_installation WHERE id = 1");
            _cached = (now, row.On, row.Reason);
        }
        catch (MySqlException)
        {
            _cached = (now, false, null);
        }

        return (_cached.On, _cached.Reason);
    }
}

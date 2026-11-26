using System.Text.Json;
using Dapper;
using ITNavet.Core.Audit;
using ITNavet.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using MySqlConnector;

namespace ITNavet.Infrastructure.Audit;

public sealed record AuditRecord(
    Guid EventId,
    DateTime OccurredAt,
    string ActorKind,
    Guid? ActorUserId,
    string? ActorUserName,
    string? TechnicalIdentity,
    Guid? OrganisationId,
    string Operation,
    string? ResourceType,
    string? ResourceId,
    string Outcome,
    string? CorrelationId,
    string? IpAddress,
    string? Details);

public sealed class MySqlAuditWriter : IAuditWriter
{
    private readonly IDbConnectionFactory _db;
    private readonly TimeProvider _time;
    private readonly ILogger<MySqlAuditWriter> _logger;

    public MySqlAuditWriter(IDbConnectionFactory db, TimeProvider time, ILogger<MySqlAuditWriter> logger)
    {
        DapperConfiguration.EnsureConfigured();
        _db = db;
        _time = time;
        _logger = logger;
    }

    public async Task WriteAsync(AuditEvent auditEvent, CancellationToken ct)
    {
        try
        {
            await using var c = await _db.OpenAsync(ct);
            await WriteAsync(c, null, auditEvent, _time.GetUtcNow().UtcDateTime);
        }
        catch (Exception ex) when (ex is MySqlException or TimeoutException or InvalidOperationException)
        {
            // Kontrollerad fallback för händelser utanför en verksamhetstransaktion. Händelsen
            // går till den strukturerade driftloggen så att den kan fångas av loggmottagaren.
            _logger.LogError(ex, "AUDIT_FALLBACK {Operation} {Outcome} {ActorKind} {ActorUserId} {CorrelationId}",
                auditEvent.Operation, auditEvent.Outcome, auditEvent.ActorKind, auditEvent.ActorUserId, auditEvent.CorrelationId);
        }
    }

    /// <summary>
    /// Skriver i en befintlig transaktion. Används när mutation och audit måste lyckas
    /// tillsammans – misslyckas audit ska anroparen låta transaktionen rullas tillbaka.
    /// </summary>
    public static Task WriteAsync(MySqlConnection connection, MySqlTransaction? transaction, AuditEvent e, DateTime nowUtc) =>
        connection.ExecuteAsync(
            """
            INSERT INTO core_audit_event (event_id, occurred_at, actor_kind, actor_user_id, technical_identity, organisation_id,
                operation, resource_type, resource_id, outcome, correlation_id, ip_address, details)
            VALUES (@eventId, @now, @actorKind, @ActorUserId, @TechnicalIdentity, @OrganisationId,
                @Operation, @ResourceType, @ResourceId, @outcome, @CorrelationId, @IpAddress, @details)
            """,
            new
            {
                eventId = Guid.NewGuid(),
                now = nowUtc,
                actorKind = ToDb(e.ActorKind),
                e.ActorUserId,
                e.TechnicalIdentity,
                e.OrganisationId,
                e.Operation,
                e.ResourceType,
                e.ResourceId,
                outcome = e.Outcome.ToString().ToLowerInvariant(),
                e.CorrelationId,
                e.IpAddress,
                details = e.Details is null ? null : JsonSerializer.Serialize(e.Details),
            },
            transaction);

    private static string ToDb(AuditActorKind kind) => kind switch
    {
        AuditActorKind.ServerCli => "server_cli",
        _ => kind.ToString().ToLowerInvariant(),
    };
}

public sealed record AuditQuery(DateTime? Before, string? Operation, Guid? ActorUserId, int Limit);

public sealed class AuditReader
{
    private readonly IDbConnectionFactory _db;

    public AuditReader(IDbConnectionFactory db)
    {
        DapperConfiguration.EnsureConfigured();
        _db = db;
    }

    /// <summary>Senaste händelserna först. Sidstorleken är begränsad och filter är parametriserade.</summary>
    public async Task<IReadOnlyList<AuditRecord>> ListAsync(AuditQuery query, CancellationToken ct)
    {
        var limit = Math.Clamp(query.Limit, 1, 200);
        await using var c = await _db.OpenAsync(ct);
        var rows = await c.QueryAsync<AuditRecord>(
            """
            SELECT a.event_id AS EventId, a.occurred_at AS OccurredAt, a.actor_kind AS ActorKind, a.actor_user_id AS ActorUserId,
                   u.user_name AS ActorUserName, a.technical_identity AS TechnicalIdentity, a.organisation_id AS OrganisationId,
                   a.operation AS Operation, a.resource_type AS ResourceType, a.resource_id AS ResourceId, a.outcome AS Outcome,
                   a.correlation_id AS CorrelationId, a.ip_address AS IpAddress, CAST(a.details AS CHAR) AS Details
            FROM core_audit_event a
            LEFT JOIN core_user u ON u.id = a.actor_user_id
            WHERE (@before IS NULL OR a.occurred_at < @before)
              AND (@operation IS NULL OR a.operation = @operation)
              AND (@actor IS NULL OR a.actor_user_id = @actor)
            ORDER BY a.occurred_at DESC, a.id DESC
            LIMIT @limit
            """,
            new { before = query.Before, operation = query.Operation, actor = query.ActorUserId, limit });
        return rows.ToList();
    }
}

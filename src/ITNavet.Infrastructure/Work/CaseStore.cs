using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using ITNavet.Core.Cases;
using ITNavet.Core.Common;
using ITNavet.Core.Security;
using ITNavet.Infrastructure.Data;
using ITNavet.Infrastructure.Registers;
using ITNavet.Infrastructure.Security;
using Microsoft.Extensions.Options;
using MySqlConnector;

namespace ITNavet.Infrastructure.Work;

public sealed record CaseSummary(
    Guid Id, string CaseNumber, string TypeKey, string Title, string StatusKey, string StatusLabel, bool IsClosed,
    Guid OrganisationId, Guid? OrganisationUnitId, Guid? AssigneeUserId, string? AssigneeName, DateTime CreatedAt, DateTime UpdatedAt);

public sealed record CaseDetail(
    Guid Id, string CaseNumber, string TypeKey, string TypeName, string Title, string? Description, string StatusKey, string StatusLabel,
    bool IsClosed, string? Resolution, Guid OrganisationId, Guid? OrganisationUnitId, string? ModuleId, Guid? AssigneeUserId,
    string? AssigneeName, Guid? AssigneeUnitId, Guid? PersonId, Guid? PlaceId, DateTime CreatedAt, string CreatedBy, DateTime UpdatedAt,
    DateTime? ClosedAt, int Version);

public sealed record CaseHistoryEntry(DateTime OccurredAt, string Actor, string? ActorName, string Action, string? Field, string? OldValue, string? NewValue);

public sealed record NewCase(
    Guid OrganisationId, Guid? OrganisationUnitId, string TypeKey, string Title, string? Description,
    Guid? AssigneeUserId, Guid? AssigneeUnitId, Guid? PersonId, Guid? PlaceId, string? IdempotencyKey);

public sealed record CaseUpdate(string? Title, string? Description, Guid? AssigneeUserId, bool ClearAssignee, Guid? PersonId, Guid? PlaceId);

public sealed record CaseQuery(string? Text, string? Status, bool? Open, Guid? AssigneeUserId, Guid? OrganisationId, string Sort, PageRequest Page);

public sealed record CreatedCase(CaseDetail Case, bool Replayed);

/// <summary>
/// Gemensamma ärenden: lagring, åtkomstfiltrering, numrering, historik och outbox. Processer,
/// checklistor och beslut ägs av respektive modul; Core tillämpar bara typens statusregler.
/// </summary>
public sealed class CaseStore
{
    private static readonly Dictionary<string, string> SortColumns = new(StringComparer.Ordinal)
    {
        ["updated"] = "c.updated_at DESC, c.id",
        ["created"] = "c.created_at DESC, c.id",
        ["number"] = "c.period DESC, c.sequence_number DESC",
        ["title"] = "c.title, c.id",
    };

    private readonly IDbConnectionFactory _db;
    private readonly TimeProvider _time;
    private readonly TimeZoneInfo _zone;

    public CaseStore(IDbConnectionFactory db, TimeProvider time, IOptions<BusinessOptions> business)
    {
        DapperConfiguration.EnsureConfigured();
        _db = db;
        _time = time;
        _zone = TimeZoneInfo.FindSystemTimeZoneById(business.Value.TimeZone);
    }

    // ---- Ärendetyper ----

    public async Task<IReadOnlyList<CaseTypeDefinition>> GetTypesAsync(CancellationToken ct)
    {
        await using var c = await _db.OpenAsync(ct);
        var types = await c.QueryAsync<(string TypeKey, string Prefix, string Name, string? ModuleId, string Read, string Create, string Update, string Initial)>(
            "SELECT type_key, prefix, name, module_id, read_permission, create_permission, update_permission, initial_status FROM core_case_type WHERE is_active = 1");
        var statuses = (await c.QueryAsync<(string TypeKey, string StatusKey, string Label, bool IsClosed, int SortOrder)>(
            "SELECT type_key, status_key, label, is_closed, sort_order FROM core_case_status")).ToLookup(s => s.TypeKey, StringComparer.Ordinal);
        var transitions = (await c.QueryAsync<(string TypeKey, string From, string To, bool Requires)>(
            "SELECT type_key, from_status, to_status, requires_resolution FROM core_case_transition")).ToLookup(t => t.TypeKey, StringComparer.Ordinal);
        return types.Select(t => new CaseTypeDefinition(t.TypeKey, t.Prefix, t.Name, t.ModuleId, t.Read, t.Create, t.Update, t.Initial,
            statuses[t.TypeKey].OrderBy(s => s.SortOrder).Select(s => new CaseStatusDef(s.StatusKey, s.Label, s.IsClosed, s.SortOrder)).ToList(),
            transitions[t.TypeKey].Select(x => new CaseTransitionDef(x.From, x.To, x.Requires)).ToList())).ToList();
    }

    public async Task<CaseTypeDefinition> GetTypeAsync(string typeKey, CancellationToken ct) =>
        (await GetTypesAsync(ct)).FirstOrDefault(t => t.TypeKey == typeKey) ?? throw ValidationException.For("typeKey", "Okänd ärendetyp.");

    // ---- Skapa ----

    /// <summary>
    /// Skapar ett ärende med nästa nummer för månaden. Numret tas med en radlåsning i samma
    /// transaktion som ärendet, så samtidiga anrop får unika nummer. Samma idempotensnyckel från
    /// samma principal ger tillbaka det redan skapade ärendet i stället för ett nytt.
    /// </summary>
    public async Task<CreatedCase> CreateAsync(NewCase input, string actor, CancellationToken ct, DateTimeOffset? now = null)
    {
        var type = await GetTypeAsync(input.TypeKey, ct);
        var title = Guard.Text(input.Title, "title", 300);
        var description = Guard.OptionalText(input.Description, "description", 20000);
        var key = Guard.OptionalText(input.IdempotencyKey, "idempotencyKey", 100);
        var hash = RequestHash(input with { IdempotencyKey = null });

        if (key is not null && await FindByIdempotencyAsync(actor, key, hash, ct) is { } existing)
        {
            return new CreatedCase(existing, true);
        }

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await CreateOnceAsync(input, type, title, description, key, hash, actor, now ?? _time.GetUtcNow(), ct);
            }
            catch (MySqlException ex) when (ex.ErrorCode == MySqlErrorCode.LockDeadlock && attempt < 4)
            {
                // Låskonflikt mellan samtidiga skapanden: försök igen; numret i den avbrutna transaktionen användes aldrig.
                await Task.Delay(10 * attempt, ct);
            }
        }
    }

    private async Task<CreatedCase> CreateOnceAsync(
        NewCase input, CaseTypeDefinition type, string title, string? description, string? key, string hash, string actor, DateTimeOffset at, CancellationToken ct)
    {
        var period = CaseNumbers.Period(at, _zone);
        var id = Guid.NewGuid();
        await using var c = await _db.OpenAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        try
        {
            await ValidateReferencesAsync(c, tx, input);
            var sequence = await AllocateAsync(c, tx, period);
            var number = CaseNumbers.Format(type.Prefix, period, sequence);
            var utc = at.UtcDateTime;
            await c.ExecuteAsync(
                """
                INSERT INTO core_resource (id, resource_type, organisation_id, organisation_unit_id, module_id, created_at)
                VALUES (@id, @TypeKey, @OrganisationId, @OrganisationUnitId, @module, @utc)
                """,
                new { id, input.TypeKey, input.OrganisationId, input.OrganisationUnitId, module = type.ModuleId, utc }, tx);
            await c.ExecuteAsync(
                """
                INSERT INTO core_case (id, organisation_id, organisation_unit_id, module_id, type_key, case_number, period, sequence_number,
                    title, description, status_key, assignee_user_id, assignee_unit_id, person_id, place_id, created_at, created_by,
                    updated_at, updated_by, idempotency_key, request_hash)
                VALUES (@id, @OrganisationId, @OrganisationUnitId, @module, @TypeKey, @number, @period, @sequence, @title, @description,
                    @status, @AssigneeUserId, @AssigneeUnitId, @PersonId, @PlaceId, @utc, @actor, @utc, @actor, @key, @hash)
                """,
                new
                {
                    id, input.OrganisationId, input.OrganisationUnitId, module = type.ModuleId, input.TypeKey, number, period, sequence,
                    title, description, status = type.InitialStatus, input.AssigneeUserId, input.AssigneeUnitId, input.PersonId,
                    input.PlaceId, utc, actor, key, hash,
                }, tx);
            await HistoryAsync(c, tx, id, actor, utc, "created", null, null, number);
            await OutboxAsync(c, tx, "case.created", id, new { caseId = id, caseNumber = number, assignee = input.AssigneeUserId }, utc);
            if (input.AssigneeUserId is not null)
            {
                await OutboxAsync(c, tx, "case.assigned", id, new { caseId = id, caseNumber = number, assignee = input.AssigneeUserId }, utc);
            }

            await tx.CommitAsync(ct);
        }
        catch (MySqlException ex) when (ex.ErrorCode == MySqlErrorCode.DuplicateKeyEntry && key is not null)
        {
            // Samtidig retry med samma nyckel hann först. Transaktionen (inklusive räknaren) rullas tillbaka.
            await tx.RollbackAsync(ct);
            var winner = await FindByIdempotencyAsync(actor, key, hash, ct);
            if (winner is null)
            {
                throw;
            }

            return new CreatedCase(winner, true);
        }

        return new CreatedCase((await GetAsync(id, ct))!, false);
    }

    /// <summary>
    /// Atomär tilldelning av nästa löpnummer för perioden. LAST_INSERT_ID(expr) ger värdet för den
    /// egna anslutningen; raden är låst till commit. Över 99999 avbryts transaktionen.
    /// </summary>
    internal static async Task<int> AllocateAsync(MySqlConnection c, MySqlTransaction tx, string period)
    {
        try
        {
            await c.ExecuteAsync(
                """
                INSERT INTO core_case_sequence (period, last_number) VALUES (@period, LAST_INSERT_ID(1))
                ON DUPLICATE KEY UPDATE last_number = LAST_INSERT_ID(last_number + 1)
                """,
                new { period }, tx);
        }
        catch (MySqlException ex) when (ex.Number == 3819)
        {
            // CHECK (last_number <= 99999) stoppar wrap och kollision; transaktionen rullas tillbaka.
            throw new CaseNumberExhaustedException(period);
        }

        return await c.ExecuteScalarAsync<int>("SELECT LAST_INSERT_ID()", transaction: tx);
    }

    private async Task<CaseDetail?> FindByIdempotencyAsync(string actor, string key, string hash, CancellationToken ct)
    {
        await using var c = await _db.OpenAsync(ct);
        var row = await c.QuerySingleOrDefaultAsync<(Guid Id, string Hash)?>(
            "SELECT id, request_hash FROM core_case WHERE created_by = @actor AND idempotency_key = @key", new { actor, key });
        if (row is null)
        {
            return null;
        }

        if (row.Value.Hash != hash)
        {
            throw new ConflictException("Idempotensnyckeln har redan använts för en annan begäran.");
        }

        return await GetAsync(row.Value.Id, ct);
    }

    private static string RequestHash(NewCase input) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(input))));

    private static async Task ValidateReferencesAsync(MySqlConnection c, MySqlTransaction tx, NewCase input)
    {
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM core_organisation WHERE id = @OrganisationId AND is_active = 1", input, tx) == 0)
        {
            throw ValidationException.For("organisationId", "Organisationen finns inte eller är inaktiv.");
        }

        if (input.OrganisationUnitId is not null && await c.ExecuteScalarAsync<int>(
                "SELECT COUNT(*) FROM core_organisation_unit WHERE id = @OrganisationUnitId AND organisation_id = @OrganisationId", input, tx) == 0)
        {
            throw ValidationException.For("organisationUnitId", "Enheten finns inte i organisationen.");
        }

        if (input.AssigneeUserId is not null && await c.ExecuteScalarAsync<int>(
                "SELECT COUNT(*) FROM core_user WHERE id = @AssigneeUserId AND is_active = 1", input, tx) == 0)
        {
            throw ValidationException.For("assigneeUserId", "Kontot finns inte.");
        }
    }

    // ---- Läsa ----

    private const string DetailSql =
        """
        SELECT c.id AS Id, c.case_number AS CaseNumber, c.type_key AS TypeKey, t.name AS TypeName, c.title AS Title, c.description AS Description,
               c.status_key AS StatusKey, s.label AS StatusLabel, s.is_closed AS IsClosed, c.resolution AS Resolution,
               c.organisation_id AS OrganisationId, c.organisation_unit_id AS OrganisationUnitId, c.module_id AS ModuleId,
               c.assignee_user_id AS AssigneeUserId, u.display_name AS AssigneeName, c.assignee_unit_id AS AssigneeUnitId,
               c.person_id AS PersonId, c.place_id AS PlaceId, c.created_at AS CreatedAt, c.created_by AS CreatedBy,
               c.updated_at AS UpdatedAt, c.closed_at AS ClosedAt, c.version AS Version
        FROM core_case c
        JOIN core_case_type t ON t.type_key = c.type_key
        JOIN core_case_status s ON s.type_key = c.type_key AND s.status_key = c.status_key
        LEFT JOIN core_user u ON u.id = c.assignee_user_id
        """;

    public async Task<CaseDetail?> GetAsync(Guid id, CancellationToken ct)
    {
        await using var c = await _db.OpenAsync(ct);
        return await c.QuerySingleOrDefaultAsync<CaseDetail>($"{DetailSql} WHERE c.id = @id", new { id });
    }

    public static ResourceContext Context(CaseDetail c) => new(c.OrganisationId, c.OrganisationUnitId, null, c.ModuleId, c.Id);

    public static AccessColumns AccessColumns { get; } = new("c.organisation_id", "c.organisation_unit_id", "c.module_id", "c.id");

    /// <summary>
    /// Listar ärenden som principalen får läsa. Varje ärendetyp kan ha egen läsrättighet; filtret
    /// byggs per typ och läggs före COUNT, sortering och paginering.
    /// </summary>
    public async Task<PageResult<CaseSummary>> SearchAsync(
        IReadOnlyDictionary<string, IReadOnlyList<MatchingGrant>> readGrantsByType, CaseQuery query, CancellationToken ct)
    {
        var p = new DynamicParameters();
        var filter = BuildAccessFilter(readGrantsByType, p);
        var where = new List<string> { filter };
        if (!string.IsNullOrWhiteSpace(query.Text))
        {
            var text = query.Text.Trim();
            where.Add("(c.title LIKE @q OR c.case_number = @exact)");
            p.Add("q", "%" + PersonStore.EscapeLike(text[..Math.Min(text.Length, 100)]) + "%");
            p.Add("exact", text.ToUpperInvariant());
        }

        if (!string.IsNullOrWhiteSpace(query.Status))
        {
            where.Add("c.status_key = @status");
            p.Add("status", query.Status);
        }

        if (query.Open is { } open)
        {
            where.Add(open ? "s.is_closed = 0" : "s.is_closed = 1");
        }

        if (query.AssigneeUserId is { } assignee)
        {
            where.Add("c.assignee_user_id = @assignee");
            p.Add("assignee", assignee);
        }

        if (query.OrganisationId is { } org)
        {
            where.Add("c.organisation_id = @org");
            p.Add("org", org);
        }

        var order = SortColumns.TryGetValue(query.Sort, out var o) ? o : throw ValidationException.For("sort", "Ogiltig sortering.");
        p.Add("limit", query.Page.PageSize);
        p.Add("offset", query.Page.Offset);
        var sqlWhere = string.Join(" AND ", where);
        const string from = "FROM core_case c JOIN core_case_status s ON s.type_key = c.type_key AND s.status_key = c.status_key LEFT JOIN core_user u ON u.id = c.assignee_user_id";
        await using var c = await _db.OpenAsync(ct);
        var total = await c.ExecuteScalarAsync<int>($"SELECT COUNT(*) {from} WHERE {sqlWhere}", p);
        var items = (await c.QueryAsync<CaseSummary>(
            $"""
            SELECT c.id AS Id, c.case_number AS CaseNumber, c.type_key AS TypeKey, c.title AS Title, c.status_key AS StatusKey,
                   s.label AS StatusLabel, s.is_closed AS IsClosed, c.organisation_id AS OrganisationId, c.organisation_unit_id AS OrganisationUnitId,
                   c.assignee_user_id AS AssigneeUserId, u.display_name AS AssigneeName, c.created_at AS CreatedAt, c.updated_at AS UpdatedAt
            {from} WHERE {sqlWhere} ORDER BY {order} LIMIT @limit OFFSET @offset
            """, p)).ToList();
        return new PageResult<CaseSummary>(items, total, query.Page.Page, query.Page.PageSize);
    }

    internal static string BuildAccessFilter(IReadOnlyDictionary<string, IReadOnlyList<MatchingGrant>> readGrantsByType, DynamicParameters p)
    {
        var parts = new List<string>();
        var i = 0;
        foreach (var (typeKey, grants) in readGrantsByType)
        {
            var typeParam = $"ct{i}";
            p.Add(typeParam, typeKey);
            parts.Add($"(c.type_key = @{typeParam} AND {AccessSqlFilter.Build(grants, AccessColumns, p, $"cf{i}_")})");
            i++;
        }

        return parts.Count == 0 ? "1=0" : $"({string.Join(" OR ", parts)})";
    }

    public async Task<IReadOnlyList<CaseHistoryEntry>> GetHistoryAsync(Guid caseId, CancellationToken ct)
    {
        await using var c = await _db.OpenAsync(ct);
        return (await c.QueryAsync<CaseHistoryEntry>(
            """
            SELECT h.occurred_at AS OccurredAt, h.actor AS Actor, u.display_name AS ActorName, h.action AS Action, h.field AS Field,
                   h.old_value AS OldValue, h.new_value AS NewValue
            FROM core_case_history h LEFT JOIN core_user u ON CONCAT('user:', u.id) = h.actor
            WHERE h.case_id = @caseId ORDER BY h.occurred_at, h.id
            """, new { caseId })).ToList();
    }

    // ---- Ändra ----

    public async Task<CaseDetail> UpdateAsync(Guid id, int version, CaseUpdate update, string actor, CancellationToken ct)
    {
        var current = await GetAsync(id, ct) ?? throw new NotFoundException();
        if (current.Version != version)
        {
            throw new ConcurrencyException();
        }

        var title = update.Title is null ? current.Title : Guard.Text(update.Title, "title", 300);
        var description = update.Description is null ? current.Description : Guard.OptionalText(update.Description, "description", 20000);
        var assignee = update.ClearAssignee ? null : update.AssigneeUserId ?? current.AssigneeUserId;
        var person = update.PersonId ?? current.PersonId;
        var place = update.PlaceId ?? current.PlaceId;
        var now = _time.GetUtcNow().UtcDateTime;

        await using var c = await _db.OpenAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        if (assignee is not null && assignee != current.AssigneeUserId &&
            await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM core_user WHERE id = @assignee AND is_active = 1", new { assignee }, tx) == 0)
        {
            throw ValidationException.For("assigneeUserId", "Kontot finns inte.");
        }

        var rows = await c.ExecuteAsync(
            """
            UPDATE core_case SET title = @title, description = @description, assignee_user_id = @assignee, person_id = @person,
                place_id = @place, updated_at = @now, updated_by = @actor, version = version + 1
            WHERE id = @id AND version = @version
            """,
            new { id, version, title, description, assignee, person, place, now, actor }, tx);
        if (rows == 0)
        {
            throw new ConcurrencyException();
        }

        if (title != current.Title)
        {
            await HistoryAsync(c, tx, id, actor, now, "updated", "title", current.Title, title);
        }

        if (description != current.Description)
        {
            await HistoryAsync(c, tx, id, actor, now, "updated", "description", null, null);
        }

        if (assignee != current.AssigneeUserId)
        {
            await HistoryAsync(c, tx, id, actor, now, "assigned", "assignee", current.AssigneeUserId?.ToString(), assignee?.ToString());
            if (assignee is not null)
            {
                await OutboxAsync(c, tx, "case.assigned", id, new { caseId = id, caseNumber = current.CaseNumber, assignee }, now);
            }
        }

        await tx.CommitAsync(ct);
        return (await GetAsync(id, ct))!;
    }

    public async Task<CaseDetail> ChangeStatusAsync(Guid id, int version, string toStatus, string? resolution, string actor, CancellationToken ct)
    {
        var current = await GetAsync(id, ct) ?? throw new NotFoundException();
        if (current.Version != version)
        {
            throw new ConcurrencyException();
        }

        var type = await GetTypeAsync(current.TypeKey, ct);
        type.ValidateTransition(current.StatusKey, toStatus, resolution);
        var closing = type.Statuses.First(s => s.StatusKey == toStatus).IsClosed;
        resolution = Guard.OptionalText(resolution, "resolution", 5000);
        var now = _time.GetUtcNow().UtcDateTime;

        await using var c = await _db.OpenAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        var rows = await c.ExecuteAsync(
            """
            UPDATE core_case SET status_key = @toStatus, resolution = CASE WHEN @closing THEN @resolution ELSE resolution END,
                closed_at = CASE WHEN @closing THEN @now ELSE NULL END, updated_at = @now, updated_by = @actor, version = version + 1
            WHERE id = @id AND version = @version
            """,
            new { id, version, toStatus, closing, resolution, now, actor }, tx);
        if (rows == 0)
        {
            throw new ConcurrencyException();
        }

        await HistoryAsync(c, tx, id, actor, now, "status_changed", "status", current.StatusKey, toStatus);
        await OutboxAsync(c, tx, "case.status_changed", id,
            new { caseId = id, caseNumber = current.CaseNumber, from = current.StatusKey, to = toStatus, assignee = current.AssigneeUserId }, now);
        await tx.CommitAsync(ct);
        return (await GetAsync(id, ct))!;
    }

    private static Task HistoryAsync(MySqlConnection c, MySqlTransaction tx, Guid caseId, string actor, DateTime at, string action, string? field, string? oldValue, string? newValue) =>
        c.ExecuteAsync(
            "INSERT INTO core_case_history (case_id, occurred_at, actor, action, field, old_value, new_value) VALUES (@caseId, @at, @actor, @action, @field, @oldValue, @newValue)",
            new { caseId, at, actor, action, field, oldValue = Truncate(oldValue), newValue = Truncate(newValue) }, tx);

    internal static Task OutboxAsync(MySqlConnection c, MySqlTransaction tx, string eventType, Guid? resourceId, object payload, DateTime at) =>
        c.ExecuteAsync(
            "INSERT INTO core_outbox (event_id, event_type, resource_id, payload, created_at) VALUES (@eventId, @eventType, @resourceId, @payload, @at)",
            new { eventId = Guid.NewGuid(), eventType, resourceId, payload = JsonSerializer.Serialize(payload), at }, tx);

    private static string? Truncate(string? v) => v is null || v.Length <= 1000 ? v : v[..1000];
}

using Dapper;
using ITNavet.Core.Audit;
using ITNavet.Core.Common;
using ITNavet.Core.Security;
using ITNavet.Infrastructure.Audit;
using ITNavet.Infrastructure.Data;
using ITNavet.Infrastructure.Security;

namespace ITNavet.Infrastructure.Registers;

public sealed record Organisation(
    Guid Id, string Name, string Kind, Guid? ParentId, string? OrganisationNumber, bool IsActive, int Version, DateTime UpdatedAt);

public sealed record OrganisationUnit(
    Guid Id, Guid OrganisationId, Guid? ParentId, string Name, string? Code, string Path, bool IsActive, int Version);

public sealed record Place(Guid Id, Guid? ParentId, string Kind, string Name, Guid? OrganisationId, bool IsActive, int Version);

/// <summary>En rättighet vars räckvidd påverkas av en flytt i enhetshierarkin.</summary>
public sealed record InheritanceImpact(string Change, string Source, string Principal, string Role, string Scope);

/// <summary>
/// Organisationer, bolag, enheter och platser. Organisatorisk hemvist och beviljad åtkomst är
/// skilda uppgifter: inget här ger åtkomst, men enhetshierarkin styr arv för avgränsningar med
/// underenheter. Därför journalförs alla ändringar i audit i samma transaktion.
/// </summary>
public sealed class OrganisationStore
{
    private readonly IDbConnectionFactory _db;
    private readonly TimeProvider _time;

    public OrganisationStore(IDbConnectionFactory db, TimeProvider time)
    {
        DapperConfiguration.EnsureConfigured();
        _db = db;
        _time = time;
    }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    private const string OrgColumns =
        "id AS Id, name AS Name, kind AS Kind, parent_id AS ParentId, organisation_number AS OrganisationNumber, is_active AS IsActive, version AS Version, updated_at AS UpdatedAt";

    public async Task<IReadOnlyList<Organisation>> ListAsync(IReadOnlyList<MatchingGrant> readGrants, CancellationToken ct)
    {
        var p = new DynamicParameters();
        var filter = AccessSqlFilter.Build(readGrants, new AccessColumns("o.id"), p);
        await using var c = await _db.OpenAsync(ct);
        return (await c.QueryAsync<Organisation>(
            $"SELECT o.id AS Id, o.name AS Name, o.kind AS Kind, o.parent_id AS ParentId, o.organisation_number AS OrganisationNumber, o.is_active AS IsActive, o.version AS Version, o.updated_at AS UpdatedAt FROM core_organisation o WHERE {filter} ORDER BY o.kind DESC, o.name", p)).ToList();
    }

    public async Task<Organisation?> GetAsync(Guid id, CancellationToken ct)
    {
        await using var c = await _db.OpenAsync(ct);
        return await c.QuerySingleOrDefaultAsync<Organisation>($"SELECT {OrgColumns} FROM core_organisation WHERE id = @id", new { id });
    }

    /// <summary>
    /// En installation har en kommun. Bolag ligger under kommunen men får därigenom ingen
    /// gemensam åtkomst – varje bolag är en egen dataavgränsning.
    /// </summary>
    public async Task<Organisation> CreateAsync(string name, string kind, string? organisationNumber, AuditActor actor, CancellationToken ct)
    {
        name = Guard.Text(name, "name", 200);
        if (kind is not ("municipality" or "company"))
        {
            throw ValidationException.For("kind", "Ange municipality eller company.");
        }

        organisationNumber = Guard.OptionalText(organisationNumber, "organisationNumber", 20);
        await using var c = await _db.OpenAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        var municipality = await c.ExecuteScalarAsync<Guid?>(
            "SELECT id FROM core_organisation WHERE kind = 'municipality' FOR UPDATE", transaction: tx);
        if (kind == "municipality" && municipality is not null)
        {
            throw new ConflictException("Installationen har redan en kommun.");
        }

        if (kind == "company" && municipality is null)
        {
            throw new ConflictException("Skapa kommunen innan bolag läggs till.");
        }

        var id = Guid.NewGuid();
        var now = Now;
        try
        {
            await c.ExecuteAsync(
                """
                INSERT INTO core_organisation (id, name, kind, parent_id, organisation_number, created_at, updated_at)
                VALUES (@id, @name, @kind, @parent, @organisationNumber, @now, @now)
                """,
                new { id, name, kind, parent = kind == "company" ? municipality : null, organisationNumber, now }, tx);
        }
        catch (MySqlConnector.MySqlException ex) when (ex.ErrorCode == MySqlConnector.MySqlErrorCode.DuplicateKeyEntry)
        {
            throw ValidationException.For("name", "Det finns redan en organisation med det namnet.");
        }

        await MySqlAuditWriter.WriteAsync(c, tx, actor.Event(AccessAuditOperations.OrganisationChanged, "core.organisation", id.ToString(),
            new Dictionary<string, string?> { ["action"] = "created", ["name"] = name, ["kind"] = kind }, id), now);
        await tx.CommitAsync(ct);
        return (await GetAsync(id, ct))!;
    }

    public async Task<Organisation> UpdateAsync(Guid id, int version, string name, string? organisationNumber, bool isActive, AuditActor actor, CancellationToken ct)
    {
        name = Guard.Text(name, "name", 200);
        organisationNumber = Guard.OptionalText(organisationNumber, "organisationNumber", 20);
        var now = Now;
        await using var c = await _db.OpenAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        var rows = await c.ExecuteAsync(
            """
            UPDATE core_organisation SET name = @name, organisation_number = @organisationNumber, is_active = @isActive,
                deactivated_at = CASE WHEN @isActive THEN NULL ELSE COALESCE(deactivated_at, @now) END,
                updated_at = @now, version = version + 1
            WHERE id = @id AND version = @version
            """,
            new { id, version, name, organisationNumber, isActive, now }, tx);
        await EnsureUpdatedAsync(c, tx, rows, "core_organisation", id);
        await MySqlAuditWriter.WriteAsync(c, tx, actor.Event(AccessAuditOperations.OrganisationChanged, "core.organisation", id.ToString(),
            new Dictionary<string, string?> { ["action"] = "updated", ["name"] = name, ["active"] = isActive ? "true" : "false" }, id), now);
        await tx.CommitAsync(ct);
        return (await GetAsync(id, ct))!;
    }

    private const string UnitColumns =
        "u.id AS Id, u.organisation_id AS OrganisationId, u.parent_id AS ParentId, u.name AS Name, u.code AS Code, u.path AS Path, u.is_active AS IsActive, u.version AS Version";

    public async Task<IReadOnlyList<OrganisationUnit>> ListUnitsAsync(Guid organisationId, CancellationToken ct)
    {
        await using var c = await _db.OpenAsync(ct);
        return (await c.QueryAsync<OrganisationUnit>(
            $"SELECT {UnitColumns} FROM core_organisation_unit u WHERE u.organisation_id = @organisationId ORDER BY u.path", new { organisationId })).ToList();
    }

    public async Task<OrganisationUnit?> GetUnitAsync(Guid id, CancellationToken ct)
    {
        await using var c = await _db.OpenAsync(ct);
        return await c.QuerySingleOrDefaultAsync<OrganisationUnit>($"SELECT {UnitColumns} FROM core_organisation_unit u WHERE u.id = @id", new { id });
    }

    public async Task<UnitInfo?> GetUnitInfoAsync(Guid id, CancellationToken ct)
    {
        var unit = await GetUnitAsync(id, ct);
        return unit is null ? null : new UnitInfo(unit.Id, unit.OrganisationId, MySqlGrantSource.ParsePath(unit.Path));
    }

    public async Task<OrganisationUnit> CreateUnitAsync(Guid organisationId, Guid? parentId, string name, string? code, AuditActor actor, CancellationToken ct)
    {
        name = Guard.Text(name, "name", 200);
        code = Guard.OptionalText(code, "code", 50);
        var id = Guid.NewGuid();
        var now = Now;
        await using var c = await _db.OpenAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM core_organisation WHERE id = @organisationId", new { organisationId }, tx) == 0)
        {
            throw ValidationException.For("organisationId", "Organisationen finns inte.");
        }

        var path = $"/{id:D}/";
        if (parentId is not null)
        {
            var parent = await c.QuerySingleOrDefaultAsync<(Guid OrganisationId, string Path)>(
                "SELECT organisation_id, path FROM core_organisation_unit WHERE id = @parentId", new { parentId }, tx);
            if (parent.Path is null || parent.OrganisationId != organisationId)
            {
                throw ValidationException.For("parentId", "Överordnad enhet måste finnas i samma organisation.");
            }

            path = parent.Path + $"{id:D}/";
        }

        await c.ExecuteAsync(
            """
            INSERT INTO core_organisation_unit (id, organisation_id, parent_id, name, code, path, created_at, updated_at)
            VALUES (@id, @organisationId, @parentId, @name, @code, @path, @now, @now)
            """,
            new { id, organisationId, parentId, name, code, path, now }, tx);
        await MySqlAuditWriter.WriteAsync(c, tx, actor.Event(AccessAuditOperations.UnitChanged, "core.organisation_unit", id.ToString(),
            new Dictionary<string, string?> { ["action"] = "created", ["name"] = name, ["parent"] = parentId?.ToString() }, organisationId), now);
        await tx.CommitAsync(ct);
        return (await GetUnitAsync(id, ct))!;
    }

    public async Task<OrganisationUnit> UpdateUnitAsync(Guid id, int version, string name, string? code, bool isActive, AuditActor actor, CancellationToken ct)
    {
        name = Guard.Text(name, "name", 200);
        code = Guard.OptionalText(code, "code", 50);
        var now = Now;
        await using var c = await _db.OpenAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        var rows = await c.ExecuteAsync(
            "UPDATE core_organisation_unit SET name = @name, code = @code, is_active = @isActive, updated_at = @now, version = version + 1 WHERE id = @id AND version = @version",
            new { id, version, name, code, isActive, now }, tx);
        await EnsureUpdatedAsync(c, tx, rows, "core_organisation_unit", id);
        await MySqlAuditWriter.WriteAsync(c, tx, actor.Event(AccessAuditOperations.UnitChanged, "core.organisation_unit", id.ToString(),
            new Dictionary<string, string?> { ["action"] = "updated", ["name"] = name, ["active"] = isActive ? "true" : "false" }), now);
        await tx.CommitAsync(ct);
        return (await GetUnitAsync(id, ct))!;
    }

    /// <summary>
    /// Flyttar en enhet inom samma organisation. Returnerar de rättigheter vars räckvidd ändras.
    /// Med <paramref name="apply"/> = false görs bara förhandsvisningen. En enhet kan aldrig flyttas
    /// till en annan organisation – det skulle kunna föra in ett bolags data under kommunens arv.
    /// </summary>
    public async Task<IReadOnlyList<InheritanceImpact>> MoveUnitAsync(Guid id, int version, Guid? newParentId, bool apply, AuditActor actor, CancellationToken ct)
    {
        await using var c = await _db.OpenAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        var unit = await c.QuerySingleOrDefaultAsync<OrganisationUnit>(
            $"SELECT {UnitColumns} FROM core_organisation_unit u WHERE u.id = @id FOR UPDATE", new { id }, tx) ?? throw new NotFoundException();
        if (unit.Version != version)
        {
            throw new ConcurrencyException();
        }

        var newPath = $"/{id:D}/";
        if (newParentId is not null)
        {
            var parent = await c.QuerySingleOrDefaultAsync<OrganisationUnit>(
                $"SELECT {UnitColumns} FROM core_organisation_unit u WHERE u.id = @newParentId", new { newParentId }, tx)
                ?? throw ValidationException.For("parentId", "Överordnad enhet finns inte.");
            if (parent.OrganisationId != unit.OrganisationId)
            {
                throw ValidationException.For("parentId", "En enhet kan inte flyttas till en annan organisation.");
            }

            if (parent.Path.StartsWith(unit.Path, StringComparison.Ordinal))
            {
                throw ValidationException.For("parentId", "En enhet kan inte placeras under sig själv.");
            }

            newPath = parent.Path + $"{id:D}/";
        }

        var oldAncestors = MySqlGrantSource.ParsePath(unit.Path).Where(a => a != id).ToHashSet();
        var newAncestors = MySqlGrantSource.ParsePath(newPath).Where(a => a != id).ToHashSet();
        var lost = oldAncestors.Except(newAncestors).Select(a => a.ToString("D")).ToList();
        var gained = newAncestors.Except(oldAncestors).Select(a => a.ToString("D")).ToList();
        var impacts = new List<InheritanceImpact>();
        impacts.AddRange(await ImpactsAsync(c, tx, lost, "upphör för enheten och dess underenheter"));
        impacts.AddRange(await ImpactsAsync(c, tx, gained, "börjar gälla för enheten och dess underenheter"));

        if (!apply)
        {
            await tx.RollbackAsync(ct);
            return impacts;
        }

        var now = Now;
        await c.ExecuteAsync(
            """
            UPDATE core_organisation_unit SET path = CONCAT(@newPath, SUBSTRING(path, CHAR_LENGTH(@oldPath) + 1)), updated_at = @now
            WHERE path LIKE CONCAT(@oldPath, '%')
            """,
            new { newPath, oldPath = unit.Path, now }, tx);
        await c.ExecuteAsync(
            "UPDATE core_organisation_unit SET parent_id = @newParentId, version = version + 1 WHERE id = @id",
            new { newParentId, id }, tx);
        await MySqlAuditWriter.WriteAsync(c, tx, actor.Event(AccessAuditOperations.UnitMoved, "core.organisation_unit", id.ToString(),
            new Dictionary<string, string?>
            {
                ["from"] = unit.ParentId?.ToString(),
                ["to"] = newParentId?.ToString(),
                ["affected_rights"] = impacts.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
            }, unit.OrganisationId), now);
        await tx.CommitAsync(ct);
        return impacts;
    }

    private static async Task<IEnumerable<InheritanceImpact>> ImpactsAsync(
        MySqlConnector.MySqlConnection c, MySqlConnector.MySqlTransaction tx, IReadOnlyList<string> unitIds, string change)
    {
        if (unitIds.Count == 0)
        {
            return [];
        }

        var rows = await c.QueryAsync<(string Source, string Principal, string Role, string ScopeId)>(
            """
            SELECT 'tilldelning', usr.user_name, r.name, a.scope_id FROM core_role_assignment a
              JOIN core_user usr ON usr.id = a.user_id JOIN core_role r ON r.id = a.role_id
             WHERE a.scope_type = 'organisation_unit' AND a.include_descendants = 1 AND a.scope_id IN @unitIds
            UNION ALL
            SELECT 'rättighet', COALESCE(usr.user_name, s.name, r.name), g.permission_key, g.scope_id FROM core_permission_grant g
              LEFT JOIN core_user usr ON usr.id = g.user_id LEFT JOIN core_service_identity s ON s.id = g.service_identity_id
              LEFT JOIN core_role r ON r.id = g.role_id
             WHERE g.scope_type = 'organisation_unit' AND g.include_descendants = 1 AND g.scope_id IN @unitIds
            UNION ALL
            SELECT 'gruppmappning', m.group_id, r.name, m.scope_id FROM core_group_mapping m JOIN core_role r ON r.id = m.role_id
             WHERE m.scope_type = 'organisation_unit' AND m.include_descendants = 1 AND m.scope_id IN @unitIds
            UNION ALL
            SELECT 'delegering', usr.user_name, d.permission_key, d.scope_id FROM core_delegation d JOIN core_user usr ON usr.id = d.user_id
             WHERE d.scope_type = 'organisation_unit' AND d.include_descendants = 1 AND d.scope_id IN @unitIds
            """,
            new { unitIds }, tx);
        return rows.Select(r => new InheritanceImpact(change, r.Source, r.Principal, r.Role, $"enhet {r.ScopeId} inkl. underenheter"));
    }

    private const string PlaceColumns =
        "p.id AS Id, p.parent_id AS ParentId, p.kind AS Kind, p.name AS Name, p.organisation_id AS OrganisationId, p.is_active AS IsActive, p.version AS Version";

    /// <summary>Platser utan ägande organisation är gemensamma och kräver läsrätt i Global-scope.</summary>
    public async Task<IReadOnlyList<Place>> ListPlacesAsync(IReadOnlyList<MatchingGrant> readGrants, Guid? parentId, CancellationToken ct)
    {
        var p = new DynamicParameters();
        var filter = AccessSqlFilter.Build(readGrants, new AccessColumns("COALESCE(p.organisation_id, '')"), p);
        p.Add("parentId", parentId);
        await using var c = await _db.OpenAsync(ct);
        return (await c.QueryAsync<Place>(
            $"SELECT {PlaceColumns} FROM core_place p WHERE {filter} AND (p.parent_id <=> @parentId) ORDER BY p.name LIMIT 500", p)).ToList();
    }

    public async Task<Place?> GetPlaceAsync(Guid id, CancellationToken ct)
    {
        await using var c = await _db.OpenAsync(ct);
        return await c.QuerySingleOrDefaultAsync<Place>($"SELECT {PlaceColumns} FROM core_place p WHERE p.id = @id", new { id });
    }

    private static readonly Dictionary<string, string?> AllowedParentKind = new(StringComparer.Ordinal)
    {
        ["address"] = null,
        ["building"] = "address",
        ["floor"] = "building",
        ["room"] = "floor",
    };

    public async Task<Place> CreatePlaceAsync(Guid? parentId, string kind, string name, Guid? organisationId, CancellationToken ct)
    {
        name = Guard.Text(name, "name", 200);
        if (!AllowedParentKind.TryGetValue(kind, out var expectedParent))
        {
            throw ValidationException.For("kind", "Ange address, building, floor eller room.");
        }

        await using var c = await _db.OpenAsync(ct);
        if (expectedParent is null != parentId is null)
        {
            throw ValidationException.For("parentId", expectedParent is null ? "En adress har ingen överordnad plats." : $"Platstypen kräver en överordnad {expectedParent}.");
        }

        if (parentId is not null)
        {
            var parentKind = await c.ExecuteScalarAsync<string?>("SELECT kind FROM core_place WHERE id = @parentId", new { parentId });
            if (parentKind != expectedParent)
            {
                throw ValidationException.For("parentId", $"Överordnad plats måste vara av typen {expectedParent}.");
            }
        }

        var id = Guid.NewGuid();
        var now = Now;
        await c.ExecuteAsync(
            "INSERT INTO core_place (id, parent_id, kind, name, organisation_id, created_at, updated_at) VALUES (@id, @parentId, @kind, @name, @organisationId, @now, @now)",
            new { id, parentId, kind, name, organisationId, now });
        return (await GetPlaceAsync(id, ct))!;
    }

    public async Task<Place> UpdatePlaceAsync(Guid id, int version, string name, bool isActive, CancellationToken ct)
    {
        name = Guard.Text(name, "name", 200);
        await using var c = await _db.OpenAsync(ct);
        var rows = await c.ExecuteAsync(
            "UPDATE core_place SET name = @name, is_active = @isActive, updated_at = @now, version = version + 1 WHERE id = @id AND version = @version",
            new { id, version, name, isActive, now = Now });
        await EnsureUpdatedAsync(c, null, rows, "core_place", id);
        return (await GetPlaceAsync(id, ct))!;
    }

    internal static async Task EnsureUpdatedAsync(MySqlConnector.MySqlConnection c, MySqlConnector.MySqlTransaction? tx, int rows, string table, Guid id)
    {
        if (rows > 0)
        {
            return;
        }

        var exists = await c.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM {table} WHERE id = @id", new { id }, tx);
        throw exists == 0 ? new NotFoundException() : new ConcurrencyException();
    }
}

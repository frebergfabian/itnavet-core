using Dapper;
using ITNavet.Core.Audit;
using ITNavet.Core.Common;
using ITNavet.Core.Security;
using ITNavet.Infrastructure.Audit;
using ITNavet.Infrastructure.Data;
using ITNavet.Infrastructure.Registers;
using ITNavet.Infrastructure.Security;
using MySqlConnector;

namespace ITNavet.Infrastructure.Access;

public sealed record ScopeDto(string Type, string? Id, bool IncludeDescendants)
{
    public Scope ToScope()
    {
        var type = Type switch
        {
            "global" => ScopeType.Global,
            "organisation" => ScopeType.Organisation,
            "organisation_unit" => ScopeType.OrganisationUnit,
            "module" => ScopeType.Module,
            "resource" => ScopeType.Resource,
            _ => throw ValidationException.For("scope.type", "Okänd avgränsning."),
        };
        if (type == ScopeType.Global)
        {
            return Scope.Global;
        }

        var id = Id?.Trim();
        if (string.IsNullOrEmpty(id) || id.Length > 150)
        {
            throw ValidationException.For("scope.id", "Avgränsningen kräver ett ID.");
        }

        if (type is ScopeType.Organisation or ScopeType.OrganisationUnit or ScopeType.Resource)
        {
            id = Guid.TryParse(id, out var g) ? g.ToString("D") : throw ValidationException.For("scope.id", "Ogiltigt ID.");
        }

        return new Scope(type, id, type == ScopeType.OrganisationUnit && IncludeDescendants);
    }

    public static ScopeDto From(Scope s) => new(MySqlGrantSource.ToDb(s.Type), s.Id, s.IncludeDescendants);
}

public sealed record PermissionInfo(string PermissionKey, string OwnerComponent, string Description, bool IsProtected);

public sealed record RoleInfo(Guid Id, string RoleKey, string Name, string Description, bool IsSystem, bool IsProtected, bool IsDanger, int Version);

public sealed record RoleGrantInfo(Guid Id, string PermissionKey, string Effect, ScopeDto Scope);

public sealed record RolePermissionInput(string PermissionKey, string Effect, ScopeDto Scope);

public sealed record RoleChangePreview(IReadOnlyList<RoleGrantInfo> Added, IReadOnlyList<RoleGrantInfo> Removed, int AffectedUsers);

public sealed record AssignmentInfo(Guid Id, Guid RoleId, string RoleKey, string RoleName, Guid UserId, string UserName, ScopeDto Scope, DateTime? ExpiresAt);

public sealed record DirectGrantInfo(Guid Id, string PermissionKey, string Effect, ScopeDto Scope, Guid? UserId, Guid? ServiceIdentityId);

public sealed record DelegationInfo(Guid Id, Guid UserId, string UserName, string PermissionKey, ScopeDto Scope);

public sealed record GroupMappingInfo(Guid Id, string Issuer, string GroupId, string Description, Guid RoleId, string RoleName, ScopeDto Scope);

public sealed record UserSummary(Guid Id, string UserName, string DisplayName, string AccountKind, bool IsActive, bool TwoFactorEnabled, Guid? PersonId);

public sealed record MatrixCell(string RoleKey, string Effect, ScopeDto Scope);

public sealed record MatrixRow(string PermissionKey, string Description, bool IsProtected, IReadOnlyList<MatrixCell> Cells);

public sealed record Matrix(IReadOnlyList<RoleInfo> Roles, IReadOnlyList<MatrixRow> Rows);

public sealed record EffectivePermission(string PermissionKey, bool AllowedGlobally, bool AllowedInSomeScope, IReadOnlyList<string> Explanation);

public sealed record AssignmentPreview(string? Refusal, IReadOnlyList<string> Permissions, ScopeDto Scope, bool RequiresReauthentication);

/// <summary>Den som gör en administrativ ändring, med om hen nyligen bekräftat med lösenord och engångskod.</summary>
public sealed record AdminActor(Guid UserId, bool RecentlyReauthenticated, AuditActor Audit);

/// <summary>
/// Administration av roller, tilldelningar, direkta rättigheter, delegeringar och
/// gruppmappningar. Varje ändring prövas mot <see cref="AssignmentPolicy"/> och skrivs till
/// audit i samma transaktion. Nekade försök auditloggas också.
/// </summary>
public sealed class AccessAdministration
{
    private readonly IDbConnectionFactory _db;
    private readonly IAccessEvaluator _evaluator;
    private readonly IGrantSource _grants;
    private readonly OrganisationStore _organisations;
    private readonly IAuditWriter _audit;
    private readonly TimeProvider _time;

    public AccessAdministration(
        IDbConnectionFactory db, IAccessEvaluator evaluator, IGrantSource grants, OrganisationStore organisations, IAuditWriter audit, TimeProvider time)
    {
        DapperConfiguration.EnsureConfigured();
        _db = db;
        _evaluator = evaluator;
        _grants = grants;
        _organisations = organisations;
        _audit = audit;
        _time = time;
    }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    // ---- Katalog ----

    public async Task<IReadOnlyList<PermissionInfo>> ListPermissionsAsync(CancellationToken ct)
    {
        await using var c = await _db.OpenAsync(ct);
        return (await c.QueryAsync<PermissionInfo>(
            "SELECT permission_key AS PermissionKey, owner_component AS OwnerComponent, description AS Description, is_protected AS IsProtected FROM core_permission ORDER BY permission_key")).ToList();
    }

    private const string RoleColumns =
        "id AS Id, role_key AS RoleKey, name AS Name, description AS Description, is_system AS IsSystem, is_protected AS IsProtected, is_danger AS IsDanger, version AS Version";

    public async Task<IReadOnlyList<RoleInfo>> ListRolesAsync(CancellationToken ct)
    {
        await using var c = await _db.OpenAsync(ct);
        return (await c.QueryAsync<RoleInfo>($"SELECT {RoleColumns} FROM core_role ORDER BY is_danger DESC, is_system DESC, name")).ToList();
    }

    public async Task<RoleInfo?> GetRoleAsync(Guid id, CancellationToken ct)
    {
        await using var c = await _db.OpenAsync(ct);
        return await c.QuerySingleOrDefaultAsync<RoleInfo>($"SELECT {RoleColumns} FROM core_role WHERE id = @id", new { id });
    }

    public async Task<IReadOnlyList<RoleGrantInfo>> GetRoleGrantsAsync(Guid roleId, CancellationToken ct)
    {
        await using var c = await _db.OpenAsync(ct);
        var rows = await c.QueryAsync<(Guid Id, string PermissionKey, string Effect, string ScopeType, string? ScopeId, bool Inc)>(
            "SELECT id, permission_key, effect, scope_type, scope_id, include_descendants FROM core_permission_grant WHERE role_id = @roleId ORDER BY permission_key",
            new { roleId });
        return rows.Select(r => new RoleGrantInfo(r.Id, r.PermissionKey, r.Effect, new ScopeDto(r.ScopeType, r.ScopeId, r.Inc))).ToList();
    }

    public async Task<Matrix> GetMatrixAsync(CancellationToken ct)
    {
        var roles = await ListRolesAsync(ct);
        var permissions = await ListPermissionsAsync(ct);
        await using var c = await _db.OpenAsync(ct);
        var cells = (await c.QueryAsync<(string PermissionKey, string RoleKey, string Effect, string ScopeType, string? ScopeId, bool Inc)>(
            """
            SELECT g.permission_key, r.role_key, g.effect, g.scope_type, g.scope_id, g.include_descendants
            FROM core_permission_grant g JOIN core_role r ON r.id = g.role_id
            """)).ToLookup(x => x.PermissionKey, StringComparer.Ordinal);
        return new Matrix(roles, permissions.Select(p => new MatrixRow(p.PermissionKey, p.Description, p.IsProtected,
            cells[p.PermissionKey].Select(x => new MatrixCell(x.RoleKey, x.Effect, new ScopeDto(x.ScopeType, x.ScopeId, x.Inc))).ToList())).ToList());
    }

    // ---- Konton ----

    public async Task<PageResult<UserSummary>> SearchUsersAsync(string? query, PageRequest page, CancellationToken ct)
    {
        var p = new DynamicParameters();
        var where = "1=1";
        if (!string.IsNullOrWhiteSpace(query))
        {
            where = "(user_name LIKE @q OR display_name LIKE @q)";
            p.Add("q", "%" + PersonStore.EscapeLike(query.Trim()[..Math.Min(query.Trim().Length, 100)]) + "%");
        }

        p.Add("limit", page.PageSize);
        p.Add("offset", page.Offset);
        await using var c = await _db.OpenAsync(ct);
        var total = await c.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM core_user WHERE {where}", p);
        var items = (await c.QueryAsync<UserSummary>(
            $"""
            SELECT id AS Id, user_name AS UserName, display_name AS DisplayName, account_kind AS AccountKind, is_active AS IsActive,
                   two_factor_enabled AS TwoFactorEnabled, person_id AS PersonId
            FROM core_user WHERE {where} ORDER BY user_name LIMIT @limit OFFSET @offset
            """, p)).ToList();
        return new PageResult<UserSummary>(items, total, page.Page, page.PageSize);
    }

    public async Task<UserSummary?> GetUserAsync(Guid id, CancellationToken ct)
    {
        await using var c = await _db.OpenAsync(ct);
        return await c.QuerySingleOrDefaultAsync<UserSummary>(
            """
            SELECT id AS Id, user_name AS UserName, display_name AS DisplayName, account_kind AS AccountKind, is_active AS IsActive,
                   two_factor_enabled AS TwoFactorEnabled, person_id AS PersonId FROM core_user WHERE id = @id
            """, new { id });
    }

    /// <summary>Kopplar ett konto till en person (verksamhetsreferens). En person kan ha högst ett konto.</summary>
    public async Task LinkUserToPersonAsync(Guid userId, Guid personId, CancellationToken ct)
    {
        await using var c = await _db.OpenAsync(ct);
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM core_person WHERE id = @personId", new { personId }) == 0)
        {
            throw ValidationException.For("personId", "Personen finns inte.");
        }

        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM core_user WHERE person_id = @personId AND id <> @userId", new { personId, userId }) > 0)
        {
            throw ValidationException.For("personId", "Personen har redan ett konto.");
        }

        await c.ExecuteAsync("UPDATE core_user SET person_id = @personId WHERE id = @userId", new { personId, userId });
    }

    // ---- Effektiv åtkomst ----

    public async Task<IReadOnlyList<EffectivePermission>> GetEffectiveAccessAsync(PrincipalRef principal, CancellationToken ct)
    {
        var all = await _grants.GetAllGrantsAsync(principal, ct);
        var permissions = await ListPermissionsAsync(ct);
        return permissions
            .Where(p => all.ContainsKey(p.PermissionKey))
            .Select(p =>
            {
                var grants = all[p.PermissionKey];
                var global = AccessRules.Decide(grants, null);
                return new EffectivePermission(p.PermissionKey, global.Allowed, AccessRules.AllowedInAnyScope(grants),
                    grants.Select(Explain).ToList());
            }).ToList();
    }

    public static string Explain(MatchingGrant g)
    {
        var effect = g.Effect == GrantEffect.Deny ? "Nekas" : "Tillåts";
        var source = g.Source switch
        {
            GrantSourceKind.Role => $"roll {g.SourceKey}",
            GrantSourceKind.GroupMapping => $"grupp: {g.SourceKey}",
            GrantSourceKind.ServiceIdentity => "integrationsidentitet",
            _ => "direkt tilldelning",
        };
        var scope = g.AssignmentScope is null || g.AssignmentScope.Type == ScopeType.Global ? g.Scope.ToString()
            : g.Scope.Type == ScopeType.Global ? g.AssignmentScope.ToString() : $"{g.Scope} ∩ {g.AssignmentScope}";
        return $"{effect} via {source} i {scope}";
    }

    // ---- Roller ----

    public async Task<RoleInfo> CreateRoleAsync(string roleKey, string name, string description, AdminActor actor, CancellationToken ct)
    {
        roleKey = Guard.Text(roleKey, "roleKey", 100);
        if (!System.Text.RegularExpressions.Regex.IsMatch(roleKey, "^[a-z][a-z0-9_.-]{2,99}$") || roleKey.StartsWith("core.", StringComparison.Ordinal))
        {
            throw ValidationException.For("roleKey", "Använd små bokstäver, siffror, punkt eller bindestreck. Prefixet core. är reserverat.");
        }

        name = Guard.Text(name, "name", 200);
        description = Guard.Text(description, "description", 1000, required: false);
        var id = Guid.NewGuid();
        var now = Now;
        await using var c = await _db.OpenAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        try
        {
            await c.ExecuteAsync(
                "INSERT INTO core_role (id, role_key, name, description, is_system, is_protected, is_danger, created_at, updated_at) VALUES (@id, @roleKey, @name, @description, 0, 0, 0, @now, @now)",
                new { id, roleKey, name, description, now }, tx);
        }
        catch (MySqlException ex) when (ex.ErrorCode == MySqlErrorCode.DuplicateKeyEntry)
        {
            throw ValidationException.For("roleKey", "Rollnyckeln används redan.");
        }

        await MySqlAuditWriter.WriteAsync(c, tx, actor.Audit.Event(AccessAuditOperations.RoleChanged, "core.role", id.ToString(),
            new Dictionary<string, string?> { ["action"] = "created", ["role"] = roleKey }), now);
        await tx.CommitAsync(ct);
        return (await GetRoleAsync(id, ct))!;
    }

    /// <summary>
    /// Ersätter en egen rolls rättigheter. Systemroller ändras bara genom migrationer. Med
    /// preview = true returneras skillnaden utan att något sparas. En roll med skyddade
    /// permissions kräver core.access.global och förnyad inloggning.
    /// </summary>
    public async Task<RoleChangePreview> SetRolePermissionsAsync(
        Guid roleId, int version, IReadOnlyList<RolePermissionInput> input, bool preview, AdminActor actor, CancellationToken ct)
    {
        var role = await GetRoleAsync(roleId, ct) ?? throw new NotFoundException();
        if (role.IsSystem || role.IsProtected)
        {
            throw new ForbiddenException("Systemroller och skyddade roller ändras endast genom releaser (migrationer).");
        }

        var catalog = (await ListPermissionsAsync(ct)).ToDictionary(p => p.PermissionKey, StringComparer.Ordinal);
        var desired = input.Select(i =>
        {
            if (!catalog.ContainsKey(i.PermissionKey))
            {
                throw ValidationException.For("permissions", $"Okänd permission {i.PermissionKey}.");
            }

            if (i.Effect is not ("allow" or "deny"))
            {
                throw ValidationException.For("permissions", "Effekt måste vara allow eller deny.");
            }

            return new RoleGrantInfo(Guid.Empty, i.PermissionKey, i.Effect, ScopeDto.From(i.Scope.ToScope()));
        }).DistinctBy(Key).ToList();

        var current = await GetRoleGrantsAsync(roleId, ct);
        var added = desired.Where(d => !current.Any(cur => Key(cur) == Key(d))).ToList();
        var removed = current.Where(cur => !desired.Any(d => Key(d) == Key(cur))).ToList();

        await using var c = await _db.OpenAsync(ct);
        var affected = await c.ExecuteScalarAsync<int>(
            """
            SELECT COUNT(DISTINCT user_id) FROM (
              SELECT a.user_id FROM core_role_assignment a WHERE a.role_id = @roleId
              UNION SELECT ug.user_id FROM core_group_mapping m JOIN core_user_external_group ug ON ug.issuer = m.issuer AND ug.group_id = m.group_id WHERE m.role_id = @roleId
            ) x
            """, new { roleId });
        var result = new RoleChangePreview(added, removed, affected);
        if (preview)
        {
            return result;
        }

        if (role.Version != version)
        {
            throw new ConcurrencyException();
        }

        var touchesProtected = added.Concat(removed).Any(g => catalog[g.PermissionKey].IsProtected);
        await RequireGlobalRightAsync(actor, touchesProtected, ct);

        var now = Now;
        await using var tx = await c.BeginTransactionAsync(ct);
        var bumped = await c.ExecuteAsync(
            "UPDATE core_role SET version = version + 1, updated_at = @now WHERE id = @roleId AND version = @version", new { roleId, version, now }, tx);
        if (bumped == 0)
        {
            throw new ConcurrencyException();
        }

        foreach (var r in removed)
        {
            await c.ExecuteAsync("DELETE FROM core_permission_grant WHERE id = @Id", r, tx);
        }

        foreach (var a in added)
        {
            await c.ExecuteAsync(
                """
                INSERT INTO core_permission_grant (id, permission_key, role_id, effect, scope_type, scope_id, include_descendants, created_at, created_by)
                VALUES (UUID(), @PermissionKey, @roleId, @Effect, @scopeType, @scopeId, @inc, @now, @actor)
                """,
                new { a.PermissionKey, roleId, a.Effect, scopeType = a.Scope.Type, scopeId = a.Scope.Id, inc = a.Scope.IncludeDescendants, now, actor = actor.UserId }, tx);
        }

        await MySqlAuditWriter.WriteAsync(c, tx, actor.Audit.Event(AccessAuditOperations.RoleChanged, "core.role", roleId.ToString(),
            new Dictionary<string, string?>
            {
                ["action"] = "permissions_changed",
                ["added"] = string.Join(";", added.Select(Key)),
                ["removed"] = string.Join(";", removed.Select(Key)),
            }), now);
        await tx.CommitAsync(ct);
        return result;
    }

    private static string Key(RoleGrantInfo g) => $"{g.PermissionKey}|{g.Effect}|{g.Scope.Type}|{g.Scope.Id}|{g.Scope.IncludeDescendants}";

    // ---- Tilldelningar ----

    public async Task<IReadOnlyList<AssignmentInfo>> ListAssignmentsAsync(Guid? userId, CancellationToken ct)
    {
        await using var c = await _db.OpenAsync(ct);
        var rows = await c.QueryAsync<(Guid Id, Guid RoleId, string RoleKey, string RoleName, Guid UserId, string UserName, string ScopeType, string? ScopeId, bool Inc, DateTime? ExpiresAt)>(
            """
            SELECT a.id, a.role_id, r.role_key, r.name, a.user_id, u.user_name, a.scope_type, a.scope_id, a.include_descendants, a.expires_at
            FROM core_role_assignment a JOIN core_role r ON r.id = a.role_id JOIN core_user u ON u.id = a.user_id
            WHERE (@userId IS NULL OR a.user_id = @userId) ORDER BY u.user_name, r.name LIMIT 1000
            """, new { userId });
        return rows.Select(r => new AssignmentInfo(r.Id, r.RoleId, r.RoleKey, r.RoleName, r.UserId, r.UserName, new ScopeDto(r.ScopeType, r.ScopeId, r.Inc), r.ExpiresAt)).ToList();
    }

    /// <summary>Förhandsvisar vad en tilldelning ger och om den får göras, utan att spara.</summary>
    public async Task<AssignmentPreview> PreviewAssignmentAsync(Guid targetUserId, Guid roleId, Scope scope, AdminActor actor, CancellationToken ct)
    {
        var (permissions, touchesProtected) = await RolePermissionsAsync(roleId, ct);
        var refusal = await CheckAsync(new AssignmentRequest(actor.UserId, targetUserId, permissions, scope, touchesProtected, false), actor, ct);
        return new AssignmentPreview(refusal == AssignmentRefusal.None ? null : refusal.ToString(), permissions, ScopeDto.From(scope),
            refusal == AssignmentRefusal.ReauthenticationRequired);
    }

    public async Task<AssignmentInfo> AddAssignmentAsync(Guid targetUserId, Guid roleId, Scope scope, DateTime? expiresAt, AdminActor actor, CancellationToken ct)
    {
        if (await GetUserAsync(targetUserId, ct) is null)
        {
            throw ValidationException.For("userId", "Kontot finns inte.");
        }

        await ValidateScopeTargetAsync(scope, ct);
        var (permissions, touchesProtected) = await RolePermissionsAsync(roleId, ct);
        await EnforceAsync(new AssignmentRequest(actor.UserId, targetUserId, permissions, scope, touchesProtected, false), actor, $"role:{roleId}", ct);

        var id = Guid.NewGuid();
        var now = Now;
        await using var c = await _db.OpenAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        await c.ExecuteAsync(
            """
            INSERT INTO core_role_assignment (id, role_id, user_id, scope_type, scope_id, include_descendants, created_at, created_by, expires_at)
            VALUES (@id, @roleId, @targetUserId, @scopeType, @scopeId, @inc, @now, @actorId, @expiresAt)
            """,
            new { id, roleId, targetUserId, scopeType = MySqlGrantSource.ToDb(scope.Type), scopeId = scope.Id, inc = scope.IncludeDescendants, now, actorId = actor.UserId, expiresAt }, tx);
        await MySqlAuditWriter.WriteAsync(c, tx, actor.Audit.Event(AccessAuditOperations.AssignmentAdded, "core.user", targetUserId.ToString(),
            new Dictionary<string, string?> { ["role"] = roleId.ToString(), ["scope"] = scope.ToString(), ["expires"] = expiresAt?.ToString("O") }), now);
        await tx.CommitAsync(ct);
        return (await ListAssignmentsAsync(targetUserId, ct)).Single(a => a.Id == id);
    }

    /// <summary>Borttagning prövas som tilldelning: man får bara ta bort det man hade fått ge.</summary>
    public async Task RemoveAssignmentAsync(Guid assignmentId, AdminActor actor, CancellationToken ct)
    {
        var a = (await ListAssignmentsAsync(null, ct)).FirstOrDefault(x => x.Id == assignmentId) ?? throw new NotFoundException();
        var (permissions, touchesProtected) = await RolePermissionsAsync(a.RoleId, ct);
        await EnforceAsync(new AssignmentRequest(actor.UserId, a.UserId, permissions, a.Scope.ToScope(), touchesProtected, false), actor, $"remove:{assignmentId}", ct);
        await using var c = await _db.OpenAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        await c.ExecuteAsync("DELETE FROM core_role_assignment WHERE id = @assignmentId", new { assignmentId }, tx);
        await MySqlAuditWriter.WriteAsync(c, tx, actor.Audit.Event(AccessAuditOperations.AssignmentRemoved, "core.user", a.UserId.ToString(),
            new Dictionary<string, string?> { ["role"] = a.RoleKey, ["scope"] = a.Scope.ToScope().ToString() }), Now);
        await tx.CommitAsync(ct);
    }

    // ---- Direkta rättigheter (Allow/Deny) ----

    public async Task<IReadOnlyList<DirectGrantInfo>> ListDirectGrantsAsync(Guid? userId, Guid? serviceIdentityId, CancellationToken ct)
    {
        await using var c = await _db.OpenAsync(ct);
        var rows = await c.QueryAsync<(Guid Id, string PermissionKey, string Effect, string ScopeType, string? ScopeId, bool Inc, Guid? UserId, Guid? ServiceIdentityId)>(
            """
            SELECT id, permission_key, effect, scope_type, scope_id, include_descendants, user_id, service_identity_id
            FROM core_permission_grant
            WHERE role_id IS NULL AND (@userId IS NULL OR user_id = @userId) AND (@serviceIdentityId IS NULL OR service_identity_id = @serviceIdentityId)
            ORDER BY permission_key LIMIT 1000
            """, new { userId, serviceIdentityId });
        return rows.Select(r => new DirectGrantInfo(r.Id, r.PermissionKey, r.Effect, new ScopeDto(r.ScopeType, r.ScopeId, r.Inc), r.UserId, r.ServiceIdentityId)).ToList();
    }

    /// <summary>
    /// Ett explicit avslag (deny) begränsar alltid och kräver bara att man får administrera
    /// rättigheten i avgränsningen. En allow prövas fullt ut mot delegering och skydd.
    /// </summary>
    public async Task<DirectGrantInfo> AddDirectGrantAsync(
        Guid? userId, Guid? serviceIdentityId, string permissionKey, string effect, Scope scope, AdminActor actor, CancellationToken ct)
    {
        if ((userId is null) == (serviceIdentityId is null))
        {
            throw ValidationException.For("principal", "Ange antingen konto eller integrationsidentitet.");
        }

        if (effect is not ("allow" or "deny"))
        {
            throw ValidationException.For("effect", "Effekt måste vara allow eller deny.");
        }

        var permission = (await ListPermissionsAsync(ct)).FirstOrDefault(p => p.PermissionKey == permissionKey)
            ?? throw ValidationException.For("permissionKey", "Okänd permission.");
        if (serviceIdentityId is not null && permission.IsProtected)
        {
            throw ValidationException.For("permissionKey", "Integrationsidentiteter kan inte få skyddade administrationsrättigheter.");
        }

        await ValidateScopeTargetAsync(scope, ct);
        await EnforceAsync(new AssignmentRequest(actor.UserId, userId, [permissionKey], scope, permission.IsProtected, false), actor, $"grant:{permissionKey}", ct);

        var id = Guid.NewGuid();
        var now = Now;
        await using var c = await _db.OpenAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        await c.ExecuteAsync(
            """
            INSERT INTO core_permission_grant (id, permission_key, user_id, service_identity_id, effect, scope_type, scope_id, include_descendants, created_at, created_by)
            VALUES (@id, @permissionKey, @userId, @serviceIdentityId, @effect, @scopeType, @scopeId, @inc, @now, @actorId)
            """,
            new { id, permissionKey, userId, serviceIdentityId, effect, scopeType = MySqlGrantSource.ToDb(scope.Type), scopeId = scope.Id, inc = scope.IncludeDescendants, now, actorId = actor.UserId }, tx);
        await MySqlAuditWriter.WriteAsync(c, tx, actor.Audit.Event(AccessAuditOperations.GrantAdded, userId is null ? "core.service_identity" : "core.user",
            (userId ?? serviceIdentityId)!.Value.ToString(),
            new Dictionary<string, string?> { ["permission"] = permissionKey, ["effect"] = effect, ["scope"] = scope.ToString() }), now);
        await tx.CommitAsync(ct);
        return (await ListDirectGrantsAsync(userId, serviceIdentityId, ct)).Single(g => g.Id == id);
    }

    public async Task RemoveDirectGrantAsync(Guid grantId, AdminActor actor, CancellationToken ct)
    {
        var grant = (await ListDirectGrantsAsync(null, null, ct)).FirstOrDefault(g => g.Id == grantId) ?? throw new NotFoundException();
        var permission = (await ListPermissionsAsync(ct)).Single(p => p.PermissionKey == grant.PermissionKey);
        await EnforceAsync(new AssignmentRequest(actor.UserId, grant.UserId, [grant.PermissionKey], grant.Scope.ToScope(), permission.IsProtected, false), actor, $"remove-grant:{grantId}", ct);
        await using var c = await _db.OpenAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        await c.ExecuteAsync("DELETE FROM core_permission_grant WHERE id = @grantId AND role_id IS NULL", new { grantId }, tx);
        await MySqlAuditWriter.WriteAsync(c, tx, actor.Audit.Event(AccessAuditOperations.GrantRemoved, "core.permission_grant", grantId.ToString(),
            new Dictionary<string, string?> { ["permission"] = grant.PermissionKey, ["effect"] = grant.Effect }), Now);
        await tx.CommitAsync(ct);
    }

    // ---- Delegeringar ----

    public async Task<IReadOnlyList<DelegationInfo>> ListDelegationsAsync(Guid? userId, CancellationToken ct)
    {
        await using var c = await _db.OpenAsync(ct);
        var rows = await c.QueryAsync<(Guid Id, Guid UserId, string UserName, string PermissionKey, string ScopeType, string? ScopeId, bool Inc)>(
            """
            SELECT d.id, d.user_id, u.user_name, d.permission_key, d.scope_type, d.scope_id, d.include_descendants
            FROM core_delegation d JOIN core_user u ON u.id = d.user_id
            WHERE (@userId IS NULL OR d.user_id = @userId) ORDER BY u.user_name, d.permission_key
            """, new { userId });
        return rows.Select(r => new DelegationInfo(r.Id, r.UserId, r.UserName, r.PermissionKey, new ScopeDto(r.ScopeType, r.ScopeId, r.Inc))).ToList();
    }

    /// <summary>
    /// Att ge någon delegering är i sig en privilegierad åtgärd: kräver core.access.delegate,
    /// core.access.global och förnyad inloggning. Skyddade permissions kan inte delegeras.
    /// </summary>
    public async Task<DelegationInfo> AddDelegationAsync(Guid targetUserId, string permissionKey, Scope scope, AdminActor actor, CancellationToken ct)
    {
        var permission = (await ListPermissionsAsync(ct)).FirstOrDefault(p => p.PermissionKey == permissionKey)
            ?? throw ValidationException.For("permissionKey", "Okänd permission.");
        if (permission.IsProtected)
        {
            throw ValidationException.For("permissionKey", "Skyddade permissions kan inte delegeras.");
        }

        if (targetUserId == actor.UserId)
        {
            await RefuseAsync(actor, AssignmentRefusal.SelfModification, $"delegation:{permissionKey}", ct);
        }

        await ValidateScopeTargetAsync(scope, ct);
        await RequireGlobalRightAsync(actor, true, ct);
        if (!(await _evaluator.EvaluateAsync(PrincipalRef.User(actor.UserId), CorePermissions.AccessDelegate, null, ct)).Allowed)
        {
            throw new ForbiddenException();
        }

        var id = Guid.NewGuid();
        var now = Now;
        await using var c = await _db.OpenAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        await c.ExecuteAsync(
            """
            INSERT INTO core_delegation (id, user_id, permission_key, scope_type, scope_id, include_descendants, created_at, created_by)
            VALUES (@id, @targetUserId, @permissionKey, @scopeType, @scopeId, @inc, @now, @actorId)
            """,
            new { id, targetUserId, permissionKey, scopeType = MySqlGrantSource.ToDb(scope.Type), scopeId = scope.Id, inc = scope.IncludeDescendants, now, actorId = actor.UserId }, tx);
        await MySqlAuditWriter.WriteAsync(c, tx, actor.Audit.Event(AccessAuditOperations.DelegationAdded, "core.user", targetUserId.ToString(),
            new Dictionary<string, string?> { ["permission"] = permissionKey, ["scope"] = scope.ToString() }), now);
        await tx.CommitAsync(ct);
        return (await ListDelegationsAsync(targetUserId, ct)).Single(d => d.Id == id);
    }

    public async Task RemoveDelegationAsync(Guid id, AdminActor actor, CancellationToken ct)
    {
        await RequireGlobalRightAsync(actor, true, ct);
        await using var c = await _db.OpenAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        if (await c.ExecuteAsync("DELETE FROM core_delegation WHERE id = @id", new { id }, tx) == 0)
        {
            throw new NotFoundException();
        }

        await MySqlAuditWriter.WriteAsync(c, tx, actor.Audit.Event(AccessAuditOperations.DelegationRemoved, "core.delegation", id.ToString()), Now);
        await tx.CommitAsync(ct);
    }

    // ---- Gruppmappningar ----

    public async Task<IReadOnlyList<GroupMappingInfo>> ListGroupMappingsAsync(CancellationToken ct)
    {
        await using var c = await _db.OpenAsync(ct);
        var rows = await c.QueryAsync<(Guid Id, string Issuer, string GroupId, string Description, Guid RoleId, string RoleName, string ScopeType, string? ScopeId, bool Inc)>(
            """
            SELECT m.id, m.issuer, m.group_id, m.description, m.role_id, r.name, m.scope_type, m.scope_id, m.include_descendants
            FROM core_group_mapping m JOIN core_role r ON r.id = m.role_id ORDER BY m.issuer, m.group_id
            """);
        return rows.Select(r => new GroupMappingInfo(r.Id, r.Issuer, r.GroupId, r.Description, r.RoleId, r.RoleName, new ScopeDto(r.ScopeType, r.ScopeId, r.Inc))).ToList();
    }

    /// <summary>En gruppmappning prövas som tilldelning till okänd mottagare. Skyddade roller kan aldrig mappas.</summary>
    public async Task<GroupMappingInfo> AddGroupMappingAsync(string issuer, string groupId, string description, Guid roleId, Scope scope, AdminActor actor, CancellationToken ct)
    {
        issuer = Guard.Text(issuer, "issuer", 500);
        groupId = Guard.Text(groupId, "groupId", 255);
        description = Guard.Text(description, "description", 500);
        await ValidateScopeTargetAsync(scope, ct);
        var (permissions, touchesProtected) = await RolePermissionsAsync(roleId, ct);
        var role = await GetRoleAsync(roleId, ct) ?? throw ValidationException.For("roleId", "Rollen finns inte.");
        await EnforceAsync(new AssignmentRequest(actor.UserId, null, permissions, scope, touchesProtected || role.IsProtected, true), actor, $"group:{groupId}", ct);

        var id = Guid.NewGuid();
        var now = Now;
        await using var c = await _db.OpenAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        await c.ExecuteAsync(
            """
            INSERT INTO core_group_mapping (id, issuer, group_id, description, role_id, scope_type, scope_id, include_descendants, created_at, created_by)
            VALUES (@id, @issuer, @groupId, @description, @roleId, @scopeType, @scopeId, @inc, @now, @actorId)
            """,
            new { id, issuer, groupId, description, roleId, scopeType = MySqlGrantSource.ToDb(scope.Type), scopeId = scope.Id, inc = scope.IncludeDescendants, now, actorId = actor.UserId }, tx);
        await MySqlAuditWriter.WriteAsync(c, tx, actor.Audit.Event(AccessAuditOperations.GroupMappingAdded, "core.group_mapping", id.ToString(),
            new Dictionary<string, string?> { ["issuer"] = issuer, ["group"] = groupId, ["role"] = role.RoleKey, ["scope"] = scope.ToString() }), now);
        await tx.CommitAsync(ct);
        return (await ListGroupMappingsAsync(ct)).Single(m => m.Id == id);
    }

    public async Task RemoveGroupMappingAsync(Guid id, AdminActor actor, CancellationToken ct)
    {
        var m = (await ListGroupMappingsAsync(ct)).FirstOrDefault(x => x.Id == id) ?? throw new NotFoundException();
        var (permissions, touchesProtected) = await RolePermissionsAsync(m.RoleId, ct);
        await EnforceAsync(new AssignmentRequest(actor.UserId, null, permissions, m.Scope.ToScope(), touchesProtected, false), actor, $"remove-group:{id}", ct);
        await using var c = await _db.OpenAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        await c.ExecuteAsync("DELETE FROM core_group_mapping WHERE id = @id", new { id }, tx);
        await MySqlAuditWriter.WriteAsync(c, tx, actor.Audit.Event(AccessAuditOperations.GroupMappingRemoved, "core.group_mapping", id.ToString()), Now);
        await tx.CommitAsync(ct);
    }

    // ---- Gemensamt ----

    private async Task<(IReadOnlyList<string> Permissions, bool TouchesProtected)> RolePermissionsAsync(Guid roleId, CancellationToken ct)
    {
        var role = await GetRoleAsync(roleId, ct) ?? throw ValidationException.For("roleId", "Rollen finns inte.");
        await using var c = await _db.OpenAsync(ct);
        var rows = (await c.QueryAsync<(string Key, bool IsProtected)>(
            """
            SELECT DISTINCT g.permission_key, p.is_protected FROM core_permission_grant g
            JOIN core_permission p ON p.permission_key = g.permission_key WHERE g.role_id = @roleId AND g.effect = 'allow'
            """, new { roleId })).ToList();
        return (rows.Select(r => r.Key).ToList(), role.IsProtected || role.IsDanger || rows.Any(r => r.IsProtected));
    }

    private async Task ValidateScopeTargetAsync(Scope scope, CancellationToken ct)
    {
        switch (scope.Type)
        {
            case ScopeType.Organisation when await _organisations.GetAsync(Guid.Parse(scope.Id!), ct) is null:
                throw ValidationException.For("scope.id", "Organisationen finns inte.");
            case ScopeType.OrganisationUnit when await _organisations.GetUnitAsync(Guid.Parse(scope.Id!), ct) is null:
                throw ValidationException.For("scope.id", "Enheten finns inte.");
        }
    }

    private async Task<AssignmentRefusal> CheckAsync(AssignmentRequest request, AdminActor actor, CancellationToken ct)
    {
        var principal = PrincipalRef.User(actor.UserId);
        var hasGlobal = (await _evaluator.EvaluateAsync(principal, CorePermissions.AccessGlobal, null, ct)).Allowed;
        var delegations = (await ListDelegationsAsync(actor.UserId, ct)).Select(d => new DelegationGrant(d.PermissionKey, d.Scope.ToScope())).ToList();

        // Enheter som behövs för att pröva om avgränsningen ryms i delegeringen.
        var units = new Dictionary<Guid, UnitInfo?>();
        foreach (var id in delegations.Select(d => d.Scope).Append(request.Scope)
                     .Where(s => s.Type == ScopeType.OrganisationUnit).Select(s => Guid.Parse(s.Id!)).Distinct())
        {
            units[id] = await _organisations.GetUnitInfoAsync(id, ct);
        }

        return AssignmentPolicy.Check(request, hasGlobal, actor.RecentlyReauthenticated, delegations, id => units.GetValueOrDefault(id));
    }

    private async Task EnforceAsync(AssignmentRequest request, AdminActor actor, string subject, CancellationToken ct)
    {
        var refusal = await CheckAsync(request, actor, ct);
        if (refusal != AssignmentRefusal.None)
        {
            await RefuseAsync(actor, refusal, subject, ct);
        }
    }

    private async Task RequireGlobalRightAsync(AdminActor actor, bool required, CancellationToken ct)
    {
        if (!required)
        {
            return;
        }

        if (!(await _evaluator.EvaluateAsync(PrincipalRef.User(actor.UserId), CorePermissions.AccessGlobal, null, ct)).Allowed)
        {
            await RefuseAsync(actor, AssignmentRefusal.ProtectedRequiresGlobalRight, "global", ct);
        }

        if (!actor.RecentlyReauthenticated)
        {
            throw new ReauthenticationRequiredException();
        }
    }

    private async Task RefuseAsync(AdminActor actor, AssignmentRefusal refusal, string subject, CancellationToken ct)
    {
        await _audit.WriteAsync(actor.Audit.Event(AccessAuditOperations.AssignmentRefused, "core.access", subject,
            new Dictionary<string, string?> { ["reason"] = refusal.ToString() }, outcome: AuditOutcome.Denied), ct);
        throw refusal switch
        {
            AssignmentRefusal.ReauthenticationRequired => new ReauthenticationRequiredException(),
            AssignmentRefusal.InvalidScope => ValidationException.For("scope", "Ogiltig avgränsning."),
            AssignmentRefusal.SelfModification => new ForbiddenException("Du kan inte ändra dina egna rättigheter."),
            AssignmentRefusal.ProtectedRoleNotMappable => new ForbiddenException("Skyddade roller kan inte ges via gruppmappning."),
            AssignmentRefusal.ProtectedRequiresGlobalRight => new ForbiddenException("Skyddade roller och globala rättigheter kräver core.access.global."),
            _ => new ForbiddenException("Tilldelningen går utanför din delegering."),
        };
    }
}

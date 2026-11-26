using Dapper;

namespace ITNavet.TestSupport;

/// <summary>Snabb, syntetisk testdata direkt i databasen. Behörighetslogiken testas via API:t.</summary>
public sealed class TestData(ItNavetApp app)
{
    private static string Ts => "UTC_TIMESTAMP(6)";

    public async Task<Guid> MunicipalityAsync(string name = "Syntetiska kommun")
    {
        var existing = await app.Database.ScalarAsync<Guid?>("SELECT id FROM core_organisation WHERE kind = 'municipality'");
        return existing ?? await app.InsertAsync(
            $"INSERT INTO core_organisation (id, name, kind, created_at, updated_at) VALUES (@id, @name, 'municipality', {Ts}, {Ts})", new { name });
    }

    public async Task<Guid> CompanyAsync(string name)
    {
        var parent = await MunicipalityAsync();
        return await app.InsertAsync(
            $"INSERT INTO core_organisation (id, name, kind, parent_id, created_at, updated_at) VALUES (@id, @name, 'company', @parent, {Ts}, {Ts})",
            new { name, parent });
    }

    public async Task<Guid> UnitAsync(Guid organisationId, Guid? parentId, string name)
    {
        var id = Guid.NewGuid();
        var parentPath = parentId is null ? "/" : await app.Database.ScalarAsync<string>("SELECT path FROM core_organisation_unit WHERE id = @parentId", new { parentId });
        await app.Database.ExecuteAsync(
            $"INSERT INTO core_organisation_unit (id, organisation_id, parent_id, name, path, created_at, updated_at) VALUES (@id, @organisationId, @parentId, @name, @path, {Ts}, {Ts})",
            new { id, organisationId, parentId, name, path = $"{parentPath}{id:D}/" });
        return id;
    }

    public Task<Guid> PersonAsync(string name, Guid organisationId, Guid? unitId = null, string? email = null) => app.InsertAsync(
        $"INSERT INTO core_person (id, display_name, email, home_organisation_id, home_unit_id, created_at, updated_at) VALUES (@id, @name, @email, @organisationId, @unitId, {Ts}, {Ts})",
        new { name, email, organisationId, unitId });

    /// <summary>Skapar (eller återanvänder) en roll med angivna permissions i Global-scope.</summary>
    public async Task<Guid> RoleAsync(string roleKey, params string[] permissions)
    {
        var existing = await app.Database.ScalarAsync<Guid?>("SELECT id FROM core_role WHERE role_key = @roleKey", new { roleKey });
        if (existing is { } id)
        {
            return id;
        }

        var roleId = await app.InsertAsync(
            $"INSERT INTO core_role (id, role_key, name, description, created_at) VALUES (@id, @roleKey, @roleKey, 'test', {Ts})", new { roleKey });
        foreach (var p in permissions)
        {
            await app.Database.ExecuteAsync(
                $"INSERT INTO core_permission_grant (id, permission_key, role_id, effect, scope_type, created_at) VALUES (UUID(), @p, @roleId, 'allow', 'global', {Ts})",
                new { p, roleId });
        }

        return roleId;
    }

    public Task AssignAsync(Guid userId, Guid roleId, string scopeType, Guid? scopeId, bool includeDescendants = false) => app.Database.ExecuteAsync(
        $"INSERT INTO core_role_assignment (id, role_id, user_id, scope_type, scope_id, include_descendants, created_at) VALUES (UUID(), @roleId, @userId, @scopeType, @scopeId, @includeDescendants, {Ts})",
        new { roleId, userId, scopeType, scopeId = scopeId?.ToString("D"), includeDescendants });

    public Task GrantAsync(Guid userId, string permission, string effect, string scopeType, Guid? scopeId, bool includeDescendants = false) => app.Database.ExecuteAsync(
        $"INSERT INTO core_permission_grant (id, permission_key, user_id, effect, scope_type, scope_id, include_descendants, created_at) VALUES (UUID(), @permission, @userId, @effect, @scopeType, @scopeId, @includeDescendants, {Ts})",
        new { permission, userId, effect, scopeType, scopeId = scopeId?.ToString("D"), includeDescendants });

    public Task DelegateAsync(Guid userId, string permission, string scopeType, Guid? scopeId, bool includeDescendants = false) => app.Database.ExecuteAsync(
        $"INSERT INTO core_delegation (id, user_id, permission_key, scope_type, scope_id, include_descendants, created_at) VALUES (UUID(), @userId, @permission, @scopeType, @scopeId, @includeDescendants, {Ts})",
        new { userId, permission, scopeType, scopeId = scopeId?.ToString("D"), includeDescendants });

    public async Task<Guid> UserIdAsync(string userName) =>
        await app.Database.ScalarAsync<Guid>("SELECT id FROM core_user WHERE user_name = @userName", new { userName });
}

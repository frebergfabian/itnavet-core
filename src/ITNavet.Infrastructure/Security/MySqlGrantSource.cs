using Dapper;
using ITNavet.Core.Security;
using ITNavet.Infrastructure.Data;
using Microsoft.Extensions.Options;

namespace ITNavet.Infrastructure.Security;

public sealed class IdentityProviderPolicyOptions
{
    public const string Section = "Identity";

    /// <summary>
    /// Hur länge gruppmedlemskap från senaste inloggning gäller. Äldre anspråk räknas som
    /// föråldrade och ger ingen gruppbaserad åtkomst.
    /// </summary>
    public int GroupClaimMaxAgeHours { get; set; } = 12;
}

/// <summary>
/// Hämtar matchande rättigheter från rolltilldelningar, direkta rättigheter, gruppmappningar
/// och integrationsidentiteter. Inaktiva konton och utgångna identiteter ger inget.
/// Gruppmappningar används bara när senaste gruppanspråk var fullständigt och färskt, och
/// aldrig för skyddade roller.
/// </summary>
public sealed class MySqlGrantSource : IGrantSource
{
    private readonly IDbConnectionFactory _db;
    private readonly TimeProvider _time;
    private readonly IdentityProviderPolicyOptions _idp;

    public MySqlGrantSource(IDbConnectionFactory db, TimeProvider time, IOptions<IdentityProviderPolicyOptions> idp)
    {
        DapperConfiguration.EnsureConfigured();
        _db = db;
        _time = time;
        _idp = idp.Value;
    }

    internal sealed class Row
    {
        public string Effect { get; init; } = "";

        public string ScopeType { get; init; } = "";

        public string? ScopeId { get; init; }

        public bool IncludeDescendants { get; init; }

        public string? AScopeType { get; init; }

        public string? AScopeId { get; init; }

        public bool? AIncludeDescendants { get; init; }

        public string Source { get; init; } = "";

        public string SourceKey { get; init; } = "";

        public string PermissionKey { get; init; } = "";
    }

    private const string UserSql =
        """
        SELECT g.effect AS Effect, g.scope_type AS ScopeType, g.scope_id AS ScopeId, g.include_descendants AS IncludeDescendants,
               a.scope_type AS AScopeType, a.scope_id AS AScopeId, a.include_descendants AS AIncludeDescendants,
               'role' AS Source, r.role_key AS SourceKey, g.permission_key AS PermissionKey
        FROM core_role_assignment a
        JOIN core_user u ON u.id = a.user_id AND u.is_active = 1
        JOIN core_role r ON r.id = a.role_id
        JOIN core_permission_grant g ON g.role_id = a.role_id
        WHERE a.user_id = @id AND (a.expires_at IS NULL OR a.expires_at > @now) {0}
        UNION ALL
        SELECT g.effect, g.scope_type, g.scope_id, g.include_descendants, NULL, NULL, NULL,
               'user', '', g.permission_key
        FROM core_permission_grant g
        JOIN core_user u ON u.id = g.user_id AND u.is_active = 1
        WHERE g.user_id = @id {0}
        UNION ALL
        SELECT g.effect, g.scope_type, g.scope_id, g.include_descendants, m.scope_type, m.scope_id, m.include_descendants,
               'group', CONCAT(r.role_key, ' via ', m.group_id), g.permission_key
        FROM core_user_external_group ug
        JOIN core_user u ON u.id = ug.user_id AND u.is_active = 1
        JOIN core_external_identity ei ON ei.user_id = ug.user_id AND ei.issuer = ug.issuer
             AND ei.groups_state = 'complete' AND ei.groups_synced_at > @groupsSince
        JOIN core_group_mapping m ON m.issuer = ug.issuer AND m.group_id = ug.group_id
        JOIN core_role r ON r.id = m.role_id AND r.is_protected = 0
        JOIN core_permission_grant g ON g.role_id = m.role_id
        WHERE ug.user_id = @id {0}
        """;

    private const string ServiceSql =
        """
        SELECT g.effect AS Effect, g.scope_type AS ScopeType, g.scope_id AS ScopeId, g.include_descendants AS IncludeDescendants,
               NULL AS AScopeType, NULL AS AScopeId, NULL AS AIncludeDescendants,
               'service' AS Source, s.name AS SourceKey, g.permission_key AS PermissionKey
        FROM core_permission_grant g
        JOIN core_service_identity s ON s.id = g.service_identity_id AND s.is_active = 1 AND s.expires_at > @now
        WHERE g.service_identity_id = @id {0}
        """;

    private static readonly string UserOne = UserSql.Replace("{0}", "AND g.permission_key = @permission", StringComparison.Ordinal);
    private static readonly string UserAll = UserSql.Replace("{0}", "", StringComparison.Ordinal);
    private static readonly string ServiceOne = ServiceSql.Replace("{0}", "AND g.permission_key = @permission", StringComparison.Ordinal);
    private static readonly string ServiceAll = ServiceSql.Replace("{0}", "", StringComparison.Ordinal);

    private object Args(PrincipalRef p, string? permission)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        return new { id = p.Id, permission, now, groupsSince = now.AddHours(-_idp.GroupClaimMaxAgeHours) };
    }

    public async Task<IReadOnlyList<MatchingGrant>> GetMatchingGrantsAsync(PrincipalRef principal, string permission, CancellationToken ct)
    {
        await using var c = await _db.OpenAsync(ct);
        var sql = principal.Kind == PrincipalKind.User ? UserOne : ServiceOne;
        var rows = await c.QueryAsync<Row>(sql, Args(principal, permission));
        return rows.Select(Map).ToList();
    }

    public async Task<IReadOnlyDictionary<string, IReadOnlyList<MatchingGrant>>> GetAllGrantsAsync(PrincipalRef principal, CancellationToken ct)
    {
        await using var c = await _db.OpenAsync(ct);
        var sql = principal.Kind == PrincipalKind.User ? UserAll : ServiceAll;
        var rows = await c.QueryAsync<Row>(sql, Args(principal, null));
        return rows.GroupBy(r => r.PermissionKey, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<MatchingGrant>)g.Select(Map).ToList(), StringComparer.Ordinal);
    }

    public async Task<IReadOnlyList<Guid>> GetUnitPathAsync(Guid unitId, CancellationToken ct)
    {
        await using var c = await _db.OpenAsync(ct);
        var path = await c.ExecuteScalarAsync<string?>("SELECT path FROM core_organisation_unit WHERE id = @unitId", new { unitId });
        return ParsePath(path);
    }

    public static IReadOnlyList<Guid> ParsePath(string? path) =>
        path is null ? [] : path.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Guid.Parse).ToList();

    internal static MatchingGrant Map(Row r) => new(
        r.Effect == "deny" ? GrantEffect.Deny : GrantEffect.Allow,
        new Scope(ParseScope(r.ScopeType), r.ScopeId, r.IncludeDescendants),
        r.Source switch
        {
            "role" => GrantSourceKind.Role,
            "group" => GrantSourceKind.GroupMapping,
            "service" => GrantSourceKind.ServiceIdentity,
            _ => GrantSourceKind.DirectUser,
        },
        r.SourceKey,
        r.AScopeType is null ? null : new Scope(ParseScope(r.AScopeType), r.AScopeId, r.AIncludeDescendants ?? false));

    public static ScopeType ParseScope(string value) => value switch
    {
        "global" => ScopeType.Global,
        "organisation" => ScopeType.Organisation,
        "organisation_unit" => ScopeType.OrganisationUnit,
        "module" => ScopeType.Module,
        "resource" => ScopeType.Resource,
        _ => throw new InvalidOperationException($"Okänd scopetyp {value}"),
    };

    public static string ToDb(ScopeType type) => type switch
    {
        ScopeType.Global => "global",
        ScopeType.Organisation => "organisation",
        ScopeType.OrganisationUnit => "organisation_unit",
        ScopeType.Module => "module",
        _ => "resource",
    };
}

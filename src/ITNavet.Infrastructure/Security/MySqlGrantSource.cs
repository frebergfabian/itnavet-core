using Dapper;
using ITNavet.Core.Security;
using ITNavet.Infrastructure.Data;

namespace ITNavet.Infrastructure.Security;

/// <summary>
/// Hämtar matchande rättigheter från rolltilldelningar och direkta användarrättigheter.
/// Rättigheter för en inaktiv användare returneras aldrig.
/// <para>
/// En rolls rättighet gäller inom snittet av rättighetens och tilldelningens avgränsning.
/// Leverans A hanterar fallen där minst en av dem är Global; när båda är avgränsade
/// utelämnas raden (nekar) tills leverans B inför organisationshierarkin och dess tester.
/// </para>
/// </summary>
public sealed class MySqlGrantSource : IGrantSource
{
    private readonly IDbConnectionFactory _db;
    private readonly TimeProvider _time;

    public MySqlGrantSource(IDbConnectionFactory db, TimeProvider time)
    {
        DapperConfiguration.EnsureConfigured();
        _db = db;
        _time = time;
    }

    private sealed class Row
    {
        public string Effect { get; init; } = "";

        public string ScopeType { get; init; } = "";

        public Guid? ScopeId { get; init; }

        public string Source { get; init; } = "";

        public string SourceKey { get; init; } = "";

        public string PermissionKey { get; init; } = "";
    }

    private const string MatchingSql =
        """
        SELECT g.effect,
               CASE WHEN g.scope_type = 'global' THEN a.scope_type ELSE g.scope_type END AS scope_type,
               CASE WHEN g.scope_type = 'global' THEN a.scope_id ELSE g.scope_id END AS scope_id,
               'role' AS source, r.role_key AS source_key, g.permission_key
        FROM core_role_assignment a
        JOIN core_user u ON u.id = a.user_id AND u.is_active = 1
        JOIN core_role r ON r.id = a.role_id
        JOIN core_permission_grant g ON g.role_id = a.role_id
        WHERE a.user_id = @userId
          AND (a.expires_at IS NULL OR a.expires_at > @now)
          AND (g.scope_type = 'global' OR a.scope_type = 'global')
          {0}
        UNION ALL
        SELECT g.effect, g.scope_type, g.scope_id, 'user' AS source, '' AS source_key, g.permission_key
        FROM core_permission_grant g
        JOIN core_user u ON u.id = g.user_id AND u.is_active = 1
        WHERE g.user_id = @userId
          {0}
        """;

    private static readonly string SinglePermissionSql = MatchingSql.Replace("{0}", "AND g.permission_key = @permission", StringComparison.Ordinal);
    private static readonly string AllPermissionsSql = MatchingSql.Replace("{0}", "", StringComparison.Ordinal);

    public async Task<IReadOnlyList<MatchingGrant>> GetMatchingGrantsAsync(Guid userId, string permission, CancellationToken ct)
    {
        await using var c = await _db.OpenAsync(ct);
        var rows = await c.QueryAsync<Row>(
            SinglePermissionSql,
            new { userId, permission, now = _time.GetUtcNow().UtcDateTime });
        return rows.Select(Map).ToList();
    }

    /// <summary>
    /// Rättigheter som är tillåtna i Global-scope, för att gränssnittet ska kunna visa rätt
    /// navigation. Servern kontrollerar ändå varje anrop för sig.
    /// </summary>
    public async Task<IReadOnlyList<string>> GetGloballyAllowedPermissionsAsync(Guid userId, CancellationToken ct)
    {
        await using var c = await _db.OpenAsync(ct);
        var rows = await c.QueryAsync<Row>(
            AllPermissionsSql,
            new { userId, now = _time.GetUtcNow().UtcDateTime });

        return rows
            .GroupBy(r => r.PermissionKey, StringComparer.Ordinal)
            .Where(g => AccessRules.Decide(g.Select(Map), null).Allowed)
            .Select(g => g.Key)
            .Order(StringComparer.Ordinal)
            .ToList();
    }

    private static MatchingGrant Map(Row r) => new(
        r.Effect == "deny" ? GrantEffect.Deny : GrantEffect.Allow,
        r.ScopeType switch
        {
            "global" => ScopeType.Global,
            "organisation" => ScopeType.Organisation,
            "organisation_unit" => ScopeType.OrganisationUnit,
            "module" => ScopeType.Module,
            _ => ScopeType.Resource,
        },
        r.ScopeId,
        r.Source == "role" ? GrantSourceKind.Role : GrantSourceKind.DirectUser,
        r.SourceKey);
}

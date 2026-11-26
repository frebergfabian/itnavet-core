using System.Globalization;
using System.Text;
using Dapper;
using ITNavet.Core.Security;

namespace ITNavet.Infrastructure.Security;

/// <summary>Kolumner som bär en resurs avgränsningsdata. Värdena är SQL-uttryck i den egna frågan.</summary>
public sealed record AccessColumns(string OrganisationId, string? UnitId = null, string? ModuleId = null, string? ResourceId = null);

/// <summary>
/// Översätter matchande rättigheter till ett SQL-villkor med exakt samma semantik som
/// <see cref="AccessRules.Decide"/>: (någon Allow gäller) och inte (någon Deny gäller).
/// Filtret läggs i WHERE före COUNT, sortering och paginering så att dolda objekt aldrig
/// påverkar träffantal eller sidor. Tester jämför filtret mot AccessRules på samma data.
/// </summary>
public static class AccessSqlFilter
{
    public static string Build(IReadOnlyList<MatchingGrant> grants, AccessColumns columns, DynamicParameters parameters, string prefix = "acf")
    {
        var n = 0;
        string Param(object value)
        {
            var name = $"{prefix}{n++}";
            parameters.Add(name, value);
            return "@" + name;
        }

        string ScopePredicate(Scope scope) => scope.Type switch
        {
            ScopeType.Global => "1=1",
            ScopeType.Organisation => $"{columns.OrganisationId} = {Param(scope.Id ?? "")}",
            ScopeType.OrganisationUnit when columns.UnitId is null => "1=0",
            ScopeType.OrganisationUnit when !scope.IncludeDescendants => $"{columns.UnitId} = {Param(scope.Id ?? "")}",
            ScopeType.OrganisationUnit =>
                $"{columns.UnitId} IN (SELECT acu.id FROM core_organisation_unit acu WHERE acu.path LIKE {Param($"%/{scope.Id}/%")})",
            ScopeType.Module when columns.ModuleId is null => "1=0",
            ScopeType.Module => $"{columns.ModuleId} = {Param(scope.Id ?? "")}",
            ScopeType.Resource when columns.ResourceId is null => "1=0",
            ScopeType.Resource => $"{columns.ResourceId} = {Param(scope.Id ?? "")}",
            _ => "1=0",
        };

        // COALESCE gör att NULL-kolumner (t.ex. resurs utan enhet) räknas som "gäller inte" även under NOT.
        string GrantPredicate(MatchingGrant g)
        {
            var p = ScopePredicate(g.Scope);
            if (g.AssignmentScope is not null)
            {
                p = $"({p}) AND ({ScopePredicate(g.AssignmentScope)})";
            }

            return $"COALESCE(({p}), 0)";
        }

        var allows = grants.Where(g => g.Effect == GrantEffect.Allow).Select(GrantPredicate).ToList();
        var denies = grants.Where(g => g.Effect == GrantEffect.Deny).Select(GrantPredicate).ToList();

        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"({(allows.Count == 0 ? "1=0" : string.Join(" OR ", allows))})");
        if (denies.Count > 0)
        {
            sb.Append(CultureInfo.InvariantCulture, $" AND NOT ({string.Join(" OR ", denies)})");
        }

        return sb.ToString();
    }
}

/// <summary>Validerad sidhantering: tak för sidstorlek och vitlistad sortering.</summary>
public sealed record PageRequest(int Page, int PageSize)
{
    public const int MaxPageSize = 100;

    public static PageRequest Create(int? page, int? pageSize) =>
        new(Math.Max(1, page ?? 1), Math.Clamp(pageSize ?? 25, 1, MaxPageSize));

    public int Offset => (Page - 1) * PageSize;
}

public sealed record PageResult<T>(IReadOnlyList<T> Items, int Total, int Page, int PageSize);

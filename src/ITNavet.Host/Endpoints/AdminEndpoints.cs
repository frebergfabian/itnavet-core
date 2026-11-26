using System.Reflection;
using ITNavet.Core.Security;
using ITNavet.Host.Security;
using ITNavet.Infrastructure.Audit;
using ITNavet.Infrastructure.Bootstrap;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace ITNavet.Host.Endpoints;

public sealed record HealthEntryResponse(string Name, string Status, string? Description);

public sealed record SystemStatusResponse(
    string Version,
    string Environment,
    string Status,
    bool BootstrapCompleted,
    IReadOnlyList<HealthEntryResponse> Checks,
    DateTime CheckedAt);

internal static class AdminEndpoints
{
    public static void MapAdminEndpoints(this IEndpointRouteBuilder app)
    {
        // Hela administrationen kräver uttrycklig administrationsrättighet, utöver den specifika.
        var group = app.MapGroup("/api/v1/admin").WithTags("Administration").RequirePermission(CorePermissions.AdminAccess);

        group.MapGet("/audit", ListAuditAsync).RequirePermission(CorePermissions.AuditRead);
        group.MapGet("/system/status", GetStatusAsync).RequirePermission(CorePermissions.SystemStatusRead);
    }

    private static async Task<IResult> ListAuditAsync(
        AuditReader reader,
        HttpContext http,
        DateTime? before,
        string? operation,
        Guid? actorUserId,
        int? limit)
    {
        if (operation is { Length: > 100 })
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["operation"] = ["För långt operationsnamn."] });
        }

        var rows = await reader.ListAsync(
            new AuditQuery(before?.ToUniversalTime(), operation, actorUserId, limit ?? 50), http.RequestAborted);
        return Results.Ok(rows);
    }

    private static async Task<IResult> GetStatusAsync(
        HealthCheckService health,
        BootstrapService bootstrap,
        IWebHostEnvironment env,
        TimeProvider time,
        HttpContext http)
    {
        var report = await health.CheckHealthAsync(http.RequestAborted);
        var version = typeof(AdminEndpoints).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "okänd";
        return Results.Ok(new SystemStatusResponse(
            version,
            env.EnvironmentName,
            report.Status.ToString(),
            await bootstrap.IsBootstrapCompletedAsync(http.RequestAborted),
            report.Entries.Select(e => new HealthEntryResponse(e.Key, e.Value.Status.ToString(), e.Value.Description)).ToList(),
            time.GetUtcNow().UtcDateTime));
    }
}

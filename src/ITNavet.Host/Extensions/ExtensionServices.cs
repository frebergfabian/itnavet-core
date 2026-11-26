using System.Data.Common;
using ITNavet.Contracts;
using ITNavet.Core.Audit;
using ITNavet.Core.Common;
using ITNavet.Core.Security;
using ITNavet.Host.Security;
using ITNavet.Infrastructure.Data;
using ITNavet.Infrastructure.Packages;
using ITNavet.Infrastructure.Work;

namespace ITNavet.Host.Extensions;

/// <summary>Core-tjänster som tillägg får använda. De går genom samma behörighets- och auditlogik som Core.</summary>
internal sealed class CoreAccessAdapter(IHttpContextAccessor http, IAccessEvaluator evaluator, IServiceProvider services) : ICoreAccess
{
    public Guid? CurrentUserId => http.HttpContext?.User.GetUserId();

    public async Task<bool> CanAsync(string permission, ResourceRef? resource, CancellationToken ct) =>
        http.HttpContext?.User.GetPrincipal() is { } p && (await evaluator.EvaluateAsync(p, permission, Map(resource), ct)).Allowed;

    public Task RequireAsync(string permission, ResourceRef? resource, bool hideAsNotFound, CancellationToken ct) =>
        services.GetRequiredService<AccessContext>().RequireAsync(permission, Map(resource), hideAsNotFound);

    private static ResourceContext? Map(ResourceRef? r) => r is null ? null : new ResourceContext(r.OrganisationId, r.OrganisationUnitId, null, r.ModuleId, r.ResourceId);
}

internal sealed class CoreAuditAdapter(IAuditWriter audit, AccessContext access) : ICoreAudit
{
    public Task WriteAsync(string operation, string? resourceType, string? resourceId, IReadOnlyDictionary<string, string?>? details, CancellationToken ct) =>
        audit.WriteAsync(access.Actor.Event($"ext.{operation}", resourceType, resourceId, details), ct);
}

internal sealed class CoreNotificationsAdapter(NotificationStore store, CaseStore cases, IAccessEvaluator evaluator) : ICoreNotifications
{
    public async Task NotifyAsync(Guid userId, Guid? resourceId, string kind, string title, CancellationToken ct)
    {
        if (resourceId is { } id && await cases.GetAsync(id, ct) is { } c &&
            !(await evaluator.EvaluateAsync(PrincipalRef.User(userId), (await cases.GetTypeAsync(c.TypeKey, ct)).ReadPermission, CaseStore.Context(c), ct)).Allowed)
        {
            return;
        }

        await store.CreateAsync(userId, resourceId, kind, Guard.Text(title, "title", 300), ct);
    }
}

internal sealed class CoreJobsAdapter(JobQueue queue) : ICoreJobs
{
    public Task EnqueueAsync(string kind, object? payload, string? idempotencyKey, CancellationToken ct) =>
        queue.EnqueueAsync(new JobRequest(kind, "extension", payload, IdempotencyKey: idempotencyKey), ct);
}

internal sealed class ExtensionDatabase(IDbConnectionFactory db) : IExtensionDatabase
{
    public async Task<DbConnection> OpenAsync(CancellationToken ct) => await db.OpenAsync(ct);
}

internal static class ExtensionSetup
{
    public static void AddCoreServicesForExtensions(this IServiceCollection services)
    {
        services.AddScoped<ICoreAccess, CoreAccessAdapter>();
        services.AddScoped<ICoreAudit, CoreAuditAdapter>();
        services.AddScoped<ICoreNotifications, CoreNotificationsAdapter>();
        services.AddScoped<ICoreJobs, CoreJobsAdapter>();
        services.AddSingleton<IExtensionDatabase, ExtensionDatabase>();
    }

    /// <summary>Tilläggens endpoints under /api/v1/ext/{kortnamn}; alltid inloggning, och tillägget kontrollerar sin permission.</summary>
    public static void MapExtensionEndpoints(this WebApplication app)
    {
        var registry = app.Services.GetService<ExtensionRegistry>();
        foreach (var ext in registry?.Extensions.Where(e => e.Loaded) ?? [])
        {
            var group = app.MapGroup($"/api/v1/ext/{ext.Manifest.ShortName}").WithTags($"Tillägg: {ext.Manifest.Name}").RequireAuthorization();
            foreach (var map in ext.Endpoints)
            {
                map(group);
            }
        }

        // Navigation och widgets från laddade tillägg, filtrerade på användarens rättigheter.
        app.MapGet("/api/v1/extensions/navigation", async (AccessContext access, IServiceProvider sp) =>
        {
            var result = new List<object>();
            foreach (var ext in sp.GetService<ExtensionRegistry>()?.Extensions.Where(e => e.Loaded) ?? [])
            {
                foreach (var item in ext.Navigation)
                {
                    if (await access.CanAnyScopeAsync(item.Permission))
                    {
                        result.Add(new { extension = ext.Manifest.Id, item.Key, item.Label, item.Path });
                    }
                }
            }

            return Results.Ok(result);
        }).RequireAuthorization();
        app.MapGet("/api/v1/extensions/widgets", async (AccessContext access, IServiceProvider sp) =>
        {
            var result = new List<object>();
            foreach (var ext in sp.GetService<ExtensionRegistry>()?.Extensions.Where(e => e.Loaded) ?? [])
            {
                foreach (var w in ext.Widgets)
                {
                    if (await access.CanAnyScopeAsync(w.Permission))
                    {
                        result.Add(new { key = w.Key, w.Title, dataEndpoint = $"/api/v1/ext/{ext.Manifest.ShortName}/{w.DataEndpoint.TrimStart('/')}" });
                    }
                }
            }

            return Results.Ok(result);
        }).RequireAuthorization();
    }
}

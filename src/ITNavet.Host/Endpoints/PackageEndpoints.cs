using ITNavet.Core.Common;
using ITNavet.Core.Security;
using ITNavet.Host.Security;
using ITNavet.Infrastructure.Packages;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;

namespace ITNavet.Host.Endpoints;

public sealed record ApproveRequest(string? PlanHash, string? Comment);

/// <summary>
/// Lokal paketkatalog och godkännandeflöde. Varje åtgärd har egen permission per pakettyp
/// (upload, validate, approve, install, disable). Godkännande och installation kräver dessutom
/// förnyad inloggning. Webbappen installerar aldrig själv – den begär en körning av uppdateraren.
/// </summary>
internal static class PackageEndpoints
{
    private static readonly string[] Kinds = ["module", "plugin", "core"];

    public static void MapPackageEndpoints(this IEndpointRouteBuilder app)
    {
        var admin = app.MapGroup("/api/v1/admin").WithTags("Tillägg och uppdateringar").RequireAdmin();

        admin.MapGet("/packages", async (PackageService s, CancellationToken ct) => Results.Ok(await s.ListAsync(ct)))
            .RequirePermission("core.extensions.read");
        admin.MapGet("/packages/{id:guid}", async (Guid id, PackageService s, CancellationToken ct) =>
                await s.GetDetailAsync(id, ct) is { } d ? Results.Ok(d) : Results.NotFound())
            .RequirePermission("core.extensions.read");
        admin.MapPost("/packages/{kind}/upload", UploadAsync);
        admin.MapPost("/packages/{id:guid}/validate", async (Guid id, PackageService s, AccessContext access, IOptions<PackageLimits> limits) =>
        {
            var package = await s.GetAsync(id, access.Aborted) ?? throw new NotFoundException();
            await access.RequireAsync($"core.packages.{package.Kind}.validate", null);
            return Results.Ok(await s.ValidateAsync(id, limits.Value.TrustStorePath, access.ActorKey, access.Actor, access.Aborted));
        });
        admin.MapPost("/installation-plans/{planId:guid}/approve", async (Guid planId, ApproveRequest r, PackageService s, AccessContext access) =>
        {
            await RequireReauthenticatedAsync(access, $"core.packages.{await s.PackageKindForPlanAsync(planId, access.Aborted)}.approve");
            return Results.Ok(await s.ApproveAsync(planId, r.PlanHash ?? "", access.UserId, r.Comment, access.Actor, access.Aborted));
        });
        admin.MapPost("/installation-plans/{planId:guid}/runs", async (Guid planId, PackageService s, AccessContext access) =>
        {
            await RequireReauthenticatedAsync(access, $"core.packages.{await s.PackageKindForPlanAsync(planId, access.Aborted)}.install");
            return Results.Ok(await s.RequestRunAsync(planId, access.UserId, access.Actor, access.Aborted));
        });
        admin.MapGet("/installation-runs", async (PackageService s, CancellationToken ct) => Results.Ok(await s.RunsAsync(null, ct)))
            .RequirePermission("core.extensions.read");
        admin.MapGet("/installation-runs/{id:guid}/steps", async (Guid id, PackageService s, CancellationToken ct) => Results.Ok(await s.StepsAsync(id, ct)))
            .RequirePermission("core.extensions.read");

        admin.MapGet("/extensions", async (PackageService s, ExtensionRegistry registry, CancellationToken ct) =>
            {
                var loaded = registry.Extensions.ToDictionary(e => e.Manifest.Id, StringComparer.Ordinal);
                return Results.Ok((await s.ListExtensionsAsync(ct)).Select(e => new
                {
                    extension = e,
                    loadedInProcess = loaded.TryGetValue(e.Id, out var l) && l.Loaded,
                    loadError = loaded.TryGetValue(e.Id, out var le) ? le.Error : null,
                }));
            })
            .RequirePermission("core.extensions.read");
        admin.MapPost("/extensions/{id}/enable", (string id, PackageService s, AccessContext access) => ToggleAsync(id, true, s, access));
        admin.MapPost("/extensions/{id}/disable", (string id, PackageService s, AccessContext access) => ToggleAsync(id, false, s, access));
    }

    private static async Task RequireReauthenticatedAsync(AccessContext access, string permission)
    {
        await access.RequireAsync(permission, null);
        if (!await access.RecentlyReauthenticatedAsync())
        {
            throw new ReauthenticationRequiredException();
        }
    }

    private static async Task<IResult> ToggleAsync(string id, bool enable, PackageService s, AccessContext access)
    {
        var kind = await s.ExtensionKindAsync(id, access.Aborted) ?? throw new NotFoundException();
        await access.RequireAsync($"core.packages.{kind}.disable", null);
        return Results.Ok(new { messages = await s.SetEnabledAsync(id, enable, access.Actor, access.Aborted) });
    }

    /// <summary>Behörighet, CSRF (middleware) och storleksgräns kontrolleras innan paketet streamas till karantän.</summary>
    private static async Task<IResult> UploadAsync(string kind, HttpContext http, AccessContext access, PackageService s, IOptions<PackageLimits> limits)
    {
        if (!Kinds.Contains(kind))
        {
            throw new NotFoundException();
        }

        await access.RequireAsync($"core.packages.{kind}.upload", null);
        if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
        {
            limit.MaxRequestBodySize = limits.Value.MaxCompressedBytes + (64 * 1024);
        }

        if (!MediaTypeHeaderValue.TryParse(http.Request.ContentType, out var mediaType) || mediaType.Boundary.Length == 0)
        {
            throw ValidationException.For("file", "Skicka paketet som multipart/form-data.");
        }

        var reader = new MultipartReader(HeaderUtilities.RemoveQuotes(mediaType.Boundary).Value!, http.Request.Body);
        while (await reader.ReadNextSectionAsync(access.Aborted) is { } section)
        {
            if (ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var d) && (d.FileName.HasValue || d.FileNameStar.HasValue))
            {
                var name = HeaderUtilities.RemoveQuotes(d.FileNameStar.HasValue ? d.FileNameStar : d.FileName).Value!;
                return Results.Ok(await s.UploadAsync(kind, name, section.Body, access.ActorKey, access.Actor, access.Aborted));
            }
        }

        throw ValidationException.For("file", "Inget paket skickades.");
    }
}

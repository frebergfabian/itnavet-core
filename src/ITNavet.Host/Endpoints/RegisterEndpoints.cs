using System.Text.Json;
using ITNavet.Core.Common;
using ITNavet.Core.Security;
using ITNavet.Host.Security;
using ITNavet.Infrastructure.Registers;
using ITNavet.Infrastructure.Security;

namespace ITNavet.Host.Endpoints;

public sealed record CreateOrganisationRequest(string? Name, string? Kind, string? OrganisationNumber);

public sealed record UpdateOrganisationRequest(string? Name, string? OrganisationNumber, bool IsActive);

public sealed record CreateUnitRequest(Guid OrganisationId, Guid? ParentId, string? Name, string? Code);

public sealed record UpdateUnitRequest(string? Name, string? Code, bool IsActive);

public sealed record MoveUnitRequest(Guid? ParentId, bool Preview);

public sealed record CreatePlaceRequest(Guid? ParentId, string? Kind, string? Name, Guid? OrganisationId);

public sealed record UpdatePlaceRequest(string? Name, bool IsActive);

public sealed record CreatePersonRequest(string? DisplayName, string? Email, string? Phone, Guid HomeOrganisationId, Guid? HomeUnitId);

public sealed record ImportPeopleRequest(string? Source, IReadOnlyList<PersonImportRow>? People);

/// <summary>
/// Gemensamma grundregister. Varje objekt bär en ansvarig organisation; läsning och ändring
/// prövas mot den med samma beslutslogik. Objekt i en organisation utan läsrätt svarar 404.
/// </summary>
internal static class RegisterEndpoints
{
    private static readonly HashSet<string> PersonUpdatableFields = new(StringComparer.Ordinal) { "displayName", "email", "phone", "isActive" };

    public static void MapRegisterEndpoints(this IEndpointRouteBuilder app)
    {
        var orgs = app.MapGroup("/api/v1/organisations").WithTags("Organisationer");
        orgs.MapGet("/", async (AccessContext access, OrganisationStore store, CancellationToken ct) =>
                Results.Ok(await store.ListAsync(await access.GrantsForListingAsync(CorePermissions.OrganisationsRead), ct)))
            .RequirePermissionInAnyScope(CorePermissions.OrganisationsRead);
        orgs.MapGet("/{id:guid}", async (Guid id, AccessContext access, OrganisationStore store, HttpContext http, CancellationToken ct) =>
            {
                await access.RequireAsync(CorePermissions.OrganisationsRead, new ResourceContext(id), hideAsNotFound: true);
                var org = await store.GetAsync(id, ct) ?? throw new NotFoundException();
                Versioning.SetETag(http, org.Version);
                return Results.Ok(org);
            })
            .RequirePermissionInAnyScope(CorePermissions.OrganisationsRead);
        orgs.MapPost("/", async (CreateOrganisationRequest r, AccessContext access, OrganisationStore store, CancellationToken ct) =>
                Results.Ok(await store.CreateAsync(r.Name ?? "", r.Kind ?? "", r.OrganisationNumber, access.Actor, ct)))
            .RequirePermission(CorePermissions.OrganisationsManage);
        orgs.MapPut("/{id:guid}", async (Guid id, UpdateOrganisationRequest r, AccessContext access, OrganisationStore store, HttpContext http, CancellationToken ct) =>
            {
                var org = await store.UpdateAsync(id, Versioning.RequireIfMatch(http), r.Name ?? "", r.OrganisationNumber, r.IsActive, access.Actor, ct);
                Versioning.SetETag(http, org.Version);
                return Results.Ok(org);
            })
            .RequirePermission(CorePermissions.OrganisationsManage);

        var units = app.MapGroup("/api/v1/organisation-units").WithTags("Organisationer");
        units.MapGet("/", async (Guid organisationId, AccessContext access, OrganisationStore store, CancellationToken ct) =>
            {
                var grants = await access.GrantsForListingAsync(CorePermissions.OrganisationsRead);
                var all = await store.ListUnitsAsync(organisationId, ct);
                return Results.Ok(all.Where(u => AccessRules.Decide(grants,
                    new ResourceContext(u.OrganisationId, u.Id, MySqlGrantSource.ParsePath(u.Path))).Allowed));
            })
            .RequirePermissionInAnyScope(CorePermissions.OrganisationsRead);
        units.MapPost("/", async (CreateUnitRequest r, AccessContext access, OrganisationStore store, CancellationToken ct) =>
            {
                await access.RequireAsync(CorePermissions.OrganisationsManage, new ResourceContext(r.OrganisationId, r.ParentId));
                return Results.Ok(await store.CreateUnitAsync(r.OrganisationId, r.ParentId, r.Name ?? "", r.Code, access.Actor, ct));
            })
            .RequirePermissionInAnyScope(CorePermissions.OrganisationsManage);
        units.MapPut("/{id:guid}", async (Guid id, UpdateUnitRequest r, AccessContext access, OrganisationStore store, HttpContext http, CancellationToken ct) =>
            {
                var unit = await store.GetUnitAsync(id, ct) ?? throw new NotFoundException();
                await access.RequireAsync(CorePermissions.OrganisationsManage, new ResourceContext(unit.OrganisationId, unit.Id), hideAsNotFound: true);
                var updated = await store.UpdateUnitAsync(id, Versioning.RequireIfMatch(http), r.Name ?? "", r.Code, r.IsActive, access.Actor, ct);
                Versioning.SetETag(http, updated.Version);
                return Results.Ok(updated);
            })
            .RequirePermissionInAnyScope(CorePermissions.OrganisationsManage);

        // Flytt kräver förvaltningsrätt för hela organisationen eftersom ärvda rättigheter ändras.
        units.MapPost("/{id:guid}/move", async (Guid id, MoveUnitRequest r, AccessContext access, OrganisationStore store, HttpContext http, CancellationToken ct) =>
            {
                var unit = await store.GetUnitAsync(id, ct) ?? throw new NotFoundException();
                await access.RequireAsync(CorePermissions.OrganisationsManage, new ResourceContext(unit.OrganisationId), hideAsNotFound: true);
                var impacts = await store.MoveUnitAsync(id, Versioning.RequireIfMatch(http), r.ParentId, !r.Preview, access.Actor, ct);
                return Results.Ok(new { applied = !r.Preview, impacts });
            })
            .RequirePermissionInAnyScope(CorePermissions.OrganisationsManage);

        var places = app.MapGroup("/api/v1/places").WithTags("Platser");
        places.MapGet("/", async (Guid? parentId, AccessContext access, OrganisationStore store, CancellationToken ct) =>
                Results.Ok(await store.ListPlacesAsync(await access.GrantsForListingAsync(CorePermissions.PlacesRead), parentId, ct)))
            .RequirePermissionInAnyScope(CorePermissions.PlacesRead);
        places.MapPost("/", async (CreatePlaceRequest r, AccessContext access, OrganisationStore store, CancellationToken ct) =>
            {
                await access.RequireAsync(CorePermissions.PlacesManage, r.OrganisationId is { } o ? new ResourceContext(o) : null);
                return Results.Ok(await store.CreatePlaceAsync(r.ParentId, r.Kind ?? "", r.Name ?? "", r.OrganisationId, ct));
            })
            .RequirePermissionInAnyScope(CorePermissions.PlacesManage);
        places.MapPut("/{id:guid}", async (Guid id, UpdatePlaceRequest r, AccessContext access, OrganisationStore store, HttpContext http, CancellationToken ct) =>
            {
                var place = await store.GetPlaceAsync(id, ct) ?? throw new NotFoundException();
                await access.RequireAsync(CorePermissions.PlacesManage, place.OrganisationId is { } o ? new ResourceContext(o) : null, hideAsNotFound: true);
                return Results.Ok(await store.UpdatePlaceAsync(id, Versioning.RequireIfMatch(http), r.Name ?? "", r.IsActive, ct));
            })
            .RequirePermissionInAnyScope(CorePermissions.PlacesManage);

        var people = app.MapGroup("/api/v1/people").WithTags("Personer");
        people.MapGet("/", async (string? q, int? page, int? pageSize, AccessContext access, PersonStore store, CancellationToken ct) =>
                Results.Ok(await store.SearchAsync(await access.GrantsForListingAsync(CorePermissions.PeopleRead), q, PageRequest.Create(page, pageSize), ct)))
            .RequirePermissionInAnyScope(CorePermissions.PeopleRead);
        people.MapGet("/{id:guid}", async (Guid id, AccessContext access, PersonStore store, HttpContext http, CancellationToken ct) =>
            {
                var person = await store.GetAsync(id, ct) ?? throw new NotFoundException();
                await access.RequireAsync(CorePermissions.PeopleRead, Context(person), hideAsNotFound: true);
                Versioning.SetETag(http, person.Version);
                return Results.Ok(person);
            })
            .RequirePermissionInAnyScope(CorePermissions.PeopleRead);
        people.MapPost("/", async (CreatePersonRequest r, AccessContext access, PersonStore store, CancellationToken ct) =>
            {
                await access.RequireAsync(CorePermissions.PeopleManage, new ResourceContext(r.HomeOrganisationId, r.HomeUnitId));
                return Results.Ok(await store.CreateAsync(r.DisplayName ?? "", r.Email, r.Phone, r.HomeOrganisationId, r.HomeUnitId, ct));
            })
            .RequirePermissionInAnyScope(CorePermissions.PeopleManage);

        // Endast uttryckligt tillåtna fält; okända fält avvisas (skydd mot mass assignment).
        people.MapPut("/{id:guid}", async (Guid id, JsonElement body, AccessContext access, PersonStore store, HttpContext http, CancellationToken ct) =>
            {
                var person = await store.GetAsync(id, ct) ?? throw new NotFoundException();
                await access.RequireAsync(CorePermissions.PeopleRead, Context(person), hideAsNotFound: true);
                await access.RequireAsync(CorePermissions.PeopleManage, Context(person));
                if (body.ValueKind != JsonValueKind.Object)
                {
                    throw ValidationException.For("body", "Ange ett JSON-objekt.");
                }

                var changes = new Dictionary<string, object?>(StringComparer.Ordinal);
                foreach (var prop in body.EnumerateObject())
                {
                    if (!PersonUpdatableFields.Contains(prop.Name))
                    {
                        throw ValidationException.For(prop.Name, "Fältet kan inte ändras här.");
                    }

                    changes[prop.Name] = prop.Value.ValueKind switch
                    {
                        JsonValueKind.String => prop.Value.GetString(),
                        JsonValueKind.True => true,
                        JsonValueKind.False => false,
                        JsonValueKind.Null => null,
                        _ => throw ValidationException.For(prop.Name, "Ogiltigt värde."),
                    };
                }

                var updated = await store.UpdateAsync(id, Versioning.RequireIfMatch(http), changes, ct);
                Versioning.SetETag(http, updated.Version);
                return Results.Ok(updated);
            })
            .RequirePermissionInAnyScope(CorePermissions.PeopleManage);
        people.MapPost("/import", async (ImportPeopleRequest r, PersonStore store, CancellationToken ct) =>
            {
                if (r.People is null || r.People.Count > 5000)
                {
                    throw ValidationException.For("people", "Ange 1–5000 personer per anrop.");
                }

                return Results.Ok(await store.ImportAsync(r.Source ?? "", r.People, ct));
            })
            .RequirePermission("core.people.import");
    }

    private static ResourceContext Context(Person p) => new(p.HomeOrganisationId, p.HomeUnitId, null, null, p.Id);
}

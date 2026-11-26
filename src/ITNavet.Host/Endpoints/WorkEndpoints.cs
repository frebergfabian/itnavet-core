using System.Globalization;
using System.Text;
using ITNavet.Core.Audit;
using ITNavet.Core.Cases;
using ITNavet.Core.Common;
using ITNavet.Core.Security;
using ITNavet.Host.Security;
using ITNavet.Infrastructure.Registers;
using ITNavet.Infrastructure.Security;
using ITNavet.Infrastructure.Work;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;

namespace ITNavet.Host.Endpoints;

public sealed record CreateCaseRequest(
    Guid OrganisationId, Guid? OrganisationUnitId, string? TypeKey, string? Title, string? Description,
    Guid? AssigneeUserId, Guid? PersonId, Guid? PlaceId);

public sealed record UpdateCaseRequest(string? Title, string? Description, Guid? AssigneeUserId, bool ClearAssignee, Guid? PersonId, Guid? PlaceId);

public sealed record ChangeStatusRequest(string? Status, string? Resolution);

public sealed record CommentRequest(string? Body, string? Format, bool Internal);

public sealed record CaseResponse(CaseDetail Case, IReadOnlyList<CaseStatusDef> AllowedNextStatuses, bool CanUpdate, bool CanReadInternal);

/// <summary>
/// Gemensamma arbetsfunktioner: ärenden, kommentarer, bilagor, notifieringar, sökning och
/// registerutdrag. Alla vägar använder samma beslutslogik och samma resurskontext.
/// </summary>
internal static class WorkEndpoints
{
    public static void MapWorkEndpoints(this IEndpointRouteBuilder app)
    {
        var cases = app.MapGroup("/api/v1/cases").WithTags("Ärenden").RequireAuthorization();
        cases.MapGet("/types", async (CaseStore store, CancellationToken ct) => Results.Ok(await store.GetTypesAsync(ct)));
        cases.MapGet("/", ListCasesAsync);
        cases.MapPost("/", CreateCaseAsync);
        cases.MapGet("/export", ExportCasesAsync);
        cases.MapGet("/{id:guid}", GetCaseAsync);
        cases.MapPut("/{id:guid}", UpdateCaseAsync);
        cases.MapPost("/{id:guid}/status", ChangeStatusAsync);
        cases.MapGet("/{id:guid}/history", async (Guid id, AccessContext access, CaseStore store) =>
        {
            await LoadReadableCaseAsync(id, access, store);
            return Results.Ok(await store.GetHistoryAsync(id, access.Aborted));
        });

        var resources = app.MapGroup("/api/v1/resources/{resourceId:guid}").WithTags("Kommentarer och bilagor").RequireAuthorization();
        resources.MapGet("/comments", ListCommentsAsync);
        resources.MapPost("/comments", AddCommentAsync);
        resources.MapPut("/comments/{commentId:guid}", EditCommentAsync);
        resources.MapGet("/attachments", async (Guid resourceId, AccessContext access, ResourceRegistry registry, AttachmentService attachments) =>
        {
            await ReadableResourceAsync(resourceId, access, registry);
            return Results.Ok(await attachments.ListAsync(resourceId, access.Aborted));
        });
        resources.MapPost("/attachments", UploadAsync);
        resources.MapGet("/attachments/{attachmentId:guid}/content", DownloadAsync);
        resources.MapDelete("/attachments/{attachmentId:guid}", async (Guid resourceId, Guid attachmentId, AccessContext access, ResourceRegistry registry, AttachmentService attachments) =>
        {
            var r = await ReadableResourceAsync(resourceId, access, registry);
            await access.RequireAsync(r.WritePermission, r.Context);
            await attachments.DeleteAsync(resourceId, attachmentId, access.Aborted);
            return Results.NoContent();
        });

        var notifications = app.MapGroup("/api/v1/notifications").WithTags("Notifieringar").RequireAuthorization();
        notifications.MapGet("/", ListNotificationsAsync);
        notifications.MapPost("/{id:guid}/read", async (Guid id, AccessContext access, NotificationStore store) =>
            await store.MarkReadAsync(access.UserId, id, access.Aborted) ? Results.NoContent() : Results.NotFound());
        notifications.MapPost("/read-all", async (AccessContext access, NotificationStore store) =>
        {
            await store.MarkReadAsync(access.UserId, null, access.Aborted);
            return Results.NoContent();
        });

        app.MapGet("/api/v1/search", SearchAsync).WithTags("Sökning").RequireAuthorization();

        var admin = app.MapGroup("/api/v1/admin").WithTags("Dataskydd och drift").RequireAdmin();
        admin.MapGet("/people/{id:guid}/export", async (Guid id, AccessContext access, PersonDataExport export, IAuditWriter audit) =>
            {
                var result = await export.ExportAsync(id, access.Principal, access.Aborted);
                await audit.WriteAsync(access.Actor.Event(AccessAuditOperations.PersonExported, "core.person", id.ToString()), access.Aborted);
                return Results.Ok(result);
            })
            .RequirePermission(CorePermissions.PrivacyExport);
        admin.MapGet("/jobs", async (string? status, int? limit, JobQueue jobs, CancellationToken ct) =>
                Results.Ok(await jobs.ListAsync(status, limit ?? 50, ct)))
            .RequirePermission(CorePermissions.JobsRead);
    }

    // ---- Ärenden ----

    private static async Task<IReadOnlyDictionary<string, IReadOnlyList<MatchingGrant>>> ReadGrantsByTypeAsync(AccessContext access, CaseStore store)
    {
        var result = new Dictionary<string, IReadOnlyList<MatchingGrant>>(StringComparer.Ordinal);
        foreach (var type in await store.GetTypesAsync(access.Aborted))
        {
            if (await access.GrantsIfAnyAsync(type.ReadPermission) is { } grants)
            {
                result[type.TypeKey] = grants;
            }
        }

        return result;
    }

    private static async Task<IResult> ListCasesAsync(
        string? q, string? status, bool? open, bool? assignedToMe, Guid? organisationId, string? sort, int? page, int? pageSize,
        AccessContext access, CaseStore store)
    {
        var grants = await ReadGrantsByTypeAsync(access, store);
        if (grants.Count == 0)
        {
            throw new ForbiddenException();
        }

        var query = new CaseQuery(q, status, open, assignedToMe == true ? access.UserId : null, organisationId, sort ?? "updated", PageRequest.Create(page, pageSize));
        return Results.Ok(await store.SearchAsync(grants, query, access.Aborted));
    }

    /// <summary>CSV-export av samma filtrerade lista. Celler som kan tolkas som formler neutraliseras.</summary>
    private static async Task<IResult> ExportCasesAsync(string? q, string? status, bool? open, AccessContext access, CaseStore store, IAuditWriter audit)
    {
        if (await access.GrantsIfAnyAsync(CorePermissions.CasesExport) is null)
        {
            throw new ForbiddenException();
        }

        var grants = await ReadGrantsByTypeAsync(access, store);
        if (grants.Count == 0)
        {
            throw new ForbiddenException();
        }

        var sb = new StringBuilder("Ärendenummer;Titel;Status;Skapat;Ändrat\n");
        var total = 0;
        for (var p = 1; p <= 100; p++)
        {
            var result = await store.SearchAsync(grants, new CaseQuery(q, status, open, null, null, "number", PageRequest.Create(p, 100)), access.Aborted);
            foreach (var c in result.Items)
            {
                sb.Append(CultureInfo.InvariantCulture,
                    $"{Csv(c.CaseNumber)};{Csv(c.Title)};{Csv(c.StatusLabel)};{c.CreatedAt:O};{c.UpdatedAt:O}\n");
            }

            total += result.Items.Count;
            if (result.Items.Count < 100)
            {
                break;
            }
        }

        await audit.WriteAsync(access.Actor.Event("data.export", "core.case", null,
            new Dictionary<string, string?> { ["rows"] = total.ToString(CultureInfo.InvariantCulture), ["format"] = "csv" }), access.Aborted);
        return Results.File(Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(sb.ToString())).ToArray(), "text/csv; charset=utf-8", "arenden.csv");
    }

    private static string Csv(string value)
    {
        var v = value.Length > 0 && "=+-@\t\r".Contains(value[0], StringComparison.Ordinal) ? "'" + value : value;
        return $"\"{v.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
    }

    private static async Task<IResult> CreateCaseAsync(
        CreateCaseRequest r, HttpContext http, AccessContext access, CaseStore store, PersonStore people, IAccessEvaluator evaluator)
    {
        var type = await store.GetTypeAsync(r.TypeKey ?? "core.case", access.Aborted);
        await access.RequireAsync(type.CreatePermission, new ResourceContext(r.OrganisationId, r.OrganisationUnitId, null, type.ModuleId));

        if (r.PersonId is { } personId)
        {
            var person = await people.GetAsync(personId, access.Aborted) ?? throw ValidationException.For("personId", "Personen finns inte.");
            if (!await access.CanAsync(CorePermissions.PeopleRead, new ResourceContext(person.HomeOrganisationId, person.HomeUnitId, null, null, person.Id)))
            {
                throw ValidationException.For("personId", "Personen finns inte.");
            }
        }

        if (r.AssigneeUserId is { } assignee && !(await evaluator.EvaluateAsync(PrincipalRef.User(assignee), type.ReadPermission,
                new ResourceContext(r.OrganisationId, r.OrganisationUnitId, null, type.ModuleId), access.Aborted)).Allowed)
        {
            throw ValidationException.For("assigneeUserId", "Den ansvarige saknar läsrätt till ärenden i organisationen.");
        }

        var key = http.Request.Headers["Idempotency-Key"].ToString();
        var created = await store.CreateAsync(
            new NewCase(r.OrganisationId, r.OrganisationUnitId, type.TypeKey, r.Title ?? "", r.Description, r.AssigneeUserId, null, r.PersonId, r.PlaceId,
                string.IsNullOrWhiteSpace(key) ? null : key),
            access.ActorKey, access.Aborted);
        Versioning.SetETag(http, created.Case.Version);
        return created.Replayed ? Results.Ok(created.Case) : Results.Created($"/api/v1/cases/{created.Case.Id}", created.Case);
    }

    private static async Task<(CaseDetail Case, CaseTypeDefinition Type)> LoadReadableCaseAsync(Guid id, AccessContext access, CaseStore store)
    {
        var c = await store.GetAsync(id, access.Aborted) ?? throw new NotFoundException();
        var type = await store.GetTypeAsync(c.TypeKey, access.Aborted);
        await access.RequireAsync(type.ReadPermission, CaseStore.Context(c), hideAsNotFound: true);
        return (c, type);
    }

    private static async Task<IResult> GetCaseAsync(Guid id, HttpContext http, AccessContext access, CaseStore store)
    {
        var (c, type) = await LoadReadableCaseAsync(id, access, store);
        Versioning.SetETag(http, c.Version);
        var canUpdate = await access.CanAsync(type.UpdatePermission, CaseStore.Context(c));
        var next = canUpdate
            ? type.From(c.StatusKey).Select(t => type.Statuses.First(s => s.StatusKey == t.To)).ToList()
            : [];
        return Results.Ok(new CaseResponse(c, next, canUpdate, await access.CanAsync(CorePermissions.CommentsInternal, CaseStore.Context(c))));
    }

    private static async Task<IResult> UpdateCaseAsync(Guid id, UpdateCaseRequest r, HttpContext http, AccessContext access, CaseStore store, IAccessEvaluator evaluator)
    {
        var (c, type) = await LoadReadableCaseAsync(id, access, store);
        await access.RequireAsync(type.UpdatePermission, CaseStore.Context(c));
        if (r.AssigneeUserId is { } assignee && assignee != c.AssigneeUserId &&
            !(await evaluator.EvaluateAsync(PrincipalRef.User(assignee), type.ReadPermission, CaseStore.Context(c), access.Aborted)).Allowed)
        {
            throw ValidationException.For("assigneeUserId", "Den ansvarige saknar läsrätt till ärendet.");
        }

        var updated = await store.UpdateAsync(id, Versioning.RequireIfMatch(http),
            new CaseUpdate(r.Title, r.Description, r.AssigneeUserId, r.ClearAssignee, r.PersonId, r.PlaceId), access.ActorKey, access.Aborted);
        Versioning.SetETag(http, updated.Version);
        return Results.Ok(updated);
    }

    private static async Task<IResult> ChangeStatusAsync(Guid id, ChangeStatusRequest r, HttpContext http, AccessContext access, CaseStore store)
    {
        var (c, type) = await LoadReadableCaseAsync(id, access, store);
        await access.RequireAsync(type.UpdatePermission, CaseStore.Context(c));
        var updated = await store.ChangeStatusAsync(id, Versioning.RequireIfMatch(http), r.Status ?? "", r.Resolution, access.ActorKey, access.Aborted);
        Versioning.SetETag(http, updated.Version);
        return Results.Ok(updated);
    }

    // ---- Kommentarer ----

    private static async Task<RegisteredResource> ReadableResourceAsync(Guid resourceId, AccessContext access, ResourceRegistry registry)
    {
        var r = await registry.GetAsync(resourceId, access.Aborted) ?? throw new NotFoundException();
        await access.RequireAsync(r.ReadPermission, r.Context, hideAsNotFound: true);
        return r;
    }

    private static async Task<IResult> ListCommentsAsync(Guid resourceId, AccessContext access, ResourceRegistry registry, CommentStore comments)
    {
        var r = await ReadableResourceAsync(resourceId, access, registry);
        var internalAllowed = await access.CanAsync(CorePermissions.CommentsInternal, r.Context);
        return Results.Ok(await comments.ListAsync(resourceId, internalAllowed, access.Aborted));
    }

    private static async Task<IResult> AddCommentAsync(Guid resourceId, CommentRequest body, AccessContext access, ResourceRegistry registry, CommentStore comments)
    {
        var r = await ReadableResourceAsync(resourceId, access, registry);
        await access.RequireAsync(r.WritePermission, r.Context);
        if (body.Internal)
        {
            await access.RequireAsync(CorePermissions.CommentsInternal, r.Context);
        }

        return Results.Ok(await comments.AddAsync(resourceId, access.ActorKey, body.Body ?? "", body.Format ?? "text", body.Internal, access.Aborted));
    }

    private static async Task<IResult> EditCommentAsync(
        Guid resourceId, Guid commentId, CommentRequest body, HttpContext http, AccessContext access, ResourceRegistry registry, CommentStore comments)
    {
        var r = await ReadableResourceAsync(resourceId, access, registry);
        await access.RequireAsync(r.WritePermission, r.Context);
        var existing = (await comments.ListAsync(resourceId, await access.CanAsync(CorePermissions.CommentsInternal, r.Context), access.Aborted))
            .FirstOrDefault(x => x.Id == commentId) ?? throw new NotFoundException();
        return Results.Ok(await comments.EditAsync(resourceId, existing.Id, Versioning.RequireIfMatch(http), access.ActorKey, body.Body ?? "", access.Aborted));
    }

    // ---- Bilagor ----

    /// <summary>
    /// Uppladdningen läses som en ström (multipart) utan buffring av hela filen i minnet.
    /// Behörighet kontrolleras innan något läses.
    /// </summary>
    private static async Task<IResult> UploadAsync(
        Guid resourceId, HttpContext http, AccessContext access, ResourceRegistry registry, AttachmentService attachments, IOptions<AttachmentOptions> options)
    {
        var r = await ReadableResourceAsync(resourceId, access, registry);
        await access.RequireAsync(r.WritePermission, r.Context);

        if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
        {
            limit.MaxRequestBodySize = options.Value.MaxBytes + (64 * 1024);
        }

        if (!MediaTypeHeaderValue.TryParse(http.Request.ContentType, out var mediaType) ||
            !mediaType.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase))
        {
            throw ValidationException.For("file", "Skicka filen som multipart/form-data.");
        }

        var boundary = HeaderUtilities.RemoveQuotes(mediaType.Boundary).Value;
        if (string.IsNullOrEmpty(boundary) || boundary.Length > 200)
        {
            throw ValidationException.For("file", "Ogiltig multipart-gräns.");
        }

        var reader = new MultipartReader(boundary, http.Request.Body);
        while (await reader.ReadNextSectionAsync(access.Aborted) is { } section)
        {
            if (ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var disposition) &&
                disposition.DispositionType.Equals("form-data") && !string.IsNullOrEmpty(disposition.FileName.Value ?? disposition.FileNameStar.Value))
            {
                var name = disposition.FileNameStar.Value ?? disposition.FileName.Value!;
                var view = await attachments.UploadAsync(resourceId, HeaderUtilities.RemoveQuotes(name).Value!, section.Body, access.ActorKey, access.Aborted);
                return Results.Ok(view);
            }
        }

        throw ValidationException.For("file", "Ingen fil skickades.");
    }

    /// <summary>
    /// Hämtning: åtkomst prövas på den kopplade resursen vid varje hämtning. Svaret är alltid en
    /// nedladdning (Content-Disposition: attachment) i en sandlåda, aldrig en sida som visas inline.
    /// </summary>
    private static async Task<IResult> DownloadAsync(
        Guid resourceId, Guid attachmentId, HttpContext http, AccessContext access, ResourceRegistry registry, AttachmentService attachments)
    {
        await ReadableResourceAsync(resourceId, access, registry);
        var file = await attachments.OpenAsync(resourceId, attachmentId, access.Aborted) ?? throw new NotFoundException();
        http.Response.Headers.ContentSecurityPolicy = "sandbox; default-src 'none'";
        http.Response.Headers.XContentTypeOptions = "nosniff";
        http.Response.Headers.CacheControl = "no-store";
        return Results.File(file.Path, file.View.ContentType, file.View.OriginalName, enableRangeProcessing: false);
    }

    // ---- Notifieringar och sökning ----

    /// <summary>Notifieringar vars resurs mottagaren inte längre får läsa visas inte.</summary>
    private static async Task<IResult> ListNotificationsAsync(bool? unreadOnly, AccessContext access, NotificationStore store, CaseStore cases)
    {
        var all = await store.ListAsync(access.UserId, unreadOnly == true, access.Aborted);
        var visible = new List<NotificationView>();
        foreach (var n in all)
        {
            if (n.ResourceId is null)
            {
                visible.Add(n);
                continue;
            }

            var c = await cases.GetAsync(n.ResourceId.Value, access.Aborted);
            if (c is not null && await access.CanAsync((await cases.GetTypeAsync(c.TypeKey, access.Aborted)).ReadPermission, CaseStore.Context(c)))
            {
                visible.Add(n);
            }
        }

        return Results.Ok(visible);
    }

    private static async Task<IResult> SearchAsync(string? q, AccessContext access, CaseStore cases, SearchService search)
    {
        var caseGrants = await ReadGrantsByTypeAsync(access, cases);
        var peopleGrants = await access.GrantsIfAnyAsync(CorePermissions.PeopleRead);
        return Results.Ok(await search.SearchAsync(q ?? "", caseGrants, peopleGrants, access.Aborted));
    }
}

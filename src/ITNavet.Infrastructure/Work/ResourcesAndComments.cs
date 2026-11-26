using Dapper;
using ITNavet.Core.Common;
using ITNavet.Core.Security;
using ITNavet.Infrastructure.Data;
using Markdig;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace ITNavet.Infrastructure.Work;

/// <summary>En registrerad resurs med sin typs rättigheter. Typen kommer alltid från registret.</summary>
public sealed record RegisteredResource(Guid Id, string ResourceType, Guid OrganisationId, Guid? OrganisationUnitId, string? ModuleId, string ReadPermission, string WritePermission)
{
    public ResourceContext Context => new(OrganisationId, OrganisationUnitId, null, ModuleId, Id);
}

/// <summary>
/// Resursregistret. Kommentarer och bilagor kan bara knytas till registrerade resurser, och
/// behörigheten prövas mot resursens organisation med resurstypens permissions.
/// </summary>
public sealed class ResourceRegistry
{
    private readonly IDbConnectionFactory _db;

    public ResourceRegistry(IDbConnectionFactory db)
    {
        DapperConfiguration.EnsureConfigured();
        _db = db;
    }

    public async Task<RegisteredResource?> GetAsync(Guid id, CancellationToken ct)
    {
        await using var c = await _db.OpenAsync(ct);
        return await c.QuerySingleOrDefaultAsync<RegisteredResource>(
            """
            SELECT r.id AS Id, r.resource_type AS ResourceType, r.organisation_id AS OrganisationId, r.organisation_unit_id AS OrganisationUnitId,
                   r.module_id AS ModuleId, t.read_permission AS ReadPermission, t.write_permission AS WritePermission
            FROM core_resource r JOIN core_resource_type t ON t.type_key = r.resource_type WHERE r.id = @id
            """, new { id });
    }

    /// <summary>Registrerar en modulresurs. Typen måste vara registrerad av samma komponent.</summary>
    public async Task<Guid> RegisterAsync(string resourceType, string ownerComponent, Guid organisationId, Guid? unitId, string? moduleId, CancellationToken ct)
    {
        await using var c = await _db.OpenAsync(ct);
        var owner = await c.ExecuteScalarAsync<string?>("SELECT owner_component FROM core_resource_type WHERE type_key = @resourceType", new { resourceType });
        if (owner != ownerComponent)
        {
            throw new ForbiddenException("Resurstypen tillhör inte komponenten.");
        }

        var id = Guid.NewGuid();
        await c.ExecuteAsync(
            "INSERT INTO core_resource (id, resource_type, organisation_id, organisation_unit_id, module_id, created_at) VALUES (@id, @resourceType, @organisationId, @unitId, @moduleId, UTC_TIMESTAMP(6))",
            new { id, resourceType, organisationId, unitId, moduleId });
        return id;
    }
}

public sealed record CommentView(Guid Id, string Author, string? AuthorName, string Body, string Format, string? BodyHtml, bool IsInternal, DateTime CreatedAt, DateTime? EditedAt, int Version);

/// <summary>
/// Kommentarer på registrerade resurser. Författaren tas från serveridentiteten. Interna
/// kommentarer kräver core.comments.internal både för att läsas och skrivas – samma regel gäller
/// notifieringar och exporter. Redigering sparar tidigare version.
/// </summary>
public sealed class CommentStore
{
    private readonly IDbConnectionFactory _db;
    private readonly TimeProvider _time;

    public CommentStore(IDbConnectionFactory db, TimeProvider time)
    {
        DapperConfiguration.EnsureConfigured();
        _db = db;
        _time = time;
    }

    public async Task<IReadOnlyList<CommentView>> ListAsync(Guid resourceId, bool includeInternal, CancellationToken ct)
    {
        await using var c = await _db.OpenAsync(ct);
        var rows = await c.QueryAsync<(Guid Id, string Author, string? AuthorName, string Body, string Format, bool IsInternal, DateTime CreatedAt, DateTime? EditedAt, int Version)>(
            """
            SELECT m.id, m.author, u.display_name, m.body, m.format, m.is_internal, m.created_at, m.edited_at, m.version
            FROM core_comment m LEFT JOIN core_user u ON CONCAT('user:', u.id) = m.author
            WHERE m.resource_id = @resourceId AND (@includeInternal OR m.is_internal = 0)
            ORDER BY m.created_at, m.id LIMIT 1000
            """, new { resourceId, includeInternal });
        return rows.Select(r => new CommentView(r.Id, r.Author, r.AuthorName, r.Body, r.Format,
            r.Format == "markdown" ? SafeMarkdown.ToHtml(r.Body) : null, r.IsInternal, r.CreatedAt, r.EditedAt, r.Version)).ToList();
    }

    public async Task<CommentView> AddAsync(Guid resourceId, string author, string body, string format, bool isInternal, CancellationToken ct)
    {
        body = Guard.Text(body, "body", 20000);
        if (format is not ("text" or "markdown"))
        {
            throw ValidationException.For("format", "Ange text eller markdown.");
        }

        var id = Guid.NewGuid();
        var now = _time.GetUtcNow().UtcDateTime;
        await using var c = await _db.OpenAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        await c.ExecuteAsync(
            "INSERT INTO core_comment (id, resource_id, author, body, format, is_internal, created_at) VALUES (@id, @resourceId, @author, @body, @format, @isInternal, @now)",
            new { id, resourceId, author, body, format, isInternal, now }, tx);
        await CaseStore.OutboxAsync(c, tx, "comment.added", resourceId, new { commentId = id, resourceId, isInternal, author }, now);
        await tx.CommitAsync(ct);
        return (await ListAsync(resourceId, true, ct)).Single(x => x.Id == id);
    }

    /// <summary>Endast författaren får redigera. Tidigare text sparas i core_comment_revision.</summary>
    public async Task<CommentView> EditAsync(Guid resourceId, Guid commentId, int version, string author, string body, CancellationToken ct)
    {
        body = Guard.Text(body, "body", 20000);
        var now = _time.GetUtcNow().UtcDateTime;
        await using var c = await _db.OpenAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        var current = await c.QuerySingleOrDefaultAsync<(string Author, string Body, int Version)?>(
            "SELECT author, body, version FROM core_comment WHERE id = @commentId AND resource_id = @resourceId FOR UPDATE", new { commentId, resourceId }, tx)
            ?? throw new NotFoundException();
        if (current.Author != author)
        {
            throw new ForbiddenException("Endast författaren kan redigera kommentaren.");
        }

        if (current.Version != version)
        {
            throw new ConcurrencyException();
        }

        await c.ExecuteAsync("INSERT INTO core_comment_revision (comment_id, body, replaced_at) VALUES (@commentId, @body, @now)",
            new { commentId, body = current.Body, now }, tx);
        await c.ExecuteAsync("UPDATE core_comment SET body = @body, edited_at = @now, version = version + 1 WHERE id = @commentId",
            new { commentId, body, now }, tx);
        await tx.CommitAsync(ct);
        return (await ListAsync(resourceId, true, ct)).Single(x => x.Id == commentId);
    }

    public async Task<IReadOnlyList<(string Body, DateTime ReplacedAt)>> RevisionsAsync(Guid commentId, CancellationToken ct)
    {
        await using var c = await _db.OpenAsync(ct);
        return (await c.QueryAsync<(string, DateTime)>(
            "SELECT body, replaced_at FROM core_comment_revision WHERE comment_id = @commentId ORDER BY id", new { commentId })).ToList();
    }
}

/// <summary>
/// Strikt sanerad Markdown: rå HTML avaktiveras, bilder tillåts inte (inga externa anrop) och
/// länkar får bara ha http, https eller mailto. Allt annat renderas som text.
/// </summary>
public static class SafeMarkdown
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder().DisableHtml().Build();

    public static string ToHtml(string markdown)
    {
        var document = Markdown.Parse(markdown, Pipeline);
        foreach (var link in document.Descendants<LinkInline>().ToList())
        {
            if (link.IsImage)
            {
                link.IsImage = false;
            }

            if (!IsSafeUrl(link.Url))
            {
                link.Url = "#";
            }
        }

        foreach (var auto in document.Descendants<AutolinkInline>().ToList())
        {
            if (!IsSafeUrl(auto.Url))
            {
                auto.Url = "#";
            }
        }

        using var writer = new StringWriter();
        var renderer = new Markdig.Renderers.HtmlRenderer(writer);
        Pipeline.Setup(renderer);
        renderer.Render(document);
        return writer.ToString();
    }

    public static bool IsSafeUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return false;
        }

        if (url.StartsWith('/') && !url.StartsWith("//", StringComparison.Ordinal) || url.StartsWith('#'))
        {
            return true;
        }

        return Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" or "mailto";
    }
}

using System.Text.Json;
using Dapper;
using ITNavet.Core.Common;
using ITNavet.Core.Security;
using ITNavet.Infrastructure.Data;
using ITNavet.Infrastructure.Registers;
using ITNavet.Infrastructure.Security;

namespace ITNavet.Infrastructure.Work;

public sealed record NotificationView(Guid Id, Guid? ResourceId, string Kind, string Title, DateTime CreatedAt, DateTime? ReadAt);

/// <summary>
/// Notifieringar i appen. Innehållet hålls generiskt (ärendenummer, inte titel eller beskrivning)
/// så att känsliga uppgifter inte kopieras. Behörighet kontrolleras när notifieringen skapas och
/// igen när den listas eller öppnas.
/// </summary>
public sealed class NotificationStore
{
    private readonly IDbConnectionFactory _db;
    private readonly TimeProvider _time;

    public NotificationStore(IDbConnectionFactory db, TimeProvider time)
    {
        DapperConfiguration.EnsureConfigured();
        _db = db;
        _time = time;
    }

    public async Task CreateAsync(Guid userId, Guid? resourceId, string kind, string title, CancellationToken ct)
    {
        await using var c = await _db.OpenAsync(ct);
        await c.ExecuteAsync(
            "INSERT INTO core_notification (id, user_id, resource_id, kind, title, created_at) VALUES (UUID(), @userId, @resourceId, @kind, @title, @now)",
            new { userId, resourceId, kind, title, now = _time.GetUtcNow().UtcDateTime });
    }

    public async Task<IReadOnlyList<NotificationView>> ListAsync(Guid userId, bool unreadOnly, CancellationToken ct)
    {
        await using var c = await _db.OpenAsync(ct);
        return (await c.QueryAsync<NotificationView>(
            """
            SELECT id AS Id, resource_id AS ResourceId, kind AS Kind, title AS Title, created_at AS CreatedAt, read_at AS ReadAt
            FROM core_notification WHERE user_id = @userId AND (@unreadOnly = 0 OR read_at IS NULL)
            ORDER BY created_at DESC LIMIT 100
            """, new { userId, unreadOnly })).ToList();
    }

    public async Task<bool> MarkReadAsync(Guid userId, Guid? id, CancellationToken ct)
    {
        await using var c = await _db.OpenAsync(ct);
        return await c.ExecuteAsync(
            "UPDATE core_notification SET read_at = @now WHERE user_id = @userId AND read_at IS NULL AND (@id IS NULL OR id = @id)",
            new { userId, id, now = _time.GetUtcNow().UtcDateTime }) > 0;
    }
}

/// <summary>Skapar notifieringar från outbox-händelser, efter kontroll av att mottagaren får se resursen.</summary>
public sealed class CaseNotificationSubscriber(
    NotificationStore notifications, CaseStore cases, ResourceRegistry resources, IAccessEvaluator evaluator) : IOutboxSubscriber
{
    public async Task HandleAsync(OutboxEvent outboxEvent, CancellationToken ct)
    {
        var e = outboxEvent;
        switch (e.EventType)
        {
            case "case.assigned" when Guid(e.Payload, "assignee") is { } assignee:
                await NotifyAsync(assignee, e.ResourceId!.Value, "case.assigned", $"Du har tilldelats ärende {Text(e.Payload, "caseNumber")}", null, ct);
                break;
            case "case.status_changed" when Guid(e.Payload, "assignee") is { } assignee:
                await NotifyAsync(assignee, e.ResourceId!.Value, "case.status_changed", $"Ärende {Text(e.Payload, "caseNumber")} har ny status", null, ct);
                break;
            case "comment.added":
                var resource = await resources.GetAsync(e.ResourceId!.Value, ct);
                if (resource?.ResourceType == "core.case" && await cases.GetAsync(resource.Id, ct) is { AssigneeUserId: { } owner } c &&
                    $"user:{owner}" != Text(e.Payload, "author"))
                {
                    var internalComment = e.Payload.GetProperty("isInternal").GetBoolean();
                    await NotifyAsync(owner, resource.Id, "comment.added", $"Ny kommentar i ärende {c.CaseNumber}",
                        internalComment ? "core.comments.internal" : null, ct);
                }

                break;
        }
    }

    private async Task NotifyAsync(Guid userId, Guid caseId, string kind, string title, string? extraPermission, CancellationToken ct)
    {
        var c = await cases.GetAsync(caseId, ct);
        if (c is null)
        {
            return;
        }

        var type = await cases.GetTypeAsync(c.TypeKey, ct);
        var principal = PrincipalRef.User(userId);
        if (!(await evaluator.EvaluateAsync(principal, type.ReadPermission, CaseStore.Context(c), ct)).Allowed)
        {
            return;
        }

        if (extraPermission is not null && !(await evaluator.EvaluateAsync(principal, extraPermission, CaseStore.Context(c), ct)).Allowed)
        {
            return;
        }

        await notifications.CreateAsync(userId, caseId, kind, title, ct);
    }

    private static System.Guid? Guid(JsonElement p, string name) =>
        p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && System.Guid.TryParse(v.GetString(), out var g) ? g : null;

    private static string Text(JsonElement p, string name) =>
        p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
}

public sealed record SearchHit(string Kind, Guid Id, string Title, string? Subtitle);

public sealed record SearchResult(int CaseTotal, int PeopleTotal, IReadOnlyList<SearchHit> Hits);

/// <summary>
/// Enkel sökning över registrerade resurser. Behörighetsfiltret läggs i SQL före COUNT och
/// LIMIT, så träffantal och resultat aldrig avslöjar dolda objekt. Snippet är bara titel/nummer.
/// </summary>
public sealed class SearchService(CaseStore cases, PersonStore people)
{
    public async Task<SearchResult> SearchAsync(
        string query,
        IReadOnlyDictionary<string, IReadOnlyList<MatchingGrant>> caseGrants,
        IReadOnlyList<MatchingGrant>? peopleGrants,
        CancellationToken ct)
    {
        var text = Guard.Text(query, "q", 100);
        if (text.Length < 2)
        {
            throw ValidationException.For("q", "Ange minst två tecken.");
        }

        var page = PageRequest.Create(1, 10);
        var caseResult = caseGrants.Count == 0
            ? new PageResult<CaseSummary>([], 0, 1, 10)
            : await cases.SearchAsync(caseGrants, new CaseQuery(text, null, null, null, null, "updated", page), ct);
        var peopleResult = peopleGrants is null
            ? new PageResult<Person>([], 0, 1, 10)
            : await people.SearchAsync(peopleGrants, text, page, ct);
        var hits = caseResult.Items.Select(c => new SearchHit("case", c.Id, $"{c.CaseNumber} {c.Title}", c.StatusLabel))
            .Concat(peopleResult.Items.Select(p => new SearchHit("person", p.Id, p.DisplayName, null))).ToList();
        return new SearchResult(caseResult.Total, peopleResult.Total, hits);
    }
}

/// <summary>Underlag för registerutdrag. Moduler bidrar via <see cref="IPersonDataContributor"/>.</summary>
public interface IPersonDataContributor
{
    string Component { get; }

    Task<object?> CollectAsync(Guid personId, PrincipalRef requester, CancellationToken ct);
}

/// <summary>
/// Sammanställer uppgifter om en person: personposten, kopplat konto (utan hemligheter), ärenden
/// som den begärande handläggaren får läsa och bidrag från registrerade moduler.
/// </summary>
public sealed class PersonDataExport(
    IDbConnectionFactory db, PersonStore people, CaseStore cases, IAccessEvaluator evaluator, IEnumerable<IPersonDataContributor> contributors)
{
    public async Task<object> ExportAsync(Guid personId, PrincipalRef requester, CancellationToken ct)
    {
        var person = await people.GetAsync(personId, ct) ?? throw new NotFoundException();
        await using var c = await db.OpenAsync(ct);
        var account = await c.QuerySingleOrDefaultAsync<(Guid Id, string UserName, string AccountKind, bool IsActive, DateTime CreatedAt)?>(
            "SELECT id, user_name, account_kind, is_active, created_at FROM core_user WHERE person_id = @personId", new { personId });
        var caseIds = (await c.QueryAsync<Guid>("SELECT id FROM core_case WHERE person_id = @personId", new { personId })).ToList();
        var visibleCases = new List<object>();
        var hidden = 0;
        foreach (var id in caseIds)
        {
            var detail = await cases.GetAsync(id, ct);
            var type = await cases.GetTypeAsync(detail!.TypeKey, ct);
            if ((await evaluator.EvaluateAsync(requester, type.ReadPermission, CaseStore.Context(detail), ct)).Allowed)
            {
                visibleCases.Add(new { detail.CaseNumber, detail.Title, detail.StatusLabel, detail.CreatedAt, detail.ClosedAt });
            }
            else
            {
                hidden++;
            }
        }

        var modules = new Dictionary<string, object?>();
        foreach (var contributor in contributors)
        {
            modules[contributor.Component] = await contributor.CollectAsync(personId, requester, ct);
        }

        return new
        {
            person = new { person.DisplayName, person.Email, person.Phone, person.Source, person.ExternalSource, person.LastSyncedAt },
            account = account is null ? null : new { account.Value.UserName, account.Value.AccountKind, account.Value.IsActive, account.Value.CreatedAt },
            cases = visibleCases,
            casesWithoutAccess = hidden,
            modules,
            generatedAt = DateTime.UtcNow,
            note = "Ärenden som den som gör utdraget saknar läsrätt till redovisas endast som antal och behöver tas fram av behörig handläggare.",
        };
    }
}

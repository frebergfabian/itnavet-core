using Dapper;
using ITNavet.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace ITNavet.Reference;

/// <summary>
/// Referensmodul som bevisar modulkontraktet: permission, navigation, endpoint, egen tabell via
/// migration, ärendetyp (i manifestet), widget och jobb. Används i utveckling och test och är
/// avstängd som standard i produktion.
/// </summary>
public sealed class ReferenceModule : IItNavetExtension
{
    public const string Read = "modules.reference.read";
    public const string Write = "modules.reference.write";

    public void Register(IExtensionBuilder builder)
    {
        builder.UsePermission(Read);
        builder.UsePermission(Write);
        builder.AddNavigation(new NavigationItem("reference", "Referensmodul", "/ext/reference", Read));
        builder.AddWidget(new WidgetDefinition("notes", "Referensanteckningar", Read, "notes"));
        builder.AddJobHandler<CleanupJob>();
        builder.MapEndpoints(api =>
        {
            api.MapGet("/notes", ListAsync);
            api.MapPost("/notes", AddAsync);
            api.MapGet("/view", ViewAsync);
        });
    }

    /// <summary>Anteckningar hör till en organisation; åtkomst prövas med Core:s beslutslogik.</summary>
    private static async Task<IResult> ListAsync(Guid organisationId, ICoreAccess access, IExtensionDatabase db, CancellationToken ct)
    {
        await access.RequireAsync(Read, new ResourceRef(organisationId, ModuleId: "se.itnavet.reference"), hideAsNotFound: false, ct);
        await using var c = await db.OpenAsync(ct);
        var rows = await c.QueryAsync<(Guid Id, string Text, DateTime CreatedAt)>(
            "SELECT id, text, created_at FROM reference_note WHERE organisation_id = @organisationId ORDER BY created_at DESC LIMIT 50",
            new { organisationId });
        return Results.Ok(rows.Select(r => new { r.Id, r.Text, r.CreatedAt }));
    }

    public sealed record NoteRequest(Guid OrganisationId, string? Text);

    private static async Task<IResult> AddAsync(NoteRequest request, ICoreAccess access, ICoreAudit audit, IExtensionDatabase db, CancellationToken ct)
    {
        await access.RequireAsync(Write, new ResourceRef(request.OrganisationId, ModuleId: "se.itnavet.reference"), hideAsNotFound: false, ct);
        var text = (request.Text ?? "").Trim();
        if (text.Length is 0 or > 500)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["text"] = ["Ange 1–500 tecken."] });
        }

        var id = Guid.NewGuid();
        await using var c = await db.OpenAsync(ct);
        await c.ExecuteAsync(
            "INSERT INTO reference_note (id, organisation_id, text, created_by, created_at) VALUES (@id, @org, @text, @user, UTC_TIMESTAMP(6))",
            new { id, org = request.OrganisationId, text, user = access.CurrentUserId });
        await audit.WriteAsync("reference.note.created", "reference.note", id.ToString(), null, ct);
        return Results.Ok(new { id, text });
    }

    /// <summary>Deklarativ vy som Core:s gränssnitt visar. Ingen egen JavaScript behövs.</summary>
    private static IResult ViewAsync() => Results.Ok(new
    {
        title = "Referensmodul",
        description = "Visar att modulkontraktet fungerar: behörighet, egen tabell, API och jobb.",
        dataEndpoint = "notes",
    });
}

public sealed class CleanupJob : IExtensionJob
{
    public string Kind => "reference.cleanup";

    public Task RunAsync(ExtensionJobContext context, CancellationToken ct) => Task.CompletedTask;
}

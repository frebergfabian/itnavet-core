using System.Text.Json;
using ITNavet.Contracts;
using Microsoft.Extensions.Configuration;

namespace ITNavet.ReferencePlugin;

/// <summary>
/// Referensplugin: en avgränsad transport som visar pluginkontraktet. Den lyssnar på
/// ärendetilldelningar och skriver ett kort meddelande till en katalog (en stand-in för e-post).
/// Meddelandet innehåller bara ärendenummer – inga känsliga uppgifter. Leveransen sker i ett jobb,
/// utanför databastransaktioner, med Core:s retry.
/// </summary>
public sealed class FileTransportPlugin : IItNavetExtension
{
    public void Register(IExtensionBuilder builder)
    {
        builder.UsePermission("plugins.filetransport.read");
        builder.AddEventSubscriber<AssignmentListener>();
        builder.AddJobHandler<DeliverJob>();
    }
}

public sealed class AssignmentListener(ICoreJobs jobs) : IExtensionEventSubscriber
{
    public Task HandleAsync(ExtensionEvent extensionEvent, CancellationToken ct)
    {
        if (extensionEvent.EventType != "case.assigned")
        {
            return Task.CompletedTask;
        }

        var number = extensionEvent.Payload.TryGetProperty("caseNumber", out var n) ? n.GetString() : null;
        var assignee = extensionEvent.Payload.TryGetProperty("assignee", out var a) ? a.GetString() : null;
        return jobs.EnqueueAsync("filetransport.deliver", new { number, assignee }, $"filetransport:{extensionEvent.EventId}", ct);
    }
}

public sealed class DeliverJob(IConfiguration configuration) : IExtensionJob
{
    public string Kind => "filetransport.deliver";

    public async Task RunAsync(ExtensionJobContext context, CancellationToken ct)
    {
        var directory = configuration["Plugins:FileTransport:Directory"]
            ?? throw new InvalidOperationException("Plugins:FileTransport:Directory är inte konfigurerad.");
        Directory.CreateDirectory(directory);
        var message = new
        {
            to = context.Payload.GetProperty("assignee").GetString(),
            subject = $"Du har tilldelats ärende {context.Payload.GetProperty("number").GetString()}",
        };
        await File.WriteAllTextAsync(Path.Combine(directory, $"{context.JobId:N}.json"), JsonSerializer.Serialize(message), ct);
    }
}

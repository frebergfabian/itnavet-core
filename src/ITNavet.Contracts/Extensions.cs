using System.Data.Common;
using System.Text.Json;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace ITNavet.Contracts;

/// <summary>Kontraktsversionen som tillägg deklarerar i manifestet (<c>contractsVersion</c>).</summary>
public static class ContractInfo
{
    public const string Version = "1";
}

/// <summary>
/// Ingångspunkt för ett tillägg (modul eller plugin). Klassen anges som <c>entryType</c> i manifestet
/// och måste ha en publik parameterlös konstruktor.
/// </summary>
/// <example>
/// <code>
/// public sealed class ReferenceModule : IItNavetExtension
/// {
///     public void Register(IExtensionBuilder b)
///     {
///         b.AddNavigation(new NavigationItem("reference", "Referens", "/ext/reference", "modules.reference.read"));
///         b.MapEndpoints(api => api.MapGet("/hello", () => "Hej"));
///     }
/// }
/// </code>
/// </example>
public interface IItNavetExtension
{
    void Register(IExtensionBuilder builder);
}

/// <summary>
/// Det ett tillägg får registrera. Allt som registreras här måste också vara deklarerat i manifestet
/// (permissions, ärendetyper, resurstyper); avvikelser gör att tillägget inte laddas.
/// </summary>
public interface IExtensionBuilder
{
    string ExtensionId { get; }

    /// <summary>Tjänster för tilläggets egna klasser. Core-tjänster nedan finns redan registrerade.</summary>
    IServiceCollection Services { get; }

    /// <summary>Bekräftar en permission som är deklarerad i manifestet. Odeklarerade permissions avvisas.</summary>
    void UsePermission(string permissionKey);

    void AddNavigation(NavigationItem item);

    void AddWidget(WidgetDefinition widget);

    /// <summary>Endpoints mappas under <c>/api/v1/ext/{kortnamn}</c> och kräver alltid inloggning.</summary>
    void MapEndpoints(Action<IEndpointRouteBuilder> map);

    void AddJobHandler<THandler>()
        where THandler : class, IExtensionJob;

    void AddEventSubscriber<TSubscriber>()
        where TSubscriber : class, IExtensionEventSubscriber;

    void AddPersonDataContributor<TContributor>()
        where TContributor : class, IExtensionPersonData;
}

/// <summary>En post i appens sidomeny. Visas bara för den som har <see cref="Permission"/>.</summary>
public sealed record NavigationItem(string Key, string Label, string Path, string Permission);

/// <summary>Dashboardwidget. Data hämtas från <see cref="DataEndpoint"/> (relativt tilläggets API) med användarens behörighet.</summary>
public sealed record WidgetDefinition(string Key, string Title, string Permission, string DataEndpoint);

/// <summary>Bakgrundsjobb för ett tillägg. <see cref="Kind"/> måste börja med tilläggets kortnamn.</summary>
public interface IExtensionJob
{
    string Kind { get; }

    Task RunAsync(ExtensionJobContext context, CancellationToken ct);
}

public sealed record ExtensionJobContext(Guid JobId, JsonElement Payload, Guid? UserId, int Attempt);

/// <summary>Händelse från Core (outbox), t.ex. <c>case.assigned</c>. Nyttolasten innehåller ID:n, inte känsligt innehåll.</summary>
public sealed record ExtensionEvent(Guid EventId, string EventType, Guid? ResourceId, JsonElement Payload);

public interface IExtensionEventSubscriber
{
    Task HandleAsync(ExtensionEvent extensionEvent, CancellationToken ct);
}

/// <summary>Bidrag till registerutdrag för en person.</summary>
public interface IExtensionPersonData
{
    Task<object?> CollectAsync(Guid personId, Guid requesterUserId, CancellationToken ct);
}

/// <summary>Resurs som en behörighetskontroll gäller.</summary>
public sealed record ResourceRef(Guid OrganisationId, Guid? OrganisationUnitId = null, Guid? ResourceId = null, string? ModuleId = null);

/// <summary>Core-tjänst: behörighetskontroll med Core:s beslutslogik för aktuell användare.</summary>
public interface ICoreAccess
{
    Guid? CurrentUserId { get; }

    Task<bool> CanAsync(string permission, ResourceRef? resource, CancellationToken ct);

    /// <summary>Kastar ett kontrollerat fel (403/404) om rättigheten saknas.</summary>
    Task RequireAsync(string permission, ResourceRef? resource, bool hideAsNotFound, CancellationToken ct);
}

/// <summary>Core-tjänst: säkerhetsaudit. Skriv aldrig hemligheter eller hela request bodies.</summary>
public interface ICoreAudit
{
    Task WriteAsync(string operation, string? resourceType, string? resourceId, IReadOnlyDictionary<string, string?>? details, CancellationToken ct);
}

/// <summary>Core-tjänst: notifiering i appen. Mottagarens läsrätt till resursen kontrolleras av Core.</summary>
public interface ICoreNotifications
{
    Task NotifyAsync(Guid userId, Guid? resourceId, string kind, string title, CancellationToken ct);
}

/// <summary>Core-tjänst: lägga jobb i kön.</summary>
public interface ICoreJobs
{
    Task EnqueueAsync(string kind, object? payload, string? idempotencyKey, CancellationToken ct);
}

/// <summary>
/// Core-tjänst: anslutning med runtimekontot. Tillägget får bara läsa och skriva sina egna tabeller
/// (sitt prefix) och Core-data via dokumenterade kontrakt. Det kan inte tekniskt hindras för kod i
/// samma process – därför installeras bara granskade, signerade tillägg.
/// </summary>
public interface IExtensionDatabase
{
    Task<DbConnection> OpenAsync(CancellationToken ct);
}

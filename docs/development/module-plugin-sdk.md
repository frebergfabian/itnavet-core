# Modul- och plugin-SDK

Tillägg bygger mot `ITNavet.Contracts` (kontraktsversion **1**) och levereras som signerade paket
(se [paketformat](package-format.md)). Exempel: `extensions/reference-module` och `extensions/reference-plugin`.

## Modul eller plugin

| | Modul | Plugin |
|---|---|---|
| Syfte | Verksamhetsfunktion (gods, beställningar …) | Avgränsad anslutning (IdP, e-post, telefoni …) |
| Permission-namnrymd | `modules.<kortnamn>.*` | `plugins.<kortnamn>.*` |
| Typiskt innehåll | tabeller, API, ärendetyper, navigation, widgets | händelselyssnare, jobb |

Kortnamnet är sista ledet i ID:t (`se.kommun.gods` → `gods`).

## Projekt

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><EnableDynamicLoading>true</EnableDynamicLoading></PropertyGroup>
  <ItemGroup>
    <FrameworkReference Include="Microsoft.AspNetCore.App" />
    <ProjectReference Include="…/ITNavet.Contracts.csproj" Private="false" ExcludeAssets="runtime" />
  </ItemGroup>
</Project>
```

Contracts och ramverket delas med värden och ska inte följa med i paketet.

## Ingångspunkt

```csharp
public sealed class GodsModule : IItNavetExtension
{
    public void Register(IExtensionBuilder b)
    {
        b.UsePermission("modules.gods.read");
        b.AddNavigation(new NavigationItem("gods", "Gods", "/ext/gods", "modules.gods.read"));
        b.AddWidget(new WidgetDefinition("open", "Öppna leveranser", "modules.gods.read", "widgets/open"));
        b.AddJobHandler<SyncJob>();                 // Kind måste börja med "gods."
        b.AddEventSubscriber<CaseListener>();       // case.created, case.assigned, case.status_changed, comment.added
        b.AddPersonDataContributor<GodsPersonData>(); // registerutdrag
        b.MapEndpoints(api => api.MapGet("/deliveries", ListAsync)); // → /api/v1/ext/gods/deliveries
    }
}
```

Regler som kontrolleras vid laddning: permissions, navigation och widgets måste använda permissions som finns i
manifestet; navigation ligger under `/ext/<kortnamn>`; jobbtyper börjar med kortnamnet. Bryts en regel laddas inte
tillägget (Core startar ändå och visar felet i katalogen).

## Core-tjänster

| Tjänst | Användning |
|---|---|
| `ICoreAccess` | `RequireAsync(permission, new ResourceRef(orgId, unitId, resourceId, moduleId), hideAsNotFound, ct)` – samma beslutslogik som Core. Kontrollera **varje** objekt. |
| `ICoreAudit` | Säkerhetsrelevanta händelser (operationen prefixas `ext.`). Inga hemligheter. |
| `ICoreNotifications` | Notifiering i appen; Core kontrollerar mottagarens läsrätt. |
| `ICoreJobs` | Lägga jobb med idempotensnyckel. |
| `IExtensionDatabase` | Anslutning med runtimekontot. Läs/skriv **bara** egna tabeller (prefixet). |

## Manifest

Se [paketformat](package-format.md#manifest). Ärendetyper, scheman och permissions deklareras som data och
registreras av installeraren – tillägget skriver aldrig själv i Core-tabeller.

## Gränssnitt

Version 1 har inga JavaScript-bundles från tillägg. Ett tillägg exponerar data via sitt API; Core-gränssnittet visar
navigationsposter och en deklarativ vy (`GET /api/v1/ext/<kortnamn>/view` med `title`, `description`, `dataEndpoint`).
Egen frontendkod från tillägg kräver ett nytt arkitekturbeslut (samma-origin-JS är betrodd plattformskod).

## Förtroende

Tilläggskod körs i Core-processen med samma rättigheter som Core. `AssemblyLoadContext` isolerar versioner, inte
säkerhet. Därför installeras bara signerade paket från i förväg betrodda utgivare efter godkännande.

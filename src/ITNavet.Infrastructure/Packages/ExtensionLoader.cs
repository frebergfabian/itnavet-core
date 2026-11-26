using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using System.Text.Json;
using Dapper;
using ITNavet.Contracts;
using ITNavet.Core.Extensions;
using ITNavet.Infrastructure.Data;
using ITNavet.Infrastructure.Work;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MySqlConnector;

namespace ITNavet.Infrastructure.Packages;

/// <summary>Ett tillägg som laddats (eller inte kunnat laddas) vid start.</summary>
public sealed class LoadedExtension
{
    public required ExtensionManifest Manifest { get; init; }

    public string? Error { get; set; }

    public List<NavigationItem> Navigation { get; } = [];

    public List<WidgetDefinition> Widgets { get; } = [];

    public List<Action<IEndpointRouteBuilder>> Endpoints { get; } = [];

    public bool Loaded => Error is null;
}

/// <summary>Tillägg som laddats i processen. Ändras bara vid start (installation kräver omstart).</summary>
public sealed class ExtensionRegistry(IReadOnlyList<LoadedExtension> extensions)
{
    public IReadOnlyList<LoadedExtension> Extensions { get; } = extensions;
}

/// <summary>
/// Laddar aktiverade tillägg vid start. Varje fil kontrolleras mot den checksummekatalog som
/// sparades vid installationen innan något laddas. Varje tillägg får en egen AssemblyLoadContext
/// för versionsisolering – det är ingen säkerhetssandlåda. Ett tillägg som inte kan laddas loggas
/// och hoppas över; Core startar ändå.
/// </summary>
public static class ExtensionLoader
{
    private static readonly HashSet<string> SharedAssemblies = new(StringComparer.Ordinal) { "ITNavet.Contracts" };

    public static ExtensionRegistry Load(string runtimeConnectionString, IServiceCollection services, ILogger logger)
    {
        var loaded = new List<LoadedExtension>();
        List<(string Id, string Manifest, string Checksums, string Path)> rows;
        try
        {
            DapperConfiguration.EnsureConfigured();
            using var c = new MySqlConnection(MySqlConnectionFactory.Normalize(runtimeConnectionString));
            c.Open();
            rows = c.Query<(string, string, string, string)>(
                """
                SELECT e.id, CAST(v.manifest AS CHAR), CAST(v.checksums AS CHAR), v.install_path
                FROM core_extension e JOIN core_extension_version v ON v.extension_id = e.id AND v.version = e.installed_version
                WHERE e.state = 'installed' AND e.is_enabled = 1
                ORDER BY e.id
                """).ToList();
        }
        catch (MySqlException ex)
        {
            // Saknas tabellerna (före migration) eller databasen svarar inte: starta utan tillägg.
            logger.LogWarning(ex, "Tilläggskatalogen kunde inte läsas; startar utan tillägg");
            return new ExtensionRegistry([]);
        }

        foreach (var (id, manifestJson, checksumsJson, path) in rows)
        {
            var manifest = ManifestRules.Parse(Encoding.UTF8.GetBytes(manifestJson));
            var ext = new LoadedExtension { Manifest = manifest };
            loaded.Add(ext);
            try
            {
                var checksums = JsonSerializer.Deserialize<ChecksumCatalog>(checksumsJson, PackageFormat.Json)!;
                var problems = ExtensionInstaller.VerifyInstalledFiles(path, checksums);
                if (problems.Count > 0)
                {
                    throw new InvalidOperationException($"Filerna stämmer inte med installationen: {string.Join(", ", problems.Take(5))}");
                }

                var entryPath = Path.Combine(path, "lib", manifest.EntryAssembly);
                var context = new ExtensionLoadContext(id, entryPath);
                var assembly = context.LoadFromAssemblyPath(entryPath);
                var type = assembly.GetType(manifest.EntryType, throwOnError: true)!;
                if (!typeof(IItNavetExtension).IsAssignableFrom(type))
                {
                    throw new InvalidOperationException($"{manifest.EntryType} implementerar inte IItNavetExtension.");
                }

                var instance = (IItNavetExtension)Activator.CreateInstance(type)!;
                var staged = new ServiceCollection();
                var builder = new ExtensionBuilder(manifest, staged, ext);
                instance.Register(builder);
                foreach (var d in staged)
                {
                    services.Add(d);
                }

                logger.LogInformation("Tillägget {Id} {Version} laddat", id, manifest.Version);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                ext.Error = ex.Message;
                logger.LogError(ex, "Tillägget {Id} kunde inte laddas och är inte aktivt", id);
            }
        }

        var registry = new ExtensionRegistry(loaded);
        services.AddSingleton(registry);
        return registry;
    }

    private sealed class ExtensionLoadContext(string name, string entryPath) : AssemblyLoadContext($"ext:{name}", isCollectible: false)
    {
        private readonly AssemblyDependencyResolver _resolver = new(entryPath);

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            // Kontrakt och ramverk delas med värden så att typer är samma på båda sidor.
            if (assemblyName.Name is { } n && (SharedAssemblies.Contains(n) || n.StartsWith("Microsoft.", StringComparison.Ordinal) || n.StartsWith("System.", StringComparison.Ordinal)))
            {
                return null;
            }

            var path = _resolver.ResolveAssemblyToPath(assemblyName);
            return path is null ? null : LoadFromAssemblyPath(path);
        }
    }

    /// <summary>Tar emot ett tilläggs registreringar och håller dem inom det som manifestet deklarerar.</summary>
    private sealed class ExtensionBuilder(ExtensionManifest manifest, IServiceCollection services, LoadedExtension target) : IExtensionBuilder
    {
        private readonly HashSet<string> _declared = (manifest.Permissions ?? []).Select(p => p.Key).ToHashSet(StringComparer.Ordinal);

        public string ExtensionId => manifest.Id;

        public IServiceCollection Services => services;

        public void UsePermission(string permissionKey) => RequireDeclared(permissionKey);

        public void AddNavigation(NavigationItem item)
        {
            RequireDeclared(item.Permission);
            if (!item.Path.StartsWith($"/ext/{manifest.ShortName}", StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"Navigationen måste ligga under /ext/{manifest.ShortName}.");
            }

            target.Navigation.Add(item);
        }

        public void AddWidget(WidgetDefinition widget)
        {
            RequireDeclared(widget.Permission);
            target.Widgets.Add(widget with { Key = $"{manifest.ShortName}.{widget.Key}" });
        }

        public void MapEndpoints(Action<IEndpointRouteBuilder> map) => target.Endpoints.Add(map);

        public void AddJobHandler<THandler>()
            where THandler : class, IExtensionJob
        {
            services.AddScoped<THandler>();
            services.AddScoped<IJobHandler>(sp => new ExtensionJobAdapter(manifest.ShortName, sp.GetRequiredService<THandler>()));
        }

        public void AddEventSubscriber<TSubscriber>()
            where TSubscriber : class, IExtensionEventSubscriber
        {
            services.AddScoped<TSubscriber>();
            services.AddScoped<IOutboxSubscriber>(sp => new ExtensionEventAdapter(sp.GetRequiredService<TSubscriber>()));
        }

        public void AddPersonDataContributor<TContributor>()
            where TContributor : class, IExtensionPersonData
        {
            services.AddScoped<TContributor>();
            services.AddScoped<IPersonDataContributor>(sp => new ExtensionPersonDataAdapter(manifest.Id, sp.GetRequiredService<TContributor>()));
        }

        private void RequireDeclared(string permission)
        {
            if (!_declared.Contains(permission))
            {
                throw new InvalidOperationException($"Permission {permission} är inte deklarerad i manifestet.");
            }
        }
    }

    private sealed class ExtensionJobAdapter(string shortName, IExtensionJob job) : IJobHandler
    {
        public string Kind => job.Kind.StartsWith($"{shortName}.", StringComparison.Ordinal)
            ? job.Kind
            : throw new InvalidOperationException($"Jobbtypen {job.Kind} måste börja med {shortName}.");

        public Task HandleAsync(JobContext context, CancellationToken ct) =>
            job.RunAsync(new ExtensionJobContext(context.JobId, context.Payload,
                context.Principal?.Kind == Core.Security.PrincipalKind.User ? context.Principal.Id : null, context.Attempt), ct);
    }

    private sealed class ExtensionEventAdapter(IExtensionEventSubscriber subscriber) : IOutboxSubscriber
    {
        public Task HandleAsync(OutboxEvent outboxEvent, CancellationToken ct) =>
            subscriber.HandleAsync(new ExtensionEvent(outboxEvent.EventId, outboxEvent.EventType, outboxEvent.ResourceId, outboxEvent.Payload), ct);
    }

    private sealed class ExtensionPersonDataAdapter(string id, IExtensionPersonData contributor) : IPersonDataContributor
    {
        public string Component => id;

        public Task<object?> CollectAsync(Guid personId, Core.Security.PrincipalRef requester, CancellationToken ct) =>
            contributor.CollectAsync(personId, requester.Id, ct);
    }
}

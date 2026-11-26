using System.Net;
using System.Threading.RateLimiting;
using ITNavet.Host.Endpoints;
using ITNavet.Host.Extensions;
using ITNavet.Host.Security;
using ITNavet.Infrastructure;
using ITNavet.Infrastructure.Data;
using ITNavet.Infrastructure.Health;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.FileProviders;

namespace ITNavet.Host;

internal static class RateLimitPolicies
{
    public const string Auth = "auth";
}

internal static class HostSetup
{
    /// <summary>
    /// Konfigurationskällor i prioritetsordning: appsettings.json, appsettings.{miljö}.json,
    /// valfri driftfil (ITNAVET_CONFIG_FILE, standard /etc/itnavet/appsettings.json) och
    /// miljövariabler. Hemligheter tillförs via driftfilen eller miljön, aldrig via Git.
    /// </summary>
    public static void AddItNavetConfiguration(this IConfigurationManager configuration, IHostEnvironment env)
    {
        var file = Environment.GetEnvironmentVariable("ITNAVET_CONFIG_FILE") ?? "/etc/itnavet/appsettings.json";
        configuration.AddJsonFile(file, optional: true, reloadOnChange: false);
        configuration.AddEnvironmentVariables();
        _ = env;
    }

    /// <summary>Data Protection skyddar cookies, CSRF-token och TOTP-hemligheter. Nycklarna ligger utanför databasen och Git.</summary>
    public static void AddItNavetDataProtection(this IServiceCollection services, IConfiguration configuration, IHostEnvironment env)
    {
        var keysPath = configuration["DataProtection:KeysPath"];
        if (string.IsNullOrWhiteSpace(keysPath))
        {
            throw new InvalidOperationException("DataProtection:KeysPath måste anges (katalog utanför webbroten, databasen och Git).");
        }

        var dir = new DirectoryInfo(Path.GetFullPath(keysPath, env.ContentRootPath));
        if (!dir.Exists)
        {
            dir.Create();
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(dir.FullName, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }

        if (env.IsProduction() && !OperatingSystem.IsWindows())
        {
            var mode = File.GetUnixFileMode(dir.FullName);
            const UnixFileMode tooOpen = UnixFileMode.GroupWrite | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;
            if ((mode & tooOpen) != 0)
            {
                throw new InvalidOperationException($"Nyckelkatalogen {dir.FullName} är för öppen ({mode}). Sätt rättigheterna till 0700 för appkontot.");
            }
        }

        services.AddDataProtection()
            .SetApplicationName("ITNavet")
            .PersistKeysToFileSystem(dir);
    }

    public static WebApplication BuildWebApp(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);
        builder.Configuration.AddItNavetConfiguration(builder.Environment);
        ValidateProductionConfiguration(builder.Configuration, builder.Environment);

        var webRoot = builder.Configuration["Web:RootPath"];
        if (!string.IsNullOrWhiteSpace(webRoot))
        {
            var full = Path.GetFullPath(webRoot, builder.Environment.ContentRootPath);
            if (Directory.Exists(full))
            {
                builder.Environment.WebRootPath = full;
                builder.Environment.WebRootFileProvider = new PhysicalFileProvider(full);
            }
        }

        var services = builder.Services;
        services.AddItNavetInfrastructure(builder.Configuration);
        services.AddItNavetDataProtection(builder.Configuration, builder.Environment);
        services.AddItNavetAuthentication(builder.Configuration);
        services.AddSingleton<Microsoft.AspNetCore.Authorization.IAuthorizationPolicyProvider, PermissionPolicyProvider>();
        services.AddScoped<Microsoft.AspNetCore.Authorization.IAuthorizationHandler, PermissionHandler>();
        services.AddSingleton<Microsoft.AspNetCore.Authorization.IAuthorizationHandler, InteractiveMfaHandler>();
        services.AddExceptionHandler<DomainExceptionHandler>();
        services.AddAuthorization();
        services.AddHttpContextAccessor();

        services.AddAntiforgery(o =>
        {
            o.HeaderName = HttpSecurity.CsrfHeader;
            o.Cookie.Name = "__Host-itnavet-csrf";
            o.Cookie.SecurePolicy = CookieSecurePolicy.Always;
            o.Cookie.SameSite = SameSiteMode.Strict;
            o.Cookie.HttpOnly = true;
            o.SuppressXFrameOptionsHeader = true;
        });

        services.AddProblemDetails(o => o.CustomizeProblemDetails = ctx =>
        {
            ctx.ProblemDetails.Extensions["correlationId"] = ctx.HttpContext.TraceIdentifier;
            ctx.ProblemDetails.Extensions.Remove("traceId");
        });

        var authPerMinute = builder.Configuration.GetValue("RateLimits:AuthRequestsPerMinute", 20);
        var perPrincipal = builder.Configuration.GetValue("RateLimits:RequestsPerMinute", 600);
        services.AddRateLimiter(o =>
        {
            o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            // Gäller både människor och integrationer: per konto/identitet, annars per adress.
            o.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(http => RateLimitPartition.GetFixedWindowLimiter(
                http.User.GetPrincipal() is { } p ? $"{p.Kind}:{p.Id}" : $"ip:{http.Connection.RemoteIpAddress}",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = perPrincipal, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
            o.AddPolicy(RateLimitPolicies.Auth, http => RateLimitPartition.GetFixedWindowLimiter(
                http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = authPerMinute, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
        });

        services.Configure<ForwardedHeadersOptions>(o =>
        {
            o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
            o.KnownProxies.Clear();
            o.KnownIPNetworks.Clear();
            foreach (var proxy in builder.Configuration.GetSection("Network:KnownProxies").Get<string[]>() ?? [])
            {
                o.KnownProxies.Add(IPAddress.Parse(proxy));
            }
        });

        services.AddHostedService<ITNavet.Infrastructure.Work.JobWorkerService>();
        services.AddCoreServicesForExtensions();
        services.AddOptions<ITNavet.Infrastructure.Packages.PackageLimits>().Bind(builder.Configuration.GetSection(ITNavet.Infrastructure.Packages.PackageLimits.Section));
        // Tillägg laddas vid start; installation, aktivering och avstängning kräver omstart.
        if (builder.Configuration.GetValue("Extensions:Enabled", true) &&
            builder.Configuration["Database:ConnectionString"] is { Length: > 0 } extensionConnection)
        {
            using var loggerFactory = LoggerFactory.Create(l => l.AddConsole());
            ITNavet.Infrastructure.Packages.ExtensionLoader.Load(extensionConnection, services, loggerFactory.CreateLogger("ITNavet.Extensions"));
        }
        else
        {
            services.AddSingleton(new ITNavet.Infrastructure.Packages.ExtensionRegistry([]));
        }

        services.AddHealthChecks()
            .AddCheck<DatabaseHealthCheck>("database", tags: ["ready"])
            .AddCheck<SchemaHealthCheck>("schema", tags: ["ready"])
            .AddCheck<RuntimePrivilegesHealthCheck>("runtime-privileges", tags: ["ready"]);

        var app = builder.Build();
        Configure(app);
        return app;
    }

    private static void Configure(WebApplication app)
    {
        app.UseForwardedHeaders();
        app.UseCorrelationId();
        app.UseSecurityHeaders();
        app.UseExceptionHandler();
        app.UseStatusCodePages();

        app.UseDefaultFiles();
        app.UseStaticFiles(new StaticFileOptions
        {
            OnPrepareResponse = ctx =>
            {
                // Versionsmärkta filer under /assets kan cachas länge; allt annat valideras om.
                ctx.Context.Response.Headers.CacheControl = ctx.Context.Request.Path.StartsWithSegments("/assets")
                    ? "public, max-age=31536000, immutable"
                    : "no-cache";
            },
        });

        app.UseAuthentication();
        app.UseRateLimiter();
        app.UseApiAntiforgery();
        app.UseMaintenanceGate();
        app.UseAuthorization();

        // Publika hälsokontroller visar endast status. Detaljer kräver core.system.status.read.
        app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false, ResponseWriter = MinimalWriter });
        app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = c => c.Tags.Contains("ready"), ResponseWriter = MinimalWriter });

        app.MapAuthEndpoints();
        app.MapMeEndpoints();
        app.MapAdminEndpoints();
        app.MapRegisterEndpoints();
        app.MapAccessAdminEndpoints();
        app.MapWorkEndpoints();
        app.MapExtensionEndpoints();
        app.MapPackageEndpoints();

        app.Map("/api/{**rest}", () => Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Resursen finns inte"));
        app.MapFallback(async ctx =>
        {
            var index = app.Environment.WebRootFileProvider.GetFileInfo("index.html");
            if (!index.Exists)
            {
                ctx.Response.StatusCode = StatusCodes.Status404NotFound;
                await ctx.Response.WriteAsync("Webbgränssnittet är inte byggt. Kör npm run build i src/web.");
                return;
            }

            ctx.Response.ContentType = "text/html; charset=utf-8";
            ctx.Response.Headers.CacheControl = "no-cache";
            await ctx.Response.SendFileAsync(index);
        });
    }

    private static Task MinimalWriter(HttpContext ctx, HealthReport report)
    {
        ctx.Response.ContentType = "text/plain; charset=utf-8";
        return ctx.Response.WriteAsync(report.Status.ToString());
    }

    /// <summary>Stoppar start i produktion om konfigurationen bär utvecklingsvärden eller saknar krav.</summary>
    private static void ValidateProductionConfiguration(ConfigurationManager configuration, IHostEnvironment env)
    {
        if (!env.IsProduction())
        {
            return;
        }

        var connection = configuration[$"{DatabaseOptions.Section}:ConnectionString"] ?? "";
        if (connection.Contains("dev-only", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Utvecklingslösenord i Database:ConnectionString nekas i produktionsprofilen.");
        }
    }
}

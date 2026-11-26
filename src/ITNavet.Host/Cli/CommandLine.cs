using ITNavet.Infrastructure;
using ITNavet.Infrastructure.Bootstrap;
using ITNavet.Infrastructure.Data;
using ITNavet.Infrastructure.Health;
using ITNavet.Infrastructure.Identity;
using ITNavet.Infrastructure.Migrations;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace ITNavet.Host.Cli;

/// <summary>
/// Serverlokala kommandon. Kräver åtkomst till serverns konfiguration och körs som appens
/// Linux-konto (eller installationsförfarandet). Det finns ingen webbväg till dem.
/// </summary>
internal static class CommandLine
{
    private static readonly string[] Commands = ["migrate", "bootstrap-admin", "reset-mfa", "help"];

    public static bool IsCommand(string[] args) => args.Length > 0 && Commands.Contains(args[0], StringComparer.Ordinal);

    public static async Task<int> RunAsync(string[] args, TextReader input, TextWriter output, TextWriter error)
    {
        try
        {
            return args[0] switch
            {
                "migrate" => await MigrateAsync(args, output),
                "bootstrap-admin" => await BootstrapAsync(args, input, output),
                "reset-mfa" => await ResetMfaAsync(args, output),
                _ => Help(output),
            };
        }
        catch (Exception ex) when (ex is BootstrapException or MigrationException or ArgumentException or InvalidOperationException)
        {
            await error.WriteLineAsync($"Fel: {ex.Message}");
            return 1;
        }
    }

    private static int Help(TextWriter output)
    {
        output.WriteLine(
            """
            ITNavet.Host – serverlokala kommandon

              migrate                                   Kör Core-migrationer med Database:MigrationConnectionString
                                                        och sätter tabellrättigheter för Database:RuntimeAccount.
              bootstrap-admin --username U --display-name "Namn"
                                                        Skapar första Sysadmin (engångs). Lösenord läses från stdin.
              reset-mfa --username U --reason "ärende"  Nödåterställning av MFA. Återkallar alla sessioner.

            Utan kommando startar webbappen.
            """);
        return 0;
    }

    private static async Task<int> MigrateAsync(string[] args, TextWriter output)
    {
        using var host = BuildHost(args);
        var options = host.Services.GetRequiredService<IOptions<DatabaseOptions>>().Value;
        if (string.IsNullOrWhiteSpace(options.MigrationConnectionString))
        {
            throw new InvalidOperationException("Database:MigrationConnectionString saknas.");
        }

        var runner = host.Services.GetRequiredService<MigrationRunner>();
        var executed = await runner.ApplyAsync(options.MigrationConnectionString, MigrationRunner.LoadCoreScripts(), CancellationToken.None);
        await output.WriteLineAsync(executed.Count == 0 ? "Schemat är redan aktuellt." : $"Körda migrationer: {string.Join(", ", executed)}");

        if (!string.IsNullOrWhiteSpace(options.RuntimeAccount))
        {
            var grants = await RuntimeGrants.ApplyAsync(options.MigrationConnectionString, options.RuntimeAccount, CancellationToken.None);
            await output.WriteLineAsync($"Tabellrättigheter satta för runtimekontot ({grants.Count} tabeller).");
            if (!string.IsNullOrWhiteSpace(options.ConnectionString))
            {
                var broad = await RuntimeGrants.FindBroadRuntimePrivilegesAsync(options.ConnectionString, CancellationToken.None);
                if (broad.Count > 0)
                {
                    throw new MigrationException(
                        "Runtimekontot har rättigheter på databas- eller servernivå och skulle kunna köra DDL: " + string.Join("; ", broad));
                }
            }
        }
        else
        {
            await output.WriteLineAsync("Varning: Database:RuntimeAccount saknas; runtimekontots tabellrättigheter har inte satts.");
        }

        return 0;
    }

    private static async Task<int> BootstrapAsync(string[] args, TextReader input, TextWriter output)
    {
        var userName = Arg(args, "--username");
        var displayName = Arg(args, "--display-name");
        using var host = BuildHost(args);
        await EnsureSchemaAsync(host);

        var password = ReadPassword(input, output, "Lösenord för det personliga administratörskontot: ");
        var confirm = ReadPassword(input, output, "Upprepa lösenordet: ");
        if (!string.Equals(password, confirm, StringComparison.Ordinal))
        {
            throw new ArgumentException("Lösenorden stämmer inte överens.");
        }

        using var scope = host.Services.CreateScope();
        var bootstrap = scope.ServiceProvider.GetRequiredService<BootstrapService>();
        var result = await bootstrap.CreateFirstSysadminAsync(userName, displayName, password, OperatorName(), CancellationToken.None);
        await output.WriteLineAsync(
            $"Sysadmin '{result.UserName}' skapad. Logga in i webbläsaren; registrering av Authenticator krävs vid första inloggningen. " +
            "Bootstrap är nu stängd för installationen.");
        return 0;
    }

    private static async Task<int> ResetMfaAsync(string[] args, TextWriter output)
    {
        var userName = Arg(args, "--username");
        var reason = Arg(args, "--reason");
        using var host = BuildHost(args);
        await EnsureSchemaAsync(host);
        using var scope = host.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<BootstrapService>().ResetMfaAsync(userName, reason, OperatorName(), CancellationToken.None);
        await output.WriteLineAsync($"MFA återställd för '{userName}'. Alla sessioner är återkallade; ny registrering krävs vid nästa inloggning.");
        return 0;
    }

    private static IHost BuildHost(string[] args)
    {
        // Samma miljöval som webbappen: DOTNET_ENVIRONMENT, annars ASPNETCORE_ENVIRONMENT, annars Production.
        var environment = Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT")
            ?? Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT")
            ?? Environments.Production;
        var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            EnvironmentName = environment,
        });
        builder.Configuration.AddItNavetConfiguration(builder.Environment);
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Services.AddItNavetInfrastructure(builder.Configuration);
        builder.Services.AddItNavetDataProtection(builder.Configuration, builder.Environment);
        builder.Services.AddIdentityCore<UserAccount>(InfrastructureServices.ConfigureIdentity).AddTokenProvider<AuthenticatorTokenProvider<UserAccount>>(TokenOptions.DefaultAuthenticatorProvider);
        builder.Services.AddHealthChecks().AddCheck<SchemaHealthCheck>("schema");
        return builder.Build();
    }

    private static async Task EnsureSchemaAsync(IHost host)
    {
        var report = await host.Services.GetRequiredService<HealthCheckService>().CheckHealthAsync();
        if (report.Status != HealthStatus.Healthy)
        {
            var description = report.Entries.Values.FirstOrDefault().Description;
            throw new InvalidOperationException($"Databasschemat är inte klart: {description}");
        }
    }

    private static string Arg(string[] args, string name)
    {
        var index = Array.IndexOf(args, name);
        if (index < 0 || index + 1 >= args.Length || string.IsNullOrWhiteSpace(args[index + 1]))
        {
            throw new ArgumentException($"{name} saknas.");
        }

        return args[index + 1];
    }

    /// <summary>Läser lösenord utan eko i en terminal, annars en rad från stdin (för automatiserad installation).</summary>
    private static string ReadPassword(TextReader input, TextWriter output, string prompt)
    {
        if (!ReferenceEquals(input, Console.In) || Console.IsInputRedirected)
        {
            return input.ReadLine() ?? throw new ArgumentException("Lösenord saknas på stdin.");
        }

        output.Write(prompt);
        var chars = new System.Text.StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter)
            {
                output.WriteLine();
                return chars.ToString();
            }

            if (key.Key == ConsoleKey.Backspace)
            {
                if (chars.Length > 0)
                {
                    chars.Length--;
                }
            }
            else if (!char.IsControl(key.KeyChar))
            {
                chars.Append(key.KeyChar);
            }
        }
    }

    private static string OperatorName() => $"{Environment.UserName}@{Environment.MachineName}";
}

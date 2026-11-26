using ITNavet.Infrastructure.Migrations;
using ITNavet.Infrastructure.Packages;
using ITNavet.Updater;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ITNavet.Updater;

public static class UpdaterProgram
{
    public static async Task<int> Main(string[] args)
    {
        // Separat uppdateringsprogram. Körs som eget Linux-konto (itnavet-updater) via systemd-timer.
        // Utför bara det fasta protokollet i UpdateEngine: inga fria kommandon eller sökvägar från klienten.
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { Args = [] });
        builder.Configuration.AddJsonFile(Environment.GetEnvironmentVariable("ITNAVET_UPDATER_CONFIG") ?? "/etc/itnavet/updater.json", optional: true);
        builder.Configuration.AddEnvironmentVariables("ITNAVET_UPDATER_");
        builder.Services.Configure<UpdaterOptions>(builder.Configuration.GetSection("Updater"));
        builder.Services.AddHttpClient<CommandServiceControl>();
        builder.Services.AddSingleton<IServiceControl>(sp => sp.GetRequiredService<CommandServiceControl>());
        builder.Services.AddSingleton<IRecoveryPoint>(sp => sp.GetRequiredService<CommandServiceControl>());
        builder.Services.AddSingleton<MigrationRunner>();
        builder.Services.AddSingleton<ExtensionInstaller>();
        builder.Services.AddSingleton<UpdateEngine>();
        builder.Logging.AddSimpleConsole(o => o.SingleLine = true);
        using var host = builder.Build();
        var engine = host.Services.GetRequiredService<UpdateEngine>();

        switch (args.FirstOrDefault())
        {
            case "run-pending":
                var run = await engine.RunPendingAsync(CancellationToken.None);
                Console.WriteLine(run is null ? "Ingen begärd körning." : $"Körning {run} hanterad.");
                return 0;
            case "recover":
                await using (var c = await engine.OpenAsync(CancellationToken.None))
                {
                    await engine.RecoverAsync(c, CancellationToken.None);
                }

                Console.WriteLine("Avbrutna körningar kontrollerade.");
                return 0;
            default:
                Console.WriteLine("ITNavet.Updater run-pending | recover");
                return 0;
        }
    }
}

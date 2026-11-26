using ITNavet.Host;
using ITNavet.Host.Cli;

if (CommandLine.IsCommand(args))
{
    return await CommandLine.RunAsync(args, Console.In, Console.Out, Console.Error);
}

var app = HostSetup.BuildWebApp(args);
await app.RunAsync();
return 0;

/// <summary>Ingångspunkt. Exponeras för WebApplicationFactory i tester.</summary>
public partial class Program;

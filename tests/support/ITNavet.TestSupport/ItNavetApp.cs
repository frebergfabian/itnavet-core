using ITNavet.Infrastructure.Bootstrap;
using ITNavet.Infrastructure.Identity;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ITNavet.TestSupport;

/// <summary>
/// En körande IT-NAVET-instans mot en egen MySQL-databas, med en etablerad Sysadmin.
/// Används som klassfixtur; varje testklass får därmed en ny installation.
/// </summary>
public class ItNavetApp : IAsyncLifetime
{
    public const string AdminUserName = "sys.admin";
    public const string AdminPassword = "syntetiskt-testlosenord-1";

    private WebApplicationFactory<Program>? _factory;
    private string? _keysPath;

    public TestDatabase Database { get; private set; } = null!;

    public FakeScanner Scanner { get; } = new();

    public string FilesPath => Path.Combine(_keysPath!, "files");

    public PackageFactory Packages { get; private set; } = null!;

    public string QuarantinePath => Path.Combine(_keysPath!, "packages");

    public string ExtensionsRoot => Path.Combine(_keysPath!, "extensions");

    public string TransportPath => Path.Combine(_keysPath!, "transport");

    public WebApplicationFactory<Program> Factory => _factory ?? throw new InvalidOperationException("Inte initierad.");

    /// <summary>Gör det möjligt för en testklass att ändra konfiguration innan instansen startar.</summary>
    public Dictionary<string, string?> Settings { get; } = new(StringComparer.Ordinal);

    /// <summary>Testtjänster som ska ersätta eller komplettera appens (t.ex. OIDC-backchannel).</summary>
    public Action<IServiceCollection>? TestServices { get; set; }

    public async ValueTask InitializeAsync()
    {
        Database = await TestDatabase.CreateAsync();
        _keysPath = Path.Combine(Path.GetTempPath(), "itnavet-test-keys", Database.Name);
        Packages = new PackageFactory(Path.Combine(_keysPath, "build"));
        _factory = CreateFactory();

        using var scope = Factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<BootstrapService>()
            .CreateFirstSysadminAsync(AdminUserName, "Syntetisk Sysadmin", AdminPassword, "test", CancellationToken.None);
    }

    /// <summary>Startar om appen mot samma databas och nycklar (som efter en installation). Befintliga klienter blir ogiltiga.</summary>
    public async Task RestartAsync()
    {
        if (_factory is not null)
        {
            await _factory.DisposeAsync();
        }

        _factory = CreateFactory();
        _ = Factory.Services;
        _admin = null;
    }

    private WebApplicationFactory<Program> CreateFactory() => new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseEnvironment("Testing");
            b.UseSetting("Database:ConnectionString", Database.RuntimeConnectionString);
            b.UseSetting("DataProtection:KeysPath", _keysPath);
            b.UseSetting("RateLimits:AuthRequestsPerMinute", "10000");
            b.UseSetting("Sessions:ActivityWriteIntervalSeconds", "1");
            b.UseSetting("RateLimits:RequestsPerMinute", "100000");
            b.UseSetting("Attachments:StoragePath", Path.Combine(_keysPath!, "files"));
            b.UseSetting("Attachments:QuarantinePath", Path.Combine(_keysPath!, "quarantine"));
            b.UseSetting("Attachments:ScanMode", "Required");
            b.UseSetting("Jobs:Enabled", "false");
            b.UseSetting("Packages:QuarantinePath", QuarantinePath);
            b.UseSetting("Packages:TrustStorePath", Packages.TrustStorePath);
            b.UseSetting("Packages:ExtensionsRoot", ExtensionsRoot);
            b.UseSetting("Plugins:FileTransport:Directory", TransportPath);
            b.ConfigureTestServices(services => services.AddSingleton<ITNavet.Infrastructure.Work.IAttachmentScanner>(Scanner));
            foreach (var (key, value) in Settings)
            {
                b.UseSetting(key, value);
            }

            if (TestServices is not null)
            {
                b.ConfigureTestServices(TestServices);
            }
        });

    /// <summary>Kör bakgrundsarbetet (schema, outbox, jobb) en gång, deterministiskt.</summary>
    public Task<int> RunJobsAsync() => Factory.Services.GetRequiredService<ITNavet.Infrastructure.Work.JobRunner>().RunOnceAsync(CancellationToken.None);

    public ApiClient CreateClient() => new(Factory.CreateClient(new WebApplicationFactoryClientOptions
    {
        BaseAddress = new Uri("https://localhost"),
        AllowAutoRedirect = false,
        HandleCookies = false,
    }));

    /// <summary>Skapar ett lokalt konto utan roller (via Identity, som ett framtida admin-flöde skulle göra).</summary>
    public async Task<UserAccount> CreateUserAsync(string userName, string password)
    {
        using var scope = Factory.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<UserAccount>>();
        var user = new UserAccount { Id = Guid.NewGuid(), UserName = userName, DisplayName = $"Syntetisk {userName}" };
        var result = await users.CreateAsync(user, password);
        if (!result.Succeeded)
        {
            throw new InvalidOperationException(string.Join(", ", result.Errors.Select(e => e.Code)));
        }

        return user;
    }

    /// <summary>Ny klient som är fullt inloggad som Sysadmin (MFA registrerad vid första anropet).</summary>
    public async Task<ApiClient> LoginAdminAsync() => await LoginAsync(AdminUserName, AdminPassword);

    private readonly Dictionary<string, string> _keys = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _usedCodes = new(StringComparer.Ordinal);

    /// <summary>Loggar in och registrerar MFA om kontot saknar det. TOTP-nyckeln sparas för senare inloggningar.</summary>
    public async Task<ApiClient> LoginAsync(string userName, string password)
    {
        var client = CreateClient();
        var next = await client.LoginPasswordAsync(userName, password);
        if (next == "enroll")
        {
            var enrollment = await client.StartEnrollmentAsync();
            _keys[userName] = enrollment.SharedKey;
            await client.ConfirmEnrollmentAsync(NextCode(userName));
        }
        else
        {
            await client.VerifyMfaAsync(NextCode(userName));
        }

        return client;
    }

    public string KeyFor(string userName) => _keys[userName];

    /// <summary>Förnyad inloggning för skyddade åtgärder (lösenord + ny engångskod).</summary>
    public async Task ReauthenticateAsync(ApiClient client, string userName, string password)
    {
        var response = await client.PostAsync("/api/v1/auth/reauthenticate", new { password, code = NextCode(userName) });
        await ApiClient.EnsureAsync(response, System.Net.HttpStatusCode.NoContent);
    }

    /// <summary>Sysadmin som just bekräftat sig – får göra skyddade ändringar i tio minuter.</summary>
    public async Task<ApiClient> LoginAdminReauthenticatedAsync()
    {
        var client = await LoginAdminAsync();
        await ReauthenticateAsync(client, AdminUserName, AdminPassword);
        return client;
    }

    /// <summary>Kör SQL med administratörskontot och returnerar ett nytt ID (för snabb testdata).</summary>
    public async Task<Guid> InsertAsync(string sql, object args)
    {
        var id = Guid.NewGuid();
        var parameters = new Dapper.DynamicParameters(args);
        parameters.Add("id", id);
        await Database.ExecuteAsync(sql, parameters);
        return id;
    }

    /// <summary>
    /// Ger en giltig kod som inte använts tidigare. Identity accepterar några tidssteg bakåt och
    /// framåt; testerna använder olika steg för att inte stoppas av skyddet mot återanvändning.
    /// </summary>
    public string NextCode(string userName)
    {
        // Koder räknas om vid varje anrop; ett tidsstegsbyte mellan anropen får inte ge en redan använd kod.
        var used = _usedCodes.TryGetValue(userName, out var set) ? set : _usedCodes[userName] = new HashSet<string>(StringComparer.Ordinal);
        for (var attempt = 0; attempt < 3; attempt++)
        {
            foreach (var offset in new[] { 0, -1, 1, -2, 2 })
            {
                var code = Totp.Code(_keys[userName], offset);
                if (used.Add(code))
                {
                    return code;
                }
            }

            // Alla koder i fönstret är använda: vänta in nästa tidssteg.
            Thread.Sleep(TimeSpan.FromSeconds(31 - (DateTimeOffset.UtcNow.ToUnixTimeSeconds() % 30)));
        }

        throw new InvalidOperationException("Ingen oanvänd TOTP-kod.");
    }

    private ApiClient? _admin;

    /// <summary>En delad, förnyat inloggad Sysadmin-klient per installation (sparar engångskoder).</summary>
    public async Task<ApiClient> AdminAsync() => _admin ??= await LoginAdminReauthenticatedAsync();

    public async ValueTask DisposeAsync()
    {
        if (_factory is not null)
        {
            await _factory.DisposeAsync();
        }

        if (Database is not null)
        {
            await Database.DisposeAsync();
        }

        if (_keysPath is not null && Directory.Exists(_keysPath))
        {
            Directory.Delete(_keysPath, recursive: true);
        }
    }
}

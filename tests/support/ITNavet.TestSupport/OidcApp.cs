using System.Net;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.Extensions.DependencyInjection;

namespace ITNavet.TestSupport;

/// <summary>IT-NAVET med en ansluten test-IdP ("test"). Allt nätverk till IdP:n går till <see cref="FakeOidcProvider"/>.</summary>
public sealed class OidcApp : ItNavetApp
{
    public FakeOidcProvider Provider { get; } = new();

    public OidcApp()
    {
        Settings["IdentityProviders:test:DisplayName"] = "Testinloggning";
        Settings["IdentityProviders:test:Authority"] = FakeOidcProvider.Issuer;
        Settings["IdentityProviders:test:ClientId"] = FakeOidcProvider.ClientId;
        Settings["IdentityProviders:test:ClientSecret"] = FakeOidcProvider.ClientSecret;
        Settings["IdentityProviders:test:AllowAccountCreation"] = "true";
        TestServices = services => services.Configure<OpenIdConnectOptions>("oidc-test", o => o.BackchannelHttpHandler = Provider);
    }

    /// <summary>
    /// Kör hela inloggningen som en webbläsare: start → authorize hos IdP → callback.
    /// Returnerar klienten och callbackens svar.
    /// </summary>
    public async Task<(ApiClient Client, HttpResponseMessage Callback)> ExternalLoginAsync(FakeIdentity identity, Func<string, string>? tamperCallback = null)
    {
        var client = CreateClient();
        var start = await client.GetAsync("/api/v1/auth/oidc/test/login");
        if (start.StatusCode != HttpStatusCode.Redirect)
        {
            throw new InvalidOperationException($"Förväntade omdirigering, fick {(int)start.StatusCode}");
        }

        var callback = Provider.Authorize(start.Headers.Location!, identity);
        if (tamperCallback is not null)
        {
            callback = tamperCallback(callback);
        }

        var result = await client.GetAsync(callback);
        return (client, result);
    }
}

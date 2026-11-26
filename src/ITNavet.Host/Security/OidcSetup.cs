using ITNavet.Core.Audit;
using ITNavet.Infrastructure.Identity;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;

namespace ITNavet.Host.Security;

public sealed class IdentityProviderSettings
{
    public string DisplayName { get; set; } = "";

    public string Authority { get; set; } = "";

    public string ClientId { get; set; } = "";

    public string? ClientSecret { get; set; }

    /// <summary>Anspråk med stabila gruppidentifierare (t.ex. objekt-ID i Entra, inte gruppnamn).</summary>
    public string GroupsClaim { get; set; } = "groups";

    public bool AllowAccountCreation { get; set; }

    public bool RequireHttpsMetadata { get; set; } = true;

    public string[] Scopes { get; set; } = ["openid", "profile"];
}

public sealed record IdentityProviderInfo(string Key, string DisplayName);

public sealed class IdentityProviderRegistry(IReadOnlyList<IdentityProviderInfo> providers)
{
    public IReadOnlyList<IdentityProviderInfo> Providers { get; } = providers;
}

/// <summary>
/// IdP-anslutning via OpenID Connect med ASP.NET Cores etablerade hanterare: issuer, audience,
/// signatur, state, nonce och PKCE valideras av hanteraren. Core äger därefter kontolänkning,
/// grupper, session och behörighet. Lokal admininloggning fungerar oberoende av om en IdP finns
/// eller svarar – providers läggs bara till, aldrig i stället för den lokala vägen.
/// </summary>
internal static class OidcSetup
{
    public const string Section = "IdentityProviders";

    public static void AddProviders(AuthenticationBuilder auth, IServiceCollection services, IConfiguration configuration)
    {
        var list = new List<IdentityProviderInfo>();
        foreach (var section in configuration.GetSection(Section).GetChildren())
        {
            var key = section.Key;
            if (!System.Text.RegularExpressions.Regex.IsMatch(key, "^[a-z0-9-]{1,40}$"))
            {
                throw new InvalidOperationException($"Ogiltigt IdP-namn '{key}'. Använd a-z, 0-9 och bindestreck.");
            }

            var settings = section.Get<IdentityProviderSettings>() ?? new IdentityProviderSettings();
            list.Add(new IdentityProviderInfo(key, string.IsNullOrWhiteSpace(settings.DisplayName) ? key : settings.DisplayName));
            auth.AddOpenIdConnect(AuthSchemes.OidcPrefix + key, settings.DisplayName, o => Configure(o, key, settings));
        }

        services.AddSingleton(new IdentityProviderRegistry(list));
    }

    private static void Configure(OpenIdConnectOptions o, string key, IdentityProviderSettings s)
    {
        o.Authority = s.Authority;
        o.ClientId = s.ClientId;
        o.ClientSecret = s.ClientSecret;
        o.RequireHttpsMetadata = s.RequireHttpsMetadata;
        o.ResponseType = OpenIdConnectResponseType.Code;
        o.ResponseMode = OpenIdConnectResponseMode.Query;
        o.UsePkce = true;
        o.CallbackPath = $"/signin-oidc-{key}";
        o.SignInScheme = AuthSchemes.Partial; // används aldrig: OnTicketReceived tar över.
        o.MapInboundClaims = false;
        o.SaveTokens = false;
        o.GetClaimsFromUserInfoEndpoint = false;
        o.Scope.Clear();
        foreach (var scope in s.Scopes)
        {
            o.Scope.Add(scope);
        }

        o.TokenValidationParameters.NameClaimType = "name";
        o.TokenValidationParameters.ValidateIssuer = true;
        o.TokenValidationParameters.ValidateAudience = true;
        o.CorrelationCookie.SecurePolicy = CookieSecurePolicy.Always;
        o.NonceCookie.SecurePolicy = CookieSecurePolicy.Always;

        o.Events.OnTicketReceived = ctx => TicketReceivedAsync(ctx, key, s);
        o.Events.OnRemoteFailure = async ctx =>
        {
            var audit = ctx.HttpContext.RequestServices.GetRequiredService<IAuditWriter>();
            await audit.WriteAsync(new AuditEvent(AccessAuditOperations.ExternalLogin, AuditOutcome.Failure, AuditActorKind.Anonymous,
                CorrelationId: ctx.HttpContext.TraceIdentifier, IpAddress: ctx.HttpContext.Connection.RemoteIpAddress?.ToString(),
                Details: new Dictionary<string, string?> { ["provider"] = key, ["reason"] = "remote_failure" }), ctx.HttpContext.RequestAborted);
            ctx.Response.Redirect("/login?error=external");
            ctx.HandleResponse();
        };
    }

    private static async Task TicketReceivedAsync(TicketReceivedContext ctx, string key, IdentityProviderSettings s)
    {
        ctx.HandleResponse();
        var http = ctx.HttpContext;
        var principal = ctx.Principal!;
        var groups = principal.FindAll(s.GroupsClaim).Select(c => c.Value).ToList();
        var overage = principal.HasClaim(c => c.Type == "hasgroups") ||
            principal.FindAll("_claim_names").Any(c => c.Value.Contains(s.GroupsClaim, StringComparison.Ordinal));
        var state = groups.Count > 0 && !overage ? GroupClaimState.Complete
            : overage ? GroupClaimState.Incomplete
            : GroupClaimState.Missing;

        // Hanteraren tar bort "iss" ur anspråken; utfärdaren finns på varje validerat anspråk (Claim.Issuer).
        var sub = principal.FindFirst("sub");
        var login = new ExternalLogin(
            key,
            sub?.Issuer ?? "",
            sub?.Value ?? "",
            principal.FindFirst("name")?.Value,
            state,
            state == GroupClaimState.Complete ? groups : []);

        var actor = new AuditActor(AuditActorKind.Anonymous, null, $"idp:{key}", http.TraceIdentifier, http.Connection.RemoteIpAddress?.ToString());
        var result = await http.RequestServices.GetRequiredService<ExternalLoginService>()
            .SignInAsync(login, s.AllowAccountCreation, actor, http.RequestAborted);
        if (result.User is null)
        {
            http.Response.Redirect("/login?error=external");
            return;
        }

        await http.RequestServices.GetRequiredService<SessionSignIn>().SignInAsync(http, result.User, "ext");
        http.Response.Redirect("/");
    }
}

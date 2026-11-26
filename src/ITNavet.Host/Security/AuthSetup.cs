using System.Security.Claims;
using ITNavet.Core.Security;
using ITNavet.Infrastructure;
using ITNavet.Infrastructure.Identity;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Identity;

namespace ITNavet.Host.Security;

public static class AuthSchemes
{
    /// <summary>Väljer schema per anrop: API-nyckel om headern finns, annars sessionscookie.</summary>
    public const string Auto = "ITNavet.Auto";

    /// <summary>Fullt inloggad, efter lösenord och MFA eller extern IdP.</summary>
    public const string Application = "ITNavet.Session";

    /// <summary>Kortlivat delsteg mellan lösenord och MFA. Ger bara åtkomst till MFA-endpoints.</summary>
    public const string Partial = "ITNavet.Partial";

    /// <summary>Integrationsidentitet med API-nyckel. Ger aldrig interaktiv eller administrativ åtkomst.</summary>
    public const string ApiKey = "ITNavet.ApiKey";

    public const string OidcPrefix = "oidc-";
}

public static class ItNavetClaims
{
    public const string SessionId = "itnavet:sid";
    public const string Stage = "itnavet:stage";
    public const string AuthMethods = "amr";
    public const string ServiceIdentity = "itnavet:service";

    public const string StageMfa = "mfa";
    public const string StageEnroll = "enroll";
}

internal static class AuthSetup
{
    public static void AddItNavetAuthentication(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddIdentityCore<UserAccount>(InfrastructureServices.ConfigureIdentity)
            .AddSignInManager()
            .AddTokenProvider<AuthenticatorTokenProvider<UserAccount>>(TokenOptions.DefaultAuthenticatorProvider);

        services.Configure<IdentityOptions>(o => o.ClaimsIdentity.UserIdClaimType = ClaimTypes.NameIdentifier);
        services.AddScoped<SessionValidator>();
        services.AddScoped<SessionSignIn>();
        services.AddScoped<AccessContext>();

        var auth = services.AddAuthentication(AuthSchemes.Auto)
            .AddPolicyScheme(AuthSchemes.Auto, "Session eller API-nyckel", o =>
                o.ForwardDefaultSelector = ctx => ApiKeyHandler.HasApiKey(ctx.Request) ? AuthSchemes.ApiKey : AuthSchemes.Application)
            .AddCookie(AuthSchemes.Application, o =>
            {
                ConfigureCookie(o, "__Host-itnavet-session");
                // Absolut livslängd styrs av serversessionen; cookien får inte leva längre än den.
                o.ExpireTimeSpan = TimeSpan.FromHours(24);
                o.SlidingExpiration = false;
                o.Events.OnValidatePrincipal = ctx => ctx.HttpContext.RequestServices.GetRequiredService<SessionValidator>().ValidateAsync(ctx);
            })
            .AddCookie(AuthSchemes.Partial, o =>
            {
                ConfigureCookie(o, "__Host-itnavet-partial");
                o.ExpireTimeSpan = TimeSpan.FromMinutes(10);
                o.SlidingExpiration = false;
            })
            .AddScheme<ApiKeyOptions, ApiKeyHandler>(AuthSchemes.ApiKey, _ => { });

        OidcSetup.AddProviders(auth, services, configuration);
    }

    private static void ConfigureCookie(CookieAuthenticationOptions o, string name)
    {
        o.Cookie.Name = name;
        o.Cookie.HttpOnly = true;
        o.Cookie.SecurePolicy = CookieSecurePolicy.Always;
        o.Cookie.SameSite = SameSiteMode.Strict;
        o.Cookie.Path = "/";
        o.Cookie.IsEssential = true;
        // SPA: inga omdirigeringar, bara statuskoder.
        o.Events.OnRedirectToLogin = ctx =>
        {
            ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return Task.CompletedTask;
        };
        o.Events.OnRedirectToAccessDenied = ctx =>
        {
            ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
            return Task.CompletedTask;
        };
    }

    public static Guid? GetUserId(this ClaimsPrincipal principal) =>
        principal.FindFirst(ItNavetClaims.ServiceIdentity) is null && Guid.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : null;

    public static Guid? GetSessionId(this ClaimsPrincipal principal) =>
        Guid.TryParse(principal.FindFirstValue(ItNavetClaims.SessionId), out var id) ? id : null;

    /// <summary>Användare (session) eller integrationsidentitet (API-nyckel). Null för anonyma och delsteg.</summary>
    public static PrincipalRef? GetPrincipal(this ClaimsPrincipal principal)
    {
        if (Guid.TryParse(principal.FindFirstValue(ItNavetClaims.ServiceIdentity), out var service))
        {
            return PrincipalRef.Service(service);
        }

        return principal.GetSessionId() is not null && principal.GetUserId() is { } user ? PrincipalRef.User(user) : null;
    }

    /// <summary>Lokal inloggning med lösenord och MFA. Krävs för all administration.</summary>
    public static bool IsInteractiveMfaSession(this ClaimsPrincipal principal) =>
        principal.GetSessionId() is not null &&
        principal.FindAll(ItNavetClaims.AuthMethods).Any(c => c.Value is "otp" or "recovery");
}

using System.Security.Claims;
using ITNavet.Infrastructure;
using ITNavet.Infrastructure.Identity;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Identity;

namespace ITNavet.Host.Security;

public static class AuthSchemes
{
    /// <summary>Fullt inloggad, efter lösenord och MFA.</summary>
    public const string Application = "ITNavet.Session";

    /// <summary>
    /// Kortlivat delsteg mellan lösenord och MFA (eller MFA-registrering). Ger ingen åtkomst
    /// till något annat än MFA-endpoints.
    /// </summary>
    public const string Partial = "ITNavet.Partial";
}

public static class ItNavetClaims
{
    public const string SessionId = "itnavet:sid";
    public const string Stage = "itnavet:stage";
    public const string AuthMethods = "amr";

    public const string StageMfa = "mfa";
    public const string StageEnroll = "enroll";
}

internal static class AuthSetup
{
    public static void AddItNavetAuthentication(this IServiceCollection services)
    {
        services.AddIdentityCore<UserAccount>(InfrastructureServices.ConfigureIdentity)
            .AddSignInManager()
            .AddTokenProvider<AuthenticatorTokenProvider<UserAccount>>(TokenOptions.DefaultAuthenticatorProvider);

        // Säkerhetsstämpeln valideras i SessionValidator vid varje anrop, inte med Identitys intervall.
        services.Configure<IdentityOptions>(o => o.ClaimsIdentity.UserIdClaimType = ClaimTypes.NameIdentifier);

        services.AddScoped<SessionValidator>();
        services.AddScoped<SessionSignIn>();

        services.AddAuthentication(AuthSchemes.Application)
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
            });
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
        Guid.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : null;

    public static Guid? GetSessionId(this ClaimsPrincipal principal) =>
        Guid.TryParse(principal.FindFirstValue(ItNavetClaims.SessionId), out var id) ? id : null;
}

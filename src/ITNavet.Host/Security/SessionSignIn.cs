using System.Security.Claims;
using ITNavet.Infrastructure.Identity;
using ITNavet.Infrastructure.Sessions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;

namespace ITNavet.Host.Security;

/// <summary>Skapar serversession och sessionscookie efter slutförd autentisering.</summary>
internal sealed class SessionSignIn(
    IUserClaimsPrincipalFactory<UserAccount> principalFactory,
    ISessionStore sessions,
    TimeProvider time,
    Microsoft.Extensions.Options.IOptions<ITNavet.Core.Sessions.SessionPolicyOptions> options)
{
    public async Task<Guid> SignInAsync(HttpContext http, UserAccount user, string authMethods)
    {
        var ct = http.RequestAborted;
        var sessionId = await sessions.CreateAsync(
            new NewSession(user.Id, authMethods, http.Connection.RemoteIpAddress?.ToString(), http.Request.Headers.UserAgent.ToString()),
            ct);

        var principal = await principalFactory.CreateAsync(user);
        var identity = new ClaimsIdentity(principal.Claims, AuthSchemes.Application);
        identity.AddClaim(new Claim(ItNavetClaims.SessionId, sessionId.ToString()));
        foreach (var method in authMethods.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            identity.AddClaim(new Claim(ItNavetClaims.AuthMethods, method));
        }

        await http.SignOutAsync(AuthSchemes.Partial);
        await http.SignInAsync(AuthSchemes.Application, new ClaimsPrincipal(identity), new AuthenticationProperties
        {
            IsPersistent = false,
            IssuedUtc = time.GetUtcNow(),
            ExpiresUtc = time.GetUtcNow() + options.Value.AbsoluteTimeout,
            AllowRefresh = false,
        });
        return sessionId;
    }

    /// <summary>Delsteg efter godkänt lösenord. Bär användar-ID, steg och säkerhetsstämpel.</summary>
    public static Task SignInPartialAsync(HttpContext http, UserAccount user, string stage) =>
        http.SignInAsync(AuthSchemes.Partial, new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()),
                new Claim(ItNavetClaims.Stage, stage),
                new Claim("stamp", user.SecurityStamp),
            ],
            AuthSchemes.Partial)));
}

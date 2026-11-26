using ITNavet.Core.Sessions;
using ITNavet.Infrastructure.Sessions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;

namespace ITNavet.Host.Security;

/// <summary>
/// Kontrollerar serversessionen vid varje autentiserat anrop. Utloggning, återkallad session,
/// inaktiverat konto, lösenordsbyte och MFA-återställning slår därmed igenom på nästa anrop.
/// Behörigheter läses vid varje kontroll från databasen och cachas inte (ADR 0005).
/// </summary>
internal sealed class SessionValidator(
    ISessionStore sessions,
    TimeProvider time,
    IOptions<SessionPolicyOptions> options,
    IOptions<IdentityOptions> identityOptions,
    ILogger<SessionValidator> logger)
{
    public async Task ValidateAsync(CookieValidatePrincipalContext context)
    {
        var principal = context.Principal;
        var userId = principal?.GetUserId();
        var sessionId = principal?.GetSessionId();
        if (principal is null || userId is null || sessionId is null)
        {
            await RejectAsync(context);
            return;
        }

        var ct = context.HttpContext.RequestAborted;
        var snapshot = await sessions.GetSnapshotAsync(sessionId.Value, userId.Value, ct);
        var stamp = principal.FindFirst(identityOptions.Value.ClaimsIdentity.SecurityStampClaimType)?.Value;
        var now = time.GetUtcNow().UtcDateTime;
        var state = SessionRules.Evaluate(snapshot, stamp, now, options.Value);

        if (state != SessionState.Valid)
        {
            logger.LogInformation("Session {SessionId} avvisad: {State}", sessionId, state);
            if (snapshot is not null && snapshot.RevokedAtUtc is null)
            {
                await sessions.RevokeAsync(sessionId.Value, userId.Value, ReasonFor(state), ct);
            }

            await RejectAsync(context);
            return;
        }

        if (SessionRules.ShouldRecordActivity(snapshot!.LastSeenAtUtc, now, options.Value))
        {
            await sessions.TouchAsync(sessionId.Value, ct);
        }
    }

    private static string ReasonFor(SessionState state) => state switch
    {
        SessionState.CredentialsChanged => SessionRevocationReasons.PasswordChanged,
        SessionState.UserInactive => SessionRevocationReasons.AccountDeactivated,
        _ => SessionRevocationReasons.Expired,
    };

    private static async Task RejectAsync(CookieValidatePrincipalContext context)
    {
        context.RejectPrincipal();
        await context.HttpContext.SignOutAsync(AuthSchemes.Application);
    }
}

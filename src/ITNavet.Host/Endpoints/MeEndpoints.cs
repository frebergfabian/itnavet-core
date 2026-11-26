using ITNavet.Core.Audit;
using ITNavet.Core.Security;
using ITNavet.Core.Sessions;
using ITNavet.Host.Security;
using ITNavet.Infrastructure.Identity;
using ITNavet.Infrastructure.Sessions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;

namespace ITNavet.Host.Endpoints;

public sealed record MeResponse(
    Guid Id,
    string UserName,
    string DisplayName,
    bool MfaEnabled,
    int RemainingRecoveryCodes,
    IReadOnlyList<string> Permissions,
    DateTime SessionExpiresAt,
    int IdleTimeoutMinutes);

public sealed record SessionResponse(
    Guid Id,
    bool Current,
    DateTime CreatedAt,
    DateTime LastSeenAt,
    DateTime ExpiresAt,
    string AuthMethods,
    string? IpAddress,
    string? UserAgent);

public sealed record ChangePasswordRequest(string? CurrentPassword, string? NewPassword);

internal static class MeEndpoints
{
    public static void MapMeEndpoints(this IEndpointRouteBuilder app)
    {
        // Endast inloggade konton; integrationsidentiteter har ingen profil.
        var group = app.MapGroup("/api/v1/me").WithTags("Min profil").RequireAuthorization()
            .AddEndpointFilter(async (ctx, next) => ctx.HttpContext.User.GetUserId() is null || ctx.HttpContext.User.GetSessionId() is null
                ? Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Endast för inloggade konton")
                : await next(ctx));

        group.MapGet("/", GetMeAsync);
        group.MapGet("/sessions", ListSessionsAsync);
        group.MapDelete("/sessions/{id:guid}", RevokeSessionAsync);
        group.MapPost("/password", ChangePasswordAsync).RequireRateLimiting(RateLimitPolicies.Auth);
    }

    private static async Task<IResult> GetMeAsync(
        HttpContext http,
        UserManager<UserAccount> users,
        IGrantSource grants,
        ISessionStore sessions,
        IOptions<SessionPolicyOptions> options)
    {
        var user = await users.FindByIdAsync(http.User.GetUserId()!.Value.ToString());
        if (user is null)
        {
            return Results.Unauthorized();
        }

        var ct = http.RequestAborted;
        // Listan styr bara vad gränssnittet visar. Varje skyddat anrop kontrolleras ändå i servern.
        var all = await grants.GetAllGrantsAsync(PrincipalRef.User(user.Id), ct);
        var permissions = all.Where(kv => AccessRules.AllowedInAnyScope(kv.Value)).Select(kv => kv.Key).Order(StringComparer.Ordinal).ToList();
        var current = (await sessions.ListActiveAsync(user.Id, ct)).FirstOrDefault(s => s.Id == http.User.GetSessionId());
        return Results.Ok(new MeResponse(
            user.Id,
            user.UserName,
            user.DisplayName,
            user.TwoFactorEnabled,
            await users.CountRecoveryCodesAsync(user),
            permissions,
            current?.AbsoluteExpiresAt ?? DateTime.UtcNow,
            options.Value.IdleTimeoutMinutes));
    }

    private static async Task<IResult> ListSessionsAsync(HttpContext http, ISessionStore sessions)
    {
        var currentId = http.User.GetSessionId();
        var list = await sessions.ListActiveAsync(http.User.GetUserId()!.Value, http.RequestAborted);
        return Results.Ok(list.Select(s => new SessionResponse(
            s.Id, s.Id == currentId, s.CreatedAt, s.LastSeenAt, s.AbsoluteExpiresAt, s.AuthMethods, s.IpAddress, s.UserAgent)));
    }

    private static async Task<IResult> RevokeSessionAsync(Guid id, HttpContext http, ISessionStore sessions, IAuditWriter audit)
    {
        var userId = http.User.GetUserId()!.Value;
        // Villkoret på user_id gör att ett främmande sessions-ID ger 404, inte åtkomst.
        if (!await sessions.RevokeAsync(id, userId, SessionRevocationReasons.UserRevoked, http.RequestAborted))
        {
            return Results.NotFound();
        }

        await audit.WriteAsync(new AuditEvent(AuditOperations.SessionRevoked, AuditOutcome.Success, AuditActorKind.User,
            ActorUserId: userId, ResourceType: "core.session", ResourceId: id.ToString(), CorrelationId: http.TraceIdentifier), http.RequestAborted);

        if (id == http.User.GetSessionId())
        {
            await http.SignOutAsync(AuthSchemes.Application);
        }

        return Results.NoContent();
    }

    /// <summary>Lösenordsbyte återkallar alla sessioner, även den aktuella. Användaren loggar in igen.</summary>
    private static async Task<IResult> ChangePasswordAsync(
        ChangePasswordRequest request,
        HttpContext http,
        UserManager<UserAccount> users,
        ISessionStore sessions,
        IAuditWriter audit)
    {
        var user = await users.FindByIdAsync(http.User.GetUserId()!.Value.ToString());
        if (user is null)
        {
            return Results.Unauthorized();
        }

        if (string.IsNullOrEmpty(request.CurrentPassword) || string.IsNullOrEmpty(request.NewPassword) || request.NewPassword.Length > 256)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["newPassword"] = ["Ange nuvarande och nytt lösenord. Det nya får vara högst 256 tecken."],
            });
        }

        if (string.Equals(request.CurrentPassword, request.NewPassword, StringComparison.Ordinal))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["newPassword"] = ["Välj ett annat lösenord än det nuvarande."] });
        }

        var result = await users.ChangePasswordAsync(user, request.CurrentPassword, request.NewPassword);
        if (!result.Succeeded)
        {
            await audit.WriteAsync(new AuditEvent(AuditOperations.PasswordChanged, AuditOutcome.Failure, AuditActorKind.User,
                ActorUserId: user.Id, CorrelationId: http.TraceIdentifier,
                Details: new Dictionary<string, string?> { ["errors"] = string.Join(",", result.Errors.Select(e => e.Code)) }), http.RequestAborted);
            var field = result.Errors.Any(e => e.Code == nameof(IdentityErrorDescriber.PasswordMismatch)) ? "currentPassword" : "newPassword";
            return Results.ValidationProblem(new Dictionary<string, string[]> { [field] = result.Errors.Select(Translate).ToArray() });
        }

        var revoked = await sessions.RevokeAllAsync(user.Id, SessionRevocationReasons.PasswordChanged, null, http.RequestAborted);
        await audit.WriteAsync(new AuditEvent(AuditOperations.PasswordChanged, AuditOutcome.Success, AuditActorKind.User,
            ActorUserId: user.Id, CorrelationId: http.TraceIdentifier,
            Details: new Dictionary<string, string?> { ["sessions_revoked"] = revoked.ToString(System.Globalization.CultureInfo.InvariantCulture) }), http.RequestAborted);
        await http.SignOutAsync(AuthSchemes.Application);
        return Results.NoContent();
    }

    private static string Translate(IdentityError error) => error.Code switch
    {
        nameof(IdentityErrorDescriber.PasswordMismatch) => "Nuvarande lösenord stämmer inte.",
        nameof(IdentityErrorDescriber.PasswordTooShort) => "Lösenordet måste ha minst 12 tecken.",
        nameof(IdentityErrorDescriber.PasswordRequiresUniqueChars) => "Lösenordet måste innehålla minst 4 olika tecken.",
        _ => "Lösenordet kunde inte bytas.",
    };
}

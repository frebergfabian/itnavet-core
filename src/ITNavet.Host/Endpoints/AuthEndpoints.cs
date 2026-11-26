using System.Globalization;
using System.Security.Claims;
using System.Text;
using ITNavet.Core.Audit;
using ITNavet.Host.Security;
using ITNavet.Infrastructure.Identity;
using ITNavet.Infrastructure.Sessions;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
using QRCoder;

namespace ITNavet.Host.Endpoints;

public sealed record LoginRequest(string? UserName, string? Password);

public sealed record LoginResponse(string Next);

public sealed record CodeRequest(string? Code);

public sealed record EnrollmentResponse(string SharedKey, string QrCodeDataUri);

public sealed record EnrollmentConfirmed(IReadOnlyList<string> RecoveryCodes);

public sealed record RecoveryLoginResponse(int RemainingRecoveryCodes);

public sealed record ReauthRequest(string? Password, string? Code);

/// <summary>
/// Lokal administratörsinloggning: lösenord, därefter TOTP eller återställningskod.
/// Alla felvägar ger samma svar så att svaret inte avslöjar om ett konto finns, är spärrat
/// eller inaktiverat. Den verkliga orsaken skrivs till audit.
/// </summary>
internal static class AuthEndpoints
{
    private const string Issuer = "IT-NAVET";
    private const string GenericLoginFailure = "Inloggningen misslyckades. Kontrollera användarnamn och lösenord.";
    private const string GenericCodeFailure = "Koden kunde inte verifieras. Försök igen med en ny kod.";

    // Används för att lägga lika mycket tid på okända konton som på kända (skydd mot tidsbaserad uppräkning).
    private static readonly Lazy<string> DummyHash = new(() =>
        new PasswordHasher<UserAccount>().HashPassword(new UserAccount(), Guid.NewGuid().ToString()));

    public static void MapAuthEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/auth").WithTags("Autentisering");

        group.MapGet("/csrf", (HttpContext http, IAntiforgery antiforgery) =>
            Results.Ok(new { token = antiforgery.GetAndStoreTokens(http).RequestToken }));

        group.MapPost("/login", LoginAsync).RequireRateLimiting(RateLimitPolicies.Auth);
        group.MapPost("/mfa", VerifyMfaAsync).RequireRateLimiting(RateLimitPolicies.Auth);
        group.MapPost("/recovery", RecoveryAsync).RequireRateLimiting(RateLimitPolicies.Auth);
        group.MapPost("/enrollment", StartEnrollmentAsync).RequireRateLimiting(RateLimitPolicies.Auth);
        group.MapPost("/enrollment/confirm", ConfirmEnrollmentAsync).RequireRateLimiting(RateLimitPolicies.Auth);
        group.MapPost("/logout", LogoutAsync).RequireAuthorization();
        group.MapPost("/reauthenticate", ReauthenticateAsync).RequireRateLimiting(RateLimitPolicies.Auth).RequireAuthorization();
        group.MapGet("/providers", (IdentityProviderRegistry registry) => Results.Ok(registry.Providers));
        group.MapGet("/oidc/{key}/login", (string key, IdentityProviderRegistry registry) =>
            registry.Providers.Any(p => p.Key == key)
                ? Results.Challenge(new AuthenticationProperties { RedirectUri = "/" }, [AuthSchemes.OidcPrefix + key])
                : Results.NotFound());
    }

    private static async Task<IResult> LoginAsync(
        LoginRequest request,
        HttpContext http,
        UserManager<UserAccount> users,
        SignInManager<UserAccount> signIn,
        IPasswordHasher<UserAccount> hasher,
        IAuditWriter audit)
    {
        var ct = http.RequestAborted;
        if (string.IsNullOrWhiteSpace(request.UserName) || string.IsNullOrEmpty(request.Password) ||
            request.UserName.Length > 100 || request.Password.Length > 256)
        {
            return Fail(GenericLoginFailure);
        }

        await http.SignOutAsync(AuthSchemes.Partial);
        var user = await users.FindByNameAsync(request.UserName.Trim());
        if (user is null || !user.IsActive || user.PasswordHash is null)
        {
            hasher.VerifyHashedPassword(new UserAccount(), DummyHash.Value, request.Password);
            await audit.WriteAsync(Event(http, AuditOperations.LoginPassword, AuditOutcome.Failure, user?.Id,
                ("reason", user is null ? "unknown_account" : !user.IsActive ? "inactive_account" : "no_local_password")), ct);
            return Fail(GenericLoginFailure);
        }

        var result = await signIn.CheckPasswordSignInAsync(user, request.Password, lockoutOnFailure: true);
        if (result.IsLockedOut)
        {
            await audit.WriteAsync(Event(http, AuditOperations.AccountLockedOut, AuditOutcome.Denied, user.Id, ("stage", "password")), ct);
            return Fail(GenericLoginFailure);
        }

        if (!result.Succeeded)
        {
            await audit.WriteAsync(Event(http, AuditOperations.LoginPassword, AuditOutcome.Failure, user.Id, ("reason", "wrong_password")), ct);
            return Fail(GenericLoginFailure);
        }

        // Lösenordet ensamt ger aldrig en session. Antingen MFA eller tvingande MFA-registrering.
        var stage = user.TwoFactorEnabled ? ItNavetClaims.StageMfa : ItNavetClaims.StageEnroll;
        await SessionSignIn.SignInPartialAsync(http, user, stage);
        await audit.WriteAsync(Event(http, AuditOperations.LoginPassword, AuditOutcome.Success, user.Id, ("next", stage)), ct);
        return Results.Ok(new LoginResponse(stage));
    }

    private static async Task<IResult> VerifyMfaAsync(
        CodeRequest request,
        HttpContext http,
        UserManager<UserAccount> users,
        TotpReplayGuard replay,
        SessionSignIn sessions,
        IAuditWriter audit)
    {
        var ct = http.RequestAborted;
        var user = await GetPartialUserAsync(http, users, ItNavetClaims.StageMfa);
        if (user is null)
        {
            return PartialExpired();
        }

        if (await users.IsLockedOutAsync(user))
        {
            await audit.WriteAsync(Event(http, AuditOperations.AccountLockedOut, AuditOutcome.Denied, user.Id, ("stage", "mfa")), ct);
            await http.SignOutAsync(AuthSchemes.Partial);
            return Fail(GenericCodeFailure);
        }

        var code = NormalizeTotp(request.Code);
        var valid = code is not null &&
            await users.VerifyTwoFactorTokenAsync(user, TokenOptions.DefaultAuthenticatorProvider, code) &&
            await replay.TryConsumeAsync(user.Id, code, ct);

        if (!valid)
        {
            await users.AccessFailedAsync(user);
            await audit.WriteAsync(Event(http, AuditOperations.LoginMfa, AuditOutcome.Failure, user.Id, ("reason", "invalid_or_reused_code")), ct);
            return Fail(GenericCodeFailure);
        }

        await users.ResetAccessFailedCountAsync(user);
        var sessionId = await sessions.SignInAsync(http, user, "pwd otp");
        await audit.WriteAsync(Event(http, AuditOperations.LoginMfa, AuditOutcome.Success, user.Id, ("session", sessionId.ToString())), ct);
        return Results.NoContent();
    }

    private static async Task<IResult> RecoveryAsync(
        CodeRequest request,
        HttpContext http,
        UserManager<UserAccount> users,
        SessionSignIn sessions,
        IAuditWriter audit)
    {
        var ct = http.RequestAborted;
        var user = await GetPartialUserAsync(http, users, ItNavetClaims.StageMfa);
        if (user is null)
        {
            return PartialExpired();
        }

        if (await users.IsLockedOutAsync(user))
        {
            await audit.WriteAsync(Event(http, AuditOperations.AccountLockedOut, AuditOutcome.Denied, user.Id, ("stage", "recovery")), ct);
            await http.SignOutAsync(AuthSchemes.Partial);
            return Fail(GenericCodeFailure);
        }

        var code = request.Code?.Trim();
        if (string.IsNullOrEmpty(code) || code.Length > 32 || !(await users.RedeemTwoFactorRecoveryCodeAsync(user, code)).Succeeded)
        {
            await users.AccessFailedAsync(user);
            await audit.WriteAsync(Event(http, AuditOperations.LoginRecoveryCode, AuditOutcome.Failure, user.Id), ct);
            return Fail(GenericCodeFailure);
        }

        await users.ResetAccessFailedCountAsync(user);
        var remaining = await users.CountRecoveryCodesAsync(user);
        var sessionId = await sessions.SignInAsync(http, user, "pwd recovery");
        await audit.WriteAsync(Event(http, AuditOperations.LoginRecoveryCode, AuditOutcome.Success, user.Id,
            ("session", sessionId.ToString()), ("remaining", remaining.ToString(CultureInfo.InvariantCulture))), ct);
        return Results.Ok(new RecoveryLoginResponse(remaining));
    }

    /// <summary>
    /// Startar TOTP-registrering. Hemligheten och QR-koden visas endast här, i delsteget efter
    /// godkänt lösenord för ett konto som ännu inte har MFA. Ett nytt anrop ersätter hemligheten.
    /// </summary>
    private static async Task<IResult> StartEnrollmentAsync(HttpContext http, UserManager<UserAccount> users)
    {
        var user = await GetPartialUserAsync(http, users, ItNavetClaims.StageEnroll);
        if (user is null || user.TwoFactorEnabled)
        {
            return PartialExpired();
        }

        await users.ResetAuthenticatorKeyAsync(user);
        // ResetAuthenticatorKeyAsync byter säkerhetsstämpel; förnya delsteget med den nya.
        await SessionSignIn.SignInPartialAsync(http, user, ItNavetClaims.StageEnroll);

        var key = await users.GetAuthenticatorKeyAsync(user) ?? throw new InvalidOperationException("TOTP-nyckel saknas.");
        var label = Uri.EscapeDataString($"{Issuer}:{user.UserName}");
        var uri = $"otpauth://totp/{label}?secret={key}&issuer={Uri.EscapeDataString(Issuer)}&digits=6&period=30";

        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(uri, QRCodeGenerator.ECCLevel.M);
        var svg = new SvgQRCode(data).GetGraphic(4);
        var dataUri = "data:image/svg+xml;base64," + Convert.ToBase64String(Encoding.UTF8.GetBytes(svg));

        return Results.Ok(new EnrollmentResponse(FormatKey(key), dataUri));
    }

    private static async Task<IResult> ConfirmEnrollmentAsync(
        CodeRequest request,
        HttpContext http,
        UserManager<UserAccount> users,
        TotpReplayGuard replay,
        SessionSignIn sessions,
        IAuditWriter audit)
    {
        var ct = http.RequestAborted;
        var user = await GetPartialUserAsync(http, users, ItNavetClaims.StageEnroll);
        if (user is null || user.TwoFactorEnabled || user.AuthenticatorKeyProtected is null)
        {
            return PartialExpired();
        }

        var code = NormalizeTotp(request.Code);
        var valid = code is not null &&
            await users.VerifyTwoFactorTokenAsync(user, TokenOptions.DefaultAuthenticatorProvider, code) &&
            await replay.TryConsumeAsync(user.Id, code, ct);
        if (!valid)
        {
            await audit.WriteAsync(Event(http, AuditOperations.MfaEnrolled, AuditOutcome.Failure, user.Id, ("reason", "invalid_code")), ct);
            return Fail("Koden stämmer inte. Kontrollera att klockan i enheten går rätt och ange en ny kod.");
        }

        await users.SetTwoFactorEnabledAsync(user, true);
        var codes = (await users.GenerateNewTwoFactorRecoveryCodesAsync(user, 10))?.ToList() ?? [];
        await users.ResetAccessFailedCountAsync(user);
        var sessionId = await sessions.SignInAsync(http, user, "pwd otp");
        await audit.WriteAsync(Event(http, AuditOperations.MfaEnrolled, AuditOutcome.Success, user.Id, ("session", sessionId.ToString())), ct);
        return Results.Ok(new EnrollmentConfirmed(codes));
    }

    /// <summary>
    /// Förnyad inloggning för skyddade åtgärder: lösenord och en ny engångskod. Gäller i tio minuter
    /// för den aktuella sessionen. Felaktiga försök räknas mot spärren.
    /// </summary>
    private static async Task<IResult> ReauthenticateAsync(
        ReauthRequest request,
        HttpContext http,
        UserManager<UserAccount> users,
        TotpReplayGuard replay,
        ISessionStore sessions,
        IAuditWriter audit)
    {
        var ct = http.RequestAborted;
        var sessionId = http.User.GetSessionId();
        var user = http.User.GetUserId() is { } id ? await users.FindByIdAsync(id.ToString()) : null;
        if (user is null || sessionId is null || !http.User.IsInteractiveMfaSession() || await users.IsLockedOutAsync(user))
        {
            return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Förnyad inloggning är inte möjlig för sessionen");
        }

        var code = NormalizeTotp(request.Code);
        var ok = !string.IsNullOrEmpty(request.Password) && request.Password.Length <= 256 &&
            await users.CheckPasswordAsync(user, request.Password) && code is not null &&
            await users.VerifyTwoFactorTokenAsync(user, TokenOptions.DefaultAuthenticatorProvider, code) &&
            await replay.TryConsumeAsync(user.Id, code, ct);
        if (!ok)
        {
            await users.AccessFailedAsync(user);
            await audit.WriteAsync(Event(http, AccessAuditOperations.Reauthenticated, AuditOutcome.Failure, user.Id), ct);
            return Fail("Lösenord eller engångskod stämmer inte.");
        }

        await users.ResetAccessFailedCountAsync(user);
        await sessions.MarkReauthenticatedAsync(sessionId.Value, ct);
        await audit.WriteAsync(Event(http, AccessAuditOperations.Reauthenticated, AuditOutcome.Success, user.Id), ct);
        return Results.NoContent();
    }

    private static async Task<IResult> LogoutAsync(HttpContext http, ISessionStore sessions, IAuditWriter audit)
    {
        var userId = http.User.GetUserId();
        var sessionId = http.User.GetSessionId();
        if (userId is not null && sessionId is not null)
        {
            await sessions.RevokeAsync(sessionId.Value, userId.Value, SessionRevocationReasons.Logout, http.RequestAborted);
            await audit.WriteAsync(Event(http, AuditOperations.Logout, AuditOutcome.Success, userId), http.RequestAborted);
        }

        await http.SignOutAsync(AuthSchemes.Application);
        await http.SignOutAsync(AuthSchemes.Partial);
        // Be webbläsaren tömma användarspecifikt tillstånd (cache och lagring) för ursprunget.
        http.Response.Headers["Clear-Site-Data"] = "\"cache\", \"storage\"";
        return Results.NoContent();
    }

    private static async Task<UserAccount?> GetPartialUserAsync(HttpContext http, UserManager<UserAccount> users, string stage)
    {
        var result = await http.AuthenticateAsync(AuthSchemes.Partial);
        if (!result.Succeeded || result.Principal.FindFirstValue(ItNavetClaims.Stage) != stage)
        {
            return null;
        }

        var user = await users.FindByIdAsync(result.Principal.FindFirstValue(ClaimTypes.NameIdentifier) ?? "");
        if (user is null || !user.IsActive || user.SecurityStamp != result.Principal.FindFirstValue("stamp"))
        {
            await http.SignOutAsync(AuthSchemes.Partial);
            return null;
        }

        return user;
    }

    private static string? NormalizeTotp(string? code)
    {
        var digits = code?.Replace(" ", "", StringComparison.Ordinal).Replace("-", "", StringComparison.Ordinal);
        return digits is { Length: 6 } && digits.All(char.IsAsciiDigit) ? digits : null;
    }

    private static string FormatKey(string key)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < key.Length; i += 4)
        {
            if (i > 0)
            {
                sb.Append(' ');
            }

            sb.Append(key.AsSpan(i, Math.Min(4, key.Length - i)));
        }

        return sb.ToString().ToLowerInvariant();
    }

    private static IResult Fail(string detail) =>
        Results.Problem(statusCode: StatusCodes.Status401Unauthorized, title: "Inloggningen misslyckades", detail: detail);

    private static IResult PartialExpired() =>
        Results.Problem(statusCode: StatusCodes.Status401Unauthorized, title: "Inloggningssteget har gått ut",
            detail: "Börja om inloggningen med användarnamn och lösenord.");

    private static AuditEvent Event(HttpContext http, string operation, AuditOutcome outcome, Guid? userId, params (string Key, string? Value)[] details) =>
        new(operation, outcome, userId is null ? AuditActorKind.Anonymous : AuditActorKind.User,
            ActorUserId: userId,
            CorrelationId: http.TraceIdentifier,
            IpAddress: http.Connection.RemoteIpAddress?.ToString(),
            Details: details.Length == 0 ? null : details.ToDictionary(d => d.Key, d => d.Value));
}

using System.Security.Claims;
using System.Text.Encodings.Web;
using ITNavet.Core.Audit;
using ITNavet.Infrastructure.Access;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace ITNavet.Host.Security;

public sealed class ApiKeyOptions : AuthenticationSchemeOptions;

/// <summary>
/// Autentisering med integrationsnyckel i headern <c>Authorization: ApiKey itn_...</c>.
/// Nyckeln godtas aldrig i URL eller cookie. Principalen har varken session eller MFA och
/// kan därför aldrig nå /admin.
/// </summary>
internal sealed class ApiKeyHandler(
    IOptionsMonitor<ApiKeyOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    ServiceIdentityStore store,
    IAuditWriter audit) : AuthenticationHandler<ApiKeyOptions>(options, logger, encoder)
{
    private const string Prefix = "ApiKey ";

    public static bool HasApiKey(HttpRequest request) =>
        request.Headers.Authorization.ToString().StartsWith(Prefix, StringComparison.Ordinal);

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var header = Request.Headers.Authorization.ToString();
        if (!header.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return AuthenticateResult.NoResult();
        }

        var service = await store.AuthenticateAsync(header[Prefix.Length..].Trim(), Context.RequestAborted);
        if (service is null)
        {
            await audit.WriteAsync(new AuditEvent(AccessAuditOperations.ServiceKeyRejected, AuditOutcome.Denied, AuditActorKind.Anonymous,
                CorrelationId: Context.TraceIdentifier, IpAddress: Context.Connection.RemoteIpAddress?.ToString()), Context.RequestAborted);
            return AuthenticateResult.Fail("Ogiltig nyckel.");
        }

        var identity = new ClaimsIdentity(
            [
                new Claim(ItNavetClaims.ServiceIdentity, service.ServiceIdentityId.ToString()),
                new Claim(ClaimTypes.Name, service.Name),
                new Claim("itnavet:key", service.KeyId.ToString()),
            ],
            AuthSchemes.ApiKey);
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), AuthSchemes.ApiKey));
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status401Unauthorized;
        return Task.CompletedTask;
    }
}

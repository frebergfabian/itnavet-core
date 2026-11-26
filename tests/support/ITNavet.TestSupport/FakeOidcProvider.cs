using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace ITNavet.TestSupport;

/// <summary>Vad testprovidern ska lägga i nästa id_token.</summary>
public sealed class FakeIdentity
{
    public string Subject { get; set; } = Guid.NewGuid().ToString("N");

    public string Name { get; set; } = "Syntetisk Medarbetare";

    public string? Email { get; set; }

    /// <summary>null = inget gruppanspråk alls.</summary>
    public IReadOnlyList<string>? Groups { get; set; }

    /// <summary>Simulerar Entras "groups overage": gruppanspråket ersatt med en hänvisning.</summary>
    public bool GroupsOverage { get; set; }

    /// <summary>Utfärdare i token (för förfalskningstest). null = providerns riktiga issuer.</summary>
    public string? ForgedIssuer { get; set; }

    public string? Audience { get; set; }

    /// <summary>Signera med en annan nyckel än den som publiceras i JWKS.</summary>
    public bool SignWithUnknownKey { get; set; }
}

/// <summary>
/// Minimal OpenID Connect-provider för integrationstester. Implementerar discovery, JWKS,
/// authorization code med PKCE (S256) och token-endpoint med klienthemlighet. Den används som
/// backchannel-hanterare; "webbläsarsteget" (authorize) utförs av testet via <see cref="AuthorizeAsync"/>.
/// </summary>
public sealed class FakeOidcProvider : HttpMessageHandler
{
    public const string Issuer = "https://fake-idp.test";
    public const string ClientId = "itnavet-test";
    public const string ClientSecret = "syntetisk-klienthemlighet";

    private readonly RsaSecurityKey _key = new(RSA.Create(2048)) { KeyId = "test-key-1" };
    private readonly RsaSecurityKey _otherKey = new(RSA.Create(2048)) { KeyId = "test-key-1" };
    private readonly ConcurrentDictionary<string, (string Nonce, string Challenge, string RedirectUri, FakeIdentity Identity)> _codes = new();

    public FakeIdentity NextIdentity { get; set; } = new();

    public int TokenRequests { get; private set; }

    /// <summary>
    /// Tar emot appens omdirigering till authorize, "loggar in" användaren och returnerar
    /// callback-URL:en som webbläsaren skulle skickas till.
    /// </summary>
    public string Authorize(Uri authorizeUrl, FakeIdentity identity)
    {
        var q = System.Web.HttpUtility.ParseQueryString(authorizeUrl.Query);
        if (q["client_id"] != ClientId || q["response_type"] != "code" || q["code_challenge_method"] != "S256")
        {
            throw new InvalidOperationException("Oväntad authorize-begäran.");
        }

        var code = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        _codes[code] = (q["nonce"]!, q["code_challenge"]!, q["redirect_uri"]!, identity);
        var callback = new UriBuilder(q["redirect_uri"]!) { Query = $"code={code}&state={Uri.EscapeDataString(q["state"]!)}" };
        return callback.Uri.PathAndQuery;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.AbsolutePath;
        return path switch
        {
            "/.well-known/openid-configuration" => Json(new
            {
                issuer = Issuer,
                authorization_endpoint = $"{Issuer}/authorize",
                token_endpoint = $"{Issuer}/token",
                jwks_uri = $"{Issuer}/jwks",
                response_types_supported = new[] { "code" },
                subject_types_supported = new[] { "public" },
                id_token_signing_alg_values_supported = new[] { "RS256" },
                code_challenge_methods_supported = new[] { "S256" },
            }),
            "/jwks" => Json(new { keys = new[] { JsonWebKeyConverter.ConvertFromRSASecurityKey(_key) } }),
            "/token" => await TokenAsync(request),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        };
    }

    private async Task<HttpResponseMessage> TokenAsync(HttpRequestMessage request)
    {
        TokenRequests++;
        var form = System.Web.HttpUtility.ParseQueryString(await request.Content!.ReadAsStringAsync());
        if (form["client_id"] != ClientId || form["client_secret"] != ClientSecret || form["grant_type"] != "authorization_code" ||
            !_codes.TryRemove(form["code"] ?? "", out var grant) || form["redirect_uri"] != grant.RedirectUri)
        {
            return new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("{\"error\":\"invalid_grant\"}", Encoding.UTF8, "application/json") };
        }

        var verifierHash = Base64UrlEncoder.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(form["code_verifier"] ?? "")));
        if (verifierHash != grant.Challenge)
        {
            return new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("{\"error\":\"invalid_grant\"}", Encoding.UTF8, "application/json") };
        }

        var accessToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        var atHash = Base64UrlEncoder.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(accessToken))[..16]);
        var id = grant.Identity;
        var claims = new Dictionary<string, object>
        {
            ["sub"] = id.Subject,
            ["name"] = id.Name,
            ["nonce"] = grant.Nonce,
            ["at_hash"] = atHash,
        };
        if (id.Email is not null)
        {
            claims["email"] = id.Email;
        }

        if (id.GroupsOverage)
        {
            claims["_claim_names"] = new Dictionary<string, string> { ["groups"] = "src1" };
        }
        else if (id.Groups is not null)
        {
            claims["groups"] = id.Groups.ToArray();
        }

        var handler = new JsonWebTokenHandler();
        var idToken = handler.CreateToken(new SecurityTokenDescriptor
        {
            Issuer = id.ForgedIssuer ?? Issuer,
            Audience = id.Audience ?? ClientId,
            Claims = claims,
            IssuedAt = DateTime.UtcNow,
            NotBefore = DateTime.UtcNow.AddSeconds(-5),
            Expires = DateTime.UtcNow.AddMinutes(5),
            SigningCredentials = new SigningCredentials(id.SignWithUnknownKey ? _otherKey : _key, SecurityAlgorithms.RsaSha256),
        });

        return Json(new { access_token = accessToken, token_type = "Bearer", expires_in = 300, id_token = idToken });
    }

    private static HttpResponseMessage Json(object body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
    };

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _key.Rsa.Dispose();
            _otherKey.Rsa.Dispose();
        }

        base.Dispose(disposing);
    }
}

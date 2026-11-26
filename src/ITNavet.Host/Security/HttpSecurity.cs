using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Antiforgery;

namespace ITNavet.Host.Security;

internal static partial class HttpSecurity
{
    public const string CorrelationHeader = "X-Correlation-ID";
    public const string CsrfHeader = "X-CSRF-TOKEN";

    private const string ContentSecurityPolicy =
        "default-src 'self'; script-src 'self'; style-src 'self'; img-src 'self' data:; font-src 'self'; " +
        "connect-src 'self'; manifest-src 'self'; worker-src 'self'; object-src 'none'; base-uri 'none'; " +
        "form-action 'self'; frame-ancestors 'none'";

    /// <summary>Korrelations-ID från klienten godtas bara i ett säkert format; annars skapas ett nytt.</summary>
    public static IApplicationBuilder UseCorrelationId(this IApplicationBuilder app) => app.Use(async (ctx, next) =>
    {
        var incoming = ctx.Request.Headers[CorrelationHeader].ToString();
        ctx.TraceIdentifier = SafeCorrelationId().IsMatch(incoming) ? incoming : Guid.NewGuid().ToString("N");
        ctx.Response.Headers[CorrelationHeader] = ctx.TraceIdentifier;
        await next();
    });

    public static IApplicationBuilder UseSecurityHeaders(this IApplicationBuilder app) => app.Use(async (ctx, next) =>
    {
        var headers = ctx.Response.Headers;
        headers.ContentSecurityPolicy = ContentSecurityPolicy;
        headers.XContentTypeOptions = "nosniff";
        headers.XFrameOptions = "DENY";
        headers["Referrer-Policy"] = "no-referrer";
        headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=(), payment=()";
        headers["Cross-Origin-Opener-Policy"] = "same-origin";
        headers["Cross-Origin-Resource-Policy"] = "same-origin";

        var path = ctx.Request.Path;
        if (path.StartsWithSegments("/api") || path.StartsWithSegments("/health"))
        {
            // API-svar, sessionssvar och administrationsdata får aldrig cachas.
            headers.CacheControl = "no-cache, no-store";
            headers.Pragma = "no-cache";
        }

        await next();
    });

    /// <summary>
    /// CSRF-skydd för alla ändrande API-anrop, även inloggning. Token hämtas från
    /// GET /api/v1/auth/csrf och skickas i headern X-CSRF-TOKEN. Cookies är dessutom SameSite=Strict.
    /// </summary>
    public static IApplicationBuilder UseApiAntiforgery(this IApplicationBuilder app) => app.Use(async (ctx, next) =>
    {
        // API-nyckelanrop bär inga omgivande inloggningsuppgifter (cookies) och kan inte förfalskas
        // av en annan webbplats utan CORS, så de undantas. Cookieanrop kontrolleras alltid.
        if (ctx.Request.Path.StartsWithSegments("/api") && !IsSafe(ctx.Request.Method) && !ApiKeyHandler.HasApiKey(ctx.Request))
        {
            var antiforgery = ctx.RequestServices.GetRequiredService<IAntiforgery>();
            if (!await antiforgery.IsRequestValidAsync(ctx))
            {
                await Results.Problem(
                    statusCode: StatusCodes.Status400BadRequest,
                    title: "Ogiltig eller saknad CSRF-token",
                    detail: "Ladda om sidan och försök igen.",
                    type: "https://itnavet.se/problems/csrf").ExecuteAsync(ctx);
                return;
            }
        }

        await next();
    });

    private static bool IsSafe(string method) =>
        HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsOptions(method);

    [GeneratedRegex("^[A-Za-z0-9-]{8,64}$")]
    private static partial Regex SafeCorrelationId();
}

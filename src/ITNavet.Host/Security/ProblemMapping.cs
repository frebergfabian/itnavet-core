using ITNavet.Core.Common;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;

namespace ITNavet.Host.Security;

/// <summary>Kontrollerade domänfel blir ProblemDetails. Övriga fel blir 500 utan detaljer.</summary>
internal sealed class DomainExceptionHandler(IProblemDetailsService problems) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext http, Exception exception, CancellationToken cancellationToken)
    {
        if (exception is not DomainException domain)
        {
            return false;
        }

        var (status, title, type) = domain switch
        {
            NotFoundException => (404, "Resursen finns inte", "not_found"),
            ForbiddenException => (403, "Åtkomst nekad", "forbidden"),
            ReauthenticationRequiredException => (403, "Förnyad inloggning krävs", "reauthentication_required"),
            ConcurrencyException => (412, "Resursen har ändrats", "concurrency"),
            PreconditionRequiredException => (428, "Version saknas", "precondition_required"),
            ConflictException => (409, "Konflikt", "conflict"),
            ITNavet.Core.Cases.CaseNumberExhaustedException => (409, "Ärendenummer slut för perioden", "case_number_exhausted"),
            ValidationException => (400, "Uppgifterna är inte giltiga", "validation"),
            _ => (400, "Felaktig begäran", "bad_request"),
        };

        var details = new ProblemDetails
        {
            Status = status,
            Title = title,
            Detail = domain.Message,
            Type = $"https://itnavet.se/problems/{type}",
        };
        if (domain is ValidationException v)
        {
            details.Extensions["errors"] = v.Errors;
        }

        http.Response.StatusCode = status;
        return await problems.TryWriteAsync(new ProblemDetailsContext { HttpContext = http, ProblemDetails = details, Exception = exception });
    }
}

internal static class Versioning
{
    /// <summary>Läser versionen från If-Match ("3" eller W/"3"). Saknas den krävs den (428).</summary>
    public static int RequireIfMatch(HttpContext http)
    {
        var raw = http.Request.Headers.IfMatch.ToString().Trim();
        if (raw.StartsWith("W/", StringComparison.Ordinal))
        {
            raw = raw[2..];
        }

        raw = raw.Trim('"');
        return int.TryParse(raw, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var v)
            ? v
            : throw new PreconditionRequiredException();
    }

    public static void SetETag(HttpContext http, int version) => http.Response.Headers.ETag = $"\"{version}\"";
}

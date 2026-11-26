using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace ITNavet.TestSupport;

public sealed record EnrollmentInfo(string SharedKey, string QrCodeDataUri);

/// <summary>
/// En webbläsarlik klient: egen cookieburk och CSRF-token i minnet, precis som SPA:n.
/// Cookieburken hanteras uttryckligen så att tester kan återanvända en "stulen" cookie
/// efter utloggning och verifiera att servern själv har återkallat sessionen.
/// </summary>
public sealed class ApiClient(HttpClient http) : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly Dictionary<string, string> _cookies = new(StringComparer.Ordinal);
    private string? _csrf;

    public IReadOnlyDictionary<string, string> Cookies => _cookies;

    public List<string> LastSetCookieHeaders { get; } = [];

    /// <summary>Kopierar cookies (men inte CSRF-token) till en annan klient.</summary>
    public void CopyCookiesTo(ApiClient other)
    {
        foreach (var (k, v) in _cookies)
        {
            other._cookies[k] = v;
        }
    }

    public void SetCookie(string name, string value) => _cookies[name] = value;

    public HttpClient Http { get; } = http;

    public IReadOnlyList<string> RecoveryCodes { get; private set; } = [];

    public async Task RefreshCsrfAsync()
    {
        using var response = await SendAsync(HttpMethod.Get, "/api/v1/auth/csrf", withCsrf: false);
        await EnsureAsync(response, HttpStatusCode.OK);
        _csrf = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString();
    }

    public string? CsrfToken
    {
        get => _csrf;
        set => _csrf = value;
    }

    public async Task<HttpResponseMessage> SendAsync(HttpMethod method, string url, object? body = null, bool withCsrf = true, string? ifMatch = null)
    {
        if (withCsrf && _csrf is null && method != HttpMethod.Get)
        {
            await RefreshCsrfAsync();
        }

        using var request = new HttpRequestMessage(method, url);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, options: Json);
        }

        if (withCsrf && _csrf is not null)
        {
            request.Headers.Add("X-CSRF-TOKEN", _csrf);
        }

        if (ifMatch is not null)
        {
            request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        }

        if (_cookies.Count > 0)
        {
            request.Headers.Add("Cookie", string.Join("; ", _cookies.Select(c => $"{c.Key}={c.Value}")));
        }

        var response = await Http.SendAsync(request);
        StoreCookies(response);
        return response;
    }

    private void StoreCookies(HttpResponseMessage response)
    {
        LastSetCookieHeaders.Clear();
        if (!response.Headers.TryGetValues("Set-Cookie", out var values))
        {
            return;
        }

        foreach (var header in values)
        {
            LastSetCookieHeaders.Add(header);
            var first = header.Split(';')[0];
            var eq = first.IndexOf('=', StringComparison.Ordinal);
            var name = first[..eq].Trim();
            var value = first[(eq + 1)..].Trim();
            var expired = header.Contains("expires=Thu, 01 Jan 1970", StringComparison.OrdinalIgnoreCase);
            if (expired || value.Length == 0)
            {
                _cookies.Remove(name);
            }
            else
            {
                _cookies[name] = value;
            }
        }
    }

    public Task<HttpResponseMessage> PostAsync(string url, object? body = null, bool withCsrf = true) =>
        SendAsync(HttpMethod.Post, url, body ?? new { }, withCsrf);

    public Task<HttpResponseMessage> GetAsync(string url) => SendAsync(HttpMethod.Get, url, withCsrf: false);

    public Task<HttpResponseMessage> DeleteAsync(string url) => SendAsync(HttpMethod.Delete, url);

    /// <summary>Laddar upp en fil som multipart/form-data, som en webbläsare.</summary>
    public async Task<HttpResponseMessage> UploadAsync(string url, string fileName, byte[] content, bool withCsrf = true)
    {
        if (withCsrf && _csrf is null)
        {
            await RefreshCsrfAsync();
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        var form = new MultipartFormDataContent();
        form.Add(new ByteArrayContent(content), "file", fileName);
        request.Content = form;
        if (withCsrf && _csrf is not null)
        {
            request.Headers.Add("X-CSRF-TOKEN", _csrf);
        }

        if (_cookies.Count > 0)
        {
            request.Headers.Add("Cookie", string.Join("; ", _cookies.Select(c => $"{c.Key}={c.Value}")));
        }

        var response = await Http.SendAsync(request);
        StoreCookies(response);
        return response;
    }

    public Task<HttpResponseMessage> PutAsync(string url, object body, string? ifMatch) => SendAsync(HttpMethod.Put, url, body, ifMatch: ifMatch);

    /// <summary>POST som förväntar 200 och returnerar JSON.</summary>
    public async Task<JsonElement> PostOkAsync(string url, object? body = null)
    {
        var response = await PostAsync(url, body);
        await EnsureAsync(response, HttpStatusCode.OK);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    public async Task<JsonElement> GetOkAsync(string url)
    {
        var response = await GetAsync(url);
        await EnsureAsync(response, HttpStatusCode.OK);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    public async Task<string> LoginPasswordAsync(string userName, string password)
    {
        var response = await PostAsync("/api/v1/auth/login", new { userName, password });
        await EnsureAsync(response, HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("next").GetString()!;
    }

    public async Task<EnrollmentInfo> StartEnrollmentAsync()
    {
        var response = await PostAsync("/api/v1/auth/enrollment");
        await EnsureAsync(response, HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync<EnrollmentInfo>(Json))!;
    }

    public async Task ConfirmEnrollmentAsync(string code)
    {
        var response = await PostAsync("/api/v1/auth/enrollment/confirm", new { code });
        await EnsureAsync(response, HttpStatusCode.OK);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        RecoveryCodes = body.GetProperty("recoveryCodes").EnumerateArray().Select(e => e.GetString()!).ToList();
        // CSRF-token är bunden till identiteten och måste hämtas på nytt efter inloggning.
        await RefreshCsrfAsync();
    }

    public async Task VerifyMfaAsync(string code)
    {
        var response = await PostAsync("/api/v1/auth/mfa", new { code });
        await EnsureAsync(response, HttpStatusCode.NoContent);
        await RefreshCsrfAsync();
    }

    public static async Task EnsureAsync(HttpResponseMessage response, HttpStatusCode expected)
    {
        if (response.StatusCode != expected)
        {
            var body = await response.Content.ReadAsStringAsync();
            throw new HttpRequestException($"Förväntade {(int)expected}, fick {(int)response.StatusCode}: {body}");
        }
    }

    public void Dispose() => Http.Dispose();
}

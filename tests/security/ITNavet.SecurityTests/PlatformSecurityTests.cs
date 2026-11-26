using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using ITNavet.TestSupport;
using MySqlConnector;

namespace ITNavet.SecurityTests;

/// <summary>Databasrättigheter, HTTP-headers och felhantering.</summary>
public class PlatformSecurityTests(ItNavetApp app) : IClassFixture<ItNavetApp>
{
    private async Task<MySqlConnection> RuntimeAsync()
    {
        var c = new MySqlConnection(app.Database.RuntimeConnectionString);
        await c.OpenAsync();
        return c;
    }

    [Theory]
    [InlineData("CREATE TABLE core_evil (id INT)")]
    [InlineData("DROP TABLE core_user_session")]
    [InlineData("ALTER TABLE core_user ADD COLUMN evil INT")]
    [InlineData("TRUNCATE TABLE core_audit_event")]
    public async Task Runtime_account_cannot_run_ddl(string sql)
    {
        await using var c = await RuntimeAsync();
        var ex = await Assert.ThrowsAsync<MySqlException>(() => c.ExecuteAsync(sql));
        Assert.Contains("denied", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("UPDATE core_audit_event SET outcome = 'success'")]
    [InlineData("DELETE FROM core_audit_event")]
    [InlineData("UPDATE core_schema_migration SET checksum = 'x'")]
    [InlineData("UPDATE core_permission SET is_protected = 0")]
    public async Task Runtime_account_cannot_rewrite_audit_or_protected_catalog(string sql)
    {
        await using var c = await RuntimeAsync();
        var ex = await Assert.ThrowsAsync<MySqlException>(() => c.ExecuteAsync(sql));
        Assert.Contains("denied", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Security_headers_are_set()
    {
        using var client = app.CreateClient();
        var response = await client.GetAsync("/api/v1/me");
        var h = response.Headers;
        Assert.Contains("default-src 'self'", h.GetValues("Content-Security-Policy").Single(), StringComparison.Ordinal);
        Assert.Contains("frame-ancestors 'none'", h.GetValues("Content-Security-Policy").Single(), StringComparison.Ordinal);
        Assert.DoesNotContain("unsafe-inline", h.GetValues("Content-Security-Policy").Single(), StringComparison.Ordinal);
        Assert.DoesNotContain("unsafe-eval", h.GetValues("Content-Security-Policy").Single(), StringComparison.Ordinal);
        Assert.Equal("nosniff", h.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("DENY", h.GetValues("X-Frame-Options").Single());
        Assert.Equal("no-referrer", h.GetValues("Referrer-Policy").Single());
        Assert.True(response.Headers.CacheControl?.NoStore);
    }

    [Fact]
    public async Task Api_errors_are_problem_details_with_correlation_id_and_no_internals()
    {
        using var client = app.CreateClient();
        var response = await client.GetAsync("/api/v1/does-not-exist");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(response.Headers.GetValues("X-Correlation-ID").Single(), body.GetProperty("correlationId").GetString());
        Assert.DoesNotContain("   at ", body.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("bad id with spaces")]
    [InlineData("<script>alert(1)</script>")]
    [InlineData("short")]
    public async Task Unsafe_correlation_id_is_replaced(string incoming)
    {
        using var client = app.CreateClient();
        client.Http.DefaultRequestHeaders.TryAddWithoutValidation("X-Correlation-ID", incoming);
        var response = await client.GetAsync("/health/live");
        Assert.NotEqual(incoming, response.Headers.GetValues("X-Correlation-ID").Single());
    }

    [Fact]
    public async Task Safe_correlation_id_is_propagated()
    {
        using var client = app.CreateClient();
        client.Http.DefaultRequestHeaders.Add("X-Correlation-ID", "nginx-req-0123456789");
        var response = await client.GetAsync("/health/live");
        Assert.Equal("nginx-req-0123456789", response.Headers.GetValues("X-Correlation-ID").Single());
    }

    [Fact]
    public async Task Malformed_json_does_not_cause_server_error()
    {
        using var client = app.CreateClient();
        await client.RefreshCsrfAsync();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/login")
        {
            Content = new StringContent("{\"userName\": ", System.Text.Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("X-CSRF-TOKEN", client.CsrfToken);
        request.Headers.Add("Cookie", string.Join("; ", client.Cookies.Select(c => $"{c.Key}={c.Value}")));
        var response = await client.Http.SendAsync(request);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }
}

/// <summary>Om runtimekontot har fått för breda rättigheter ska readiness larma. Egen installation eftersom testet ändrar rättigheter.</summary>
public class RuntimePrivilegeDriftTests(ItNavetApp app) : IClassFixture<ItNavetApp>
{
    [Fact]
    public async Task Readiness_fails_when_runtime_account_has_database_level_privileges()
    {
        using var client = app.CreateClient();
        Assert.Equal("Healthy", await (await client.GetAsync("/health/ready")).Content.ReadAsStringAsync());

        await app.Database.ExecuteAsync($"GRANT ALL PRIVILEGES ON `{app.Database.Name}`.* TO {app.Database.RuntimeAccount}");
        try
        {
            var response = await client.GetAsync("/health/ready");
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.Equal("Unhealthy", await response.Content.ReadAsStringAsync());
        }
        finally
        {
            await app.Database.ExecuteAsync($"REVOKE ALL PRIVILEGES ON `{app.Database.Name}`.* FROM {app.Database.RuntimeAccount}");
        }
    }
}

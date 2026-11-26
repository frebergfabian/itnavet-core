using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ITNavet.Core.Cases;
using ITNavet.Infrastructure.Work;
using ITNavet.TestSupport;
using Microsoft.Extensions.DependencyInjection;

namespace ITNavet.IntegrationTests;

/// <summary>Leverans C: ärenden, numrering, idempotens, status, historik, kommentarer, bilagor och notifieringar.</summary>
public class CaseTests(ItNavetApp app) : IClassFixture<ItNavetApp>
{
    private readonly TestData _data = new(app);

    private async Task<(ApiClient Client, Guid UserId, Guid Org)> HandlerAsync(string name, params string[] extra)
    {
        var org = await _data.MunicipalityAsync();
        var user = await app.CreateUserAsync(name, $"handlaggare-{name}-1");
        var permissions = new[] { "core.cases.read", "core.cases.create", "core.cases.update" }.Concat(extra).ToArray();
        var role = await _data.RoleAsync($"test.handler.{string.Join('.', extra)}", permissions);
        await _data.AssignAsync(user.Id, role, "organisation", org);
        return (await app.LoginAsync(name, $"handlaggare-{name}-1"), user.Id, org);
    }

    private static async Task<JsonElement> CreateAsync(ApiClient client, Guid org, string title, Guid? assignee = null)
    {
        var response = await client.PostAsync("/api/v1/cases", new { organisationId = org, title, assigneeUserId = assignee });
        await ApiClient.EnsureAsync(response, HttpStatusCode.Created);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private CaseStore Store => app.Factory.Services.GetRequiredService<CaseStore>();

    [Fact]
    public async Task Created_case_gets_shared_monthly_number_and_history()
    {
        var (client, _, org) = await HandlerAsync("case.create");
        var created = await CreateAsync(client, org, "Trasig projektor i sal 3");
        var number = created.GetProperty("caseNumber").GetString()!;
        Assert.True(CaseNumbers.IsValid(number));
        var period = CaseNumbers.Period(DateTimeOffset.UtcNow, TimeZoneInfo.FindSystemTimeZoneById("Europe/Stockholm"));
        Assert.StartsWith($"IN-{period}-", number, StringComparison.Ordinal);
        Assert.Equal("new", created.GetProperty("statusKey").GetString());

        var history = await client.GetOkAsync($"/api/v1/cases/{created.GetProperty("id").GetGuid()}/history");
        Assert.Equal("created", history[0].GetProperty("action").GetString());
    }

    [Fact]
    public async Task Concurrent_creation_across_month_boundary_gives_unique_numbers()
    {
        // 2031-03-31 23:59:59.999 respektive 2031-04-01 00:00 svensk sommartid.
        var before = new DateTimeOffset(2031, 3, 31, 21, 59, 59, 999, TimeSpan.Zero);
        var after = new DateTimeOffset(2031, 3, 31, 22, 0, 0, TimeSpan.Zero);
        var org = await _data.MunicipalityAsync();
        var tasks = Enumerable.Range(0, 40).Select(i => Store.CreateAsync(
            new NewCase(org, null, "core.case", $"Samtidigt {i}", null, null, null, null, null, null),
            "user:test", CancellationToken.None, i % 2 == 0 ? before : after)).ToList();
        var results = await Task.WhenAll(tasks);

        var numbers = results.Select(r => r.Case.CaseNumber).ToList();
        Assert.Equal(40, numbers.Distinct().Count());
        var march = numbers.Where(n => n.StartsWith("IN-3103-", StringComparison.Ordinal)).Select(n => int.Parse(n[^5..], System.Globalization.CultureInfo.InvariantCulture)).Order().ToList();
        var april = numbers.Where(n => n.StartsWith("IN-3104-", StringComparison.Ordinal)).Select(n => int.Parse(n[^5..], System.Globalization.CultureInfo.InvariantCulture)).Order().ToList();
        Assert.Equal(Enumerable.Range(1, 20), march);
        Assert.Equal(Enumerable.Range(1, 20), april);
    }

    [Fact]
    public async Task Retries_with_same_idempotency_key_create_one_case()
    {
        var (client, _, org) = await HandlerAsync("case.idem");
        var key = Guid.NewGuid().ToString();
        async Task<HttpResponseMessage> Post(string title)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/cases") { Content = JsonContent.Create(new { organisationId = org, title }) };
            request.Headers.Add("Idempotency-Key", key);
            request.Headers.Add("X-CSRF-TOKEN", client.CsrfToken);
            request.Headers.Add("Cookie", string.Join("; ", client.Cookies.Select(c => $"{c.Key}={c.Value}")));
            return await client.Http.SendAsync(request);
        }

        await client.RefreshCsrfAsync();
        var responses = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Post("Samma begäran")));
        var ids = new HashSet<Guid>();
        foreach (var r in responses)
        {
            Assert.True(r.StatusCode is HttpStatusCode.Created or HttpStatusCode.OK, $"{r.StatusCode}: {await r.Content.ReadAsStringAsync()}");
            ids.Add((await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid());
        }

        Assert.Single(ids);
        Assert.Single(responses, r => r.StatusCode == HttpStatusCode.Created);
        Assert.Equal(HttpStatusCode.Conflict, (await Post("Annan begäran")).StatusCode);
    }

    [Fact]
    public async Task Exhausted_period_gives_controlled_error_without_wrap()
    {
        await app.Database.ExecuteAsync("INSERT INTO core_case_sequence (period, last_number) VALUES ('3105', 99999)");
        var org = await _data.MunicipalityAsync();
        var at = new DateTimeOffset(2031, 5, 15, 10, 0, 0, TimeSpan.Zero);
        await Assert.ThrowsAsync<CaseNumberExhaustedException>(() =>
            Store.CreateAsync(new NewCase(org, null, "core.case", "För många", null, null, null, null, null, null), "user:test", CancellationToken.None, at));
        Assert.Equal(99999, await app.Database.ScalarAsync<int>("SELECT last_number FROM core_case_sequence WHERE period = '3105'"));
        Assert.Equal(0, await app.Database.ScalarAsync<long>("SELECT COUNT(*) FROM core_case WHERE period = '3105'"));
    }

    [Fact]
    public async Task Status_follows_case_type_rules_and_versions()
    {
        var (client, _, org) = await HandlerAsync("case.status");
        var c = await CreateAsync(client, org, "Statusflöde");
        var id = c.GetProperty("id").GetGuid();
        var url = $"/api/v1/cases/{id}/status";

        Assert.Equal(HttpStatusCode.BadRequest, (await client.SendAsync(HttpMethod.Post, url, new { status = "waiting" }, ifMatch: "\"1\"")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.SendAsync(HttpMethod.Post, url, new { status = "closed" }, ifMatch: "\"1\"")).StatusCode);
        Assert.Equal(HttpStatusCode.PreconditionRequired, (await client.PostAsync(url, new { status = "in_progress" })).StatusCode);
        await ApiClient.EnsureAsync(await client.SendAsync(HttpMethod.Post, url, new { status = "in_progress" }, ifMatch: "\"1\""), HttpStatusCode.OK);
        Assert.Equal(HttpStatusCode.PreconditionFailed, (await client.SendAsync(HttpMethod.Post, url, new { status = "waiting" }, ifMatch: "\"1\"")).StatusCode);
        var closed = await client.SendAsync(HttpMethod.Post, url, new { status = "closed", resolution = "Projektorn bytt." }, ifMatch: "\"2\"");
        await ApiClient.EnsureAsync(closed, HttpStatusCode.OK);
        var detail = await client.GetOkAsync($"/api/v1/cases/{id}");
        Assert.True(detail.GetProperty("case").GetProperty("isClosed").GetBoolean());
        Assert.Equal("in_progress", detail.GetProperty("allowedNextStatuses")[0].GetProperty("statusKey").GetString());
        var history = await client.GetOkAsync($"/api/v1/cases/{id}/history");
        Assert.Equal(3, history.EnumerateArray().Count());
    }

    [Fact]
    public async Task Case_update_ignores_fields_outside_the_dto()
    {
        var (client, _, org) = await HandlerAsync("case.mass");
        var c = await CreateAsync(client, org, "Mass assignment");
        var id = c.GetProperty("id").GetGuid();
        var company = await _data.CompanyAsync("Annat bolag mass");
        var response = await client.PutAsync($"/api/v1/cases/{id}",
            new { title = "Ny titel", organisationId = company, caseNumber = "XX-0000-00001", statusKey = "closed", version = 99 }, "\"1\"");
        await ApiClient.EnsureAsync(response, HttpStatusCode.OK);
        var after = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(org, after.GetProperty("organisationId").GetGuid());
        Assert.Equal(c.GetProperty("caseNumber").GetString(), after.GetProperty("caseNumber").GetString());
        Assert.Equal("new", after.GetProperty("statusKey").GetString());
        Assert.Equal("Ny titel", after.GetProperty("title").GetString());
    }

    [Fact]
    public async Task Comments_are_sanitized_versioned_and_internal_ones_hidden()
    {
        var (writer, _, org) = await HandlerAsync("case.comment", "core.comments.internal");
        var (reader, _, _) = await HandlerAsync("case.comment.reader");
        var c = await CreateAsync(writer, org, "Kommentarer");
        var url = $"/api/v1/resources/{c.GetProperty("id").GetGuid()}/comments";

        var md = await writer.PostOkAsync(url, new { body = "**Viktigt** [klicka](javascript:alert(1)) <script>alert(2)</script> ![bild](https://evil/x.png)", format = "markdown" });
        var html = md.GetProperty("bodyHtml").GetString()!;
        Assert.Contains("<strong>Viktigt</strong>", html, StringComparison.Ordinal);
        Assert.DoesNotContain("javascript:", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<script", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<img", html, StringComparison.OrdinalIgnoreCase);

        await writer.PostOkAsync(url, new { body = "Intern notering", format = "text", @internal = true });
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.PostAsync(url, new { body = "Försök", format = "text", @internal = true })).StatusCode);
        var visible = await reader.GetOkAsync(url);
        Assert.DoesNotContain(visible.EnumerateArray(), x => x.GetProperty("isInternal").GetBoolean());
        Assert.Contains((await writer.GetOkAsync(url)).EnumerateArray(), x => x.GetProperty("isInternal").GetBoolean());

        var commentId = md.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.PutAsync($"{url}/{commentId}", new { body = "Ändrad av annan" }, "\"1\"")).StatusCode);
        await ApiClient.EnsureAsync(await writer.PutAsync($"{url}/{commentId}", new { body = "Ändrad text" }, "\"1\""), HttpStatusCode.OK);
        Assert.Equal(1, await app.Database.ScalarAsync<long>("SELECT COUNT(*) FROM core_comment_revision WHERE comment_id = @commentId", new { commentId }));
    }

    [Fact]
    public async Task Attachments_are_quarantined_scanned_and_downloaded_safely()
    {
        var (client, _, org) = await HandlerAsync("case.files");
        var c = await CreateAsync(client, org, "Bilagor");
        var url = $"/api/v1/resources/{c.GetProperty("id").GetGuid()}/attachments";
        var pdf = "%PDF-1.4\n% syntetisk testfil\n"u8.ToArray();

        var uploaded = await client.UploadAsync(url, "../../etc/rapport<1>.pdf", pdf);
        await ApiClient.EnsureAsync(uploaded, HttpStatusCode.OK);
        var view = await uploaded.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("available", view.GetProperty("status").GetString());
        Assert.Equal("rapport1.pdf", view.GetProperty("originalName").GetString());

        var download = await client.GetAsync($"{url}/{view.GetProperty("id").GetGuid()}/content");
        Assert.Equal(HttpStatusCode.OK, download.StatusCode);
        Assert.Equal("attachment", download.Content.Headers.ContentDisposition!.DispositionType);
        Assert.Contains("sandbox", download.Headers.GetValues("Content-Security-Policy").Single(), StringComparison.Ordinal);
        Assert.Equal(pdf, await download.Content.ReadAsByteArrayAsync());

        Assert.Equal(HttpStatusCode.BadRequest, (await client.UploadAsync(url, "sida.html", "<html><script>x</script></html>"u8.ToArray())).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.UploadAsync(url, "bild.svg", "<svg onload=alert(1)/>"u8.ToArray())).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.UploadAsync(url, "falsk.pdf", "inte en pdf"u8.ToArray())).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.UploadAsync(url, "tom.txt", [])).StatusCode);

        var infected = await client.UploadAsync(url, "virus.txt", "X5O!P%@AP[4\\PZX54(P^)7CC)7}$EICAR-STANDARD-ANTIVIRUS-TEST-FILE!$H+H*"u8.ToArray());
        var infectedView = await infected.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("infected", infectedView.GetProperty("status").GetString());
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"{url}/{infectedView.GetProperty("id").GetGuid()}/content")).StatusCode);
        Assert.Empty(Directory.GetFiles(Path.Combine(Path.GetDirectoryName(app.FilesPath)!, "quarantine")));
    }

    [Fact]
    public async Task Unavailable_scanner_leaves_file_pending_until_job_succeeds()
    {
        var (client, _, org) = await HandlerAsync("case.pending");
        var c = await CreateAsync(client, org, "Väntande skanning");
        var url = $"/api/v1/resources/{c.GetProperty("id").GetGuid()}/attachments";
        app.Scanner.Available = false;
        try
        {
            var view = await (await client.UploadAsync(url, "anteckning.txt", "Hej"u8.ToArray())).Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("pending_scan", view.GetProperty("status").GetString());
            var id = view.GetProperty("id").GetGuid();
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"{url}/{id}/content")).StatusCode);

            app.Scanner.Available = true;
            await app.Database.ExecuteAsync("UPDATE core_job SET run_after = UTC_TIMESTAMP(6) WHERE kind = 'core.attachments.scan'");
            await app.RunJobsAsync();
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"{url}/{id}/content")).StatusCode);
        }
        finally
        {
            app.Scanner.Available = true;
        }
    }

    [Fact]
    public async Task Oversized_upload_is_rejected()
    {
        var (client, _, org) = await HandlerAsync("case.big");
        var c = await CreateAsync(client, org, "Stor fil");
        var big = new byte[(25 * 1024 * 1024) + 1];
        "%PDF-"u8.CopyTo(big);
        var response = await client.UploadAsync($"/api/v1/resources/{c.GetProperty("id").GetGuid()}/attachments", "stor.pdf", big);
        Assert.True(response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.RequestEntityTooLarge, response.StatusCode.ToString());
        Assert.Equal(0, await app.Database.ScalarAsync<long>("SELECT COUNT(*) FROM core_attachment WHERE original_name = 'stor.pdf'"));
    }

    [Fact]
    public async Task Assignment_notifies_only_users_with_access_and_hides_after_access_loss()
    {
        var (owner, _, org) = await HandlerAsync("case.notify.owner");
        var (assignee, assigneeId, _) = await HandlerAsync("case.notify.assignee");
        var outsider = await app.CreateUserAsync("case.notify.outsider", "utanfor-12345678");

        var c = await CreateAsync(owner, org, "Tilldelning", assigneeId);
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.PostAsync("/api/v1/cases", new { organisationId = org, title = "x", assigneeUserId = outsider.Id })).StatusCode);
        await app.RunJobsAsync();

        var list = await assignee.GetOkAsync("/api/v1/notifications");
        var n = list.EnumerateArray().Single(x => x.GetProperty("kind").GetString() == "case.assigned");
        Assert.Contains(c.GetProperty("caseNumber").GetString()!, n.GetProperty("title").GetString(), StringComparison.Ordinal);
        Assert.DoesNotContain("Tilldelning", n.GetProperty("title").GetString(), StringComparison.Ordinal);

        await app.Database.ExecuteAsync("DELETE FROM core_role_assignment WHERE user_id = @assigneeId", new { assigneeId });
        await _data.GrantAsync(assigneeId, "core.people.read", "allow", "global", null);
        Assert.Empty((await assignee.GetOkAsync("/api/v1/notifications")).EnumerateArray());
    }

    [Fact]
    public async Task Search_and_export_only_cover_visible_cases()
    {
        var (client, _, org) = await HandlerAsync("case.search", "core.cases.export");
        var company = await _data.CompanyAsync("Sökbolaget");
        await CreateAsync(client, org, "Kaffebryggare synlig");
        await Store.CreateAsync(new NewCase(company, null, "core.case", "Kaffebryggare dold", null, null, null, null, null, null), "user:test", CancellationToken.None);
        await CreateAsync(client, org, "=HYPERLINK(\"http://evil\")");

        var search = await client.GetOkAsync("/api/v1/search?q=Kaffebryggare");
        Assert.Equal(1, search.GetProperty("caseTotal").GetInt32());
        var export = await client.GetAsync("/api/v1/cases/export?q=Kaffe");
        var csv = await export.Content.ReadAsStringAsync();
        Assert.Contains("Kaffebryggare synlig", csv, StringComparison.Ordinal);
        Assert.DoesNotContain("dold", csv, StringComparison.Ordinal);
        var formula = await (await client.GetAsync("/api/v1/cases/export?q=HYPERLINK")).Content.ReadAsStringAsync();
        Assert.Contains("\"'=HYPERLINK", formula, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/v1/cases?sort=title;DROP")).StatusCode);
    }
}

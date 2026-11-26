using Dapper;
using ITNavet.Core.Common;
using ITNavet.Core.Security;
using ITNavet.Infrastructure.Data;
using ITNavet.Infrastructure.Security;

namespace ITNavet.Infrastructure.Registers;

public sealed record Person(
    Guid Id,
    string DisplayName,
    string? Email,
    string? Phone,
    Guid HomeOrganisationId,
    Guid? HomeUnitId,
    string Source,
    string? ExternalSource,
    string? ExternalId,
    DateTime? LastSyncedAt,
    bool IsActive,
    int Version);

public sealed record PersonImportRow(string ExternalId, string DisplayName, string? Email, Guid HomeOrganisationId, Guid? HomeUnitId, bool IsActive);

public sealed record PersonImportResult(int Created, int Updated, int Unchanged, IReadOnlyList<string> Conflicts);

/// <summary>
/// Minimalt personregister. Personnummer lagras inte. För personer från en katalogkälla ägs
/// namn, e-post, hemvist och aktivstatus av källan; telefon ägs lokalt. Lokala ändringar av
/// katalogägda fält avvisas, och en synk skriver aldrig över lokalt ägda fält.
/// </summary>
public sealed class PersonStore
{
    public static readonly IReadOnlySet<string> DirectoryOwnedFields =
        new HashSet<string>(StringComparer.Ordinal) { "displayName", "email", "homeOrganisationId", "homeUnitId", "isActive" };

    private readonly IDbConnectionFactory _db;
    private readonly TimeProvider _time;

    public PersonStore(IDbConnectionFactory db, TimeProvider time)
    {
        DapperConfiguration.EnsureConfigured();
        _db = db;
        _time = time;
    }

    private const string Columns =
        """
        p.id AS Id, p.display_name AS DisplayName, p.email AS Email, p.phone AS Phone, p.home_organisation_id AS HomeOrganisationId,
        p.home_unit_id AS HomeUnitId, p.source AS Source, p.external_source AS ExternalSource, p.external_id AS ExternalId,
        p.last_synced_at AS LastSyncedAt, p.is_active AS IsActive, p.version AS Version
        """;

    public static AccessColumns AccessColumns { get; } = new("p.home_organisation_id", "p.home_unit_id", null, "p.id");

    /// <summary>Behörighetsfiltret läggs före COUNT och LIMIT så att dolda personer inte påverkar träffantalet.</summary>
    public async Task<PageResult<Person>> SearchAsync(IReadOnlyList<MatchingGrant> readGrants, string? query, PageRequest page, CancellationToken ct)
    {
        var p = new DynamicParameters();
        var filter = AccessSqlFilter.Build(readGrants, AccessColumns, p);
        var where = filter;
        if (!string.IsNullOrWhiteSpace(query))
        {
            where += " AND (p.display_name LIKE @q OR p.email LIKE @q)";
            p.Add("q", "%" + EscapeLike(query.Trim()[..Math.Min(query.Trim().Length, 100)]) + "%");
        }

        p.Add("limit", page.PageSize);
        p.Add("offset", page.Offset);
        await using var c = await _db.OpenAsync(ct);
        var total = await c.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM core_person p WHERE {where}", p);
        var items = (await c.QueryAsync<Person>(
            $"SELECT {Columns} FROM core_person p WHERE {where} ORDER BY p.display_name, p.id LIMIT @limit OFFSET @offset", p)).ToList();
        return new PageResult<Person>(items, total, page.Page, page.PageSize);
    }

    public async Task<Person?> GetAsync(Guid id, CancellationToken ct)
    {
        await using var c = await _db.OpenAsync(ct);
        return await c.QuerySingleOrDefaultAsync<Person>($"SELECT {Columns} FROM core_person p WHERE p.id = @id", new { id });
    }

    public async Task<Person> CreateAsync(string displayName, string? email, string? phone, Guid homeOrganisationId, Guid? homeUnitId, CancellationToken ct)
    {
        displayName = Guard.Text(displayName, "displayName", 200);
        email = ValidateEmail(email);
        phone = Guard.OptionalText(phone, "phone", 50);
        await using var c = await _db.OpenAsync(ct);
        await ValidateHomeAsync(c, homeOrganisationId, homeUnitId);
        var id = Guid.NewGuid();
        var now = _time.GetUtcNow().UtcDateTime;
        await c.ExecuteAsync(
            """
            INSERT INTO core_person (id, display_name, email, phone, home_organisation_id, home_unit_id, source, created_at, updated_at)
            VALUES (@id, @displayName, @email, @phone, @homeOrganisationId, @homeUnitId, 'local', @now, @now)
            """,
            new { id, displayName, email, phone, homeOrganisationId, homeUnitId, now });
        return (await GetAsync(id, ct))!;
    }

    /// <summary>
    /// Uppdaterar endast angivna fält (null = oförändrat). Katalogägda fält kan inte ändras lokalt
    /// för personer från en katalogkälla.
    /// </summary>
    public async Task<Person> UpdateAsync(Guid id, int version, IReadOnlyDictionary<string, object?> changes, CancellationToken ct)
    {
        var current = await GetAsync(id, ct) ?? throw new NotFoundException();
        if (current.Source == "directory")
        {
            var blocked = changes.Keys.Where(DirectoryOwnedFields.Contains).ToList();
            if (blocked.Count > 0)
            {
                throw new ValidationException(blocked.ToDictionary(
                    f => f, _ => new[] { "Fältet ägs av katalogkällan och ändras där." }));
            }
        }

        var displayName = changes.TryGetValue("displayName", out var dn) ? Guard.Text(dn as string, "displayName", 200) : current.DisplayName;
        var email = changes.TryGetValue("email", out var em) ? ValidateEmail(em as string) : current.Email;
        var phone = changes.TryGetValue("phone", out var ph) ? Guard.OptionalText(ph as string, "phone", 50) : current.Phone;
        var isActive = changes.TryGetValue("isActive", out var ia) && ia is bool b ? b : current.IsActive;

        await using var c = await _db.OpenAsync(ct);
        var rows = await c.ExecuteAsync(
            """
            UPDATE core_person SET display_name = @displayName, email = @email, phone = @phone, is_active = @isActive,
                updated_at = @now, version = version + 1
            WHERE id = @id AND version = @version
            """,
            new { id, version, displayName, email, phone, isActive, now = _time.GetUtcNow().UtcDateTime });
        await OrganisationStore.EnsureUpdatedAsync(c, null, rows, "core_person", id);
        return (await GetAsync(id, ct))!;
    }

    /// <summary>
    /// Import från en katalogkälla. Matchar på (källa, externt ID), aldrig på namn eller e-post.
    /// Skriver bara katalogägda fält. En lokal person med samma e-post länkas inte automatiskt utan
    /// redovisas som konflikt för manuell hantering.
    /// </summary>
    public async Task<PersonImportResult> ImportAsync(string source, IReadOnlyList<PersonImportRow> rows, CancellationToken ct)
    {
        source = Guard.Text(source, "source", 100);
        int created = 0, updated = 0, unchanged = 0;
        var conflicts = new List<string>();
        var now = _time.GetUtcNow().UtcDateTime;
        await using var c = await _db.OpenAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        foreach (var row in rows)
        {
            var externalId = Guard.Text(row.ExternalId, "externalId", 200);
            var name = Guard.Text(row.DisplayName, "displayName", 200);
            var email = ValidateEmail(row.Email);
            await ValidateHomeAsync(c, row.HomeOrganisationId, row.HomeUnitId, tx);

            var existing = await c.QuerySingleOrDefaultAsync<Person>(
                $"SELECT {Columns} FROM core_person p WHERE p.external_source = @source AND p.external_id = @externalId FOR UPDATE",
                new { source, externalId }, tx);
            if (existing is null)
            {
                if (email is not null && await c.ExecuteScalarAsync<int>(
                        "SELECT COUNT(*) FROM core_person WHERE source = 'local' AND email = @email", new { email }, tx) > 0)
                {
                    conflicts.Add($"{externalId}: lokal person med samma e-post finns; länkas inte automatiskt.");
                }

                await c.ExecuteAsync(
                    """
                    INSERT INTO core_person (id, display_name, email, home_organisation_id, home_unit_id, source, external_source, external_id,
                        last_synced_at, is_active, created_at, updated_at)
                    VALUES (@id, @name, @email, @org, @unit, 'directory', @source, @externalId, @now, @active, @now, @now)
                    """,
                    new { id = Guid.NewGuid(), name, email, org = row.HomeOrganisationId, unit = row.HomeUnitId, source, externalId, now, active = row.IsActive }, tx);
                created++;
                continue;
            }

            var same = existing.DisplayName == name && existing.Email == email && existing.HomeOrganisationId == row.HomeOrganisationId &&
                existing.HomeUnitId == row.HomeUnitId && existing.IsActive == row.IsActive;
            await c.ExecuteAsync(
                same
                    ? "UPDATE core_person SET last_synced_at = @now WHERE id = @id"
                    : """
                      UPDATE core_person SET display_name = @name, email = @email, home_organisation_id = @org, home_unit_id = @unit,
                          is_active = @active, source = 'directory', last_synced_at = @now, updated_at = @now, version = version + 1
                      WHERE id = @id
                      """,
                new { id = existing.Id, name, email, org = row.HomeOrganisationId, unit = row.HomeUnitId, active = row.IsActive, now }, tx);
            if (same)
            {
                unchanged++;
            }
            else
            {
                updated++;
            }
        }

        await tx.CommitAsync(ct);
        return new PersonImportResult(created, updated, unchanged, conflicts);
    }

    private static async Task ValidateHomeAsync(MySqlConnector.MySqlConnection c, Guid org, Guid? unit, MySqlConnector.MySqlTransaction? tx = null)
    {
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM core_organisation WHERE id = @org", new { org }, tx) == 0)
        {
            throw ValidationException.For("homeOrganisationId", "Organisationen finns inte.");
        }

        if (unit is not null && await c.ExecuteScalarAsync<int>(
                "SELECT COUNT(*) FROM core_organisation_unit WHERE id = @unit AND organisation_id = @org", new { unit, org }, tx) == 0)
        {
            throw ValidationException.For("homeUnitId", "Enheten finns inte i organisationen.");
        }
    }

    private static string? ValidateEmail(string? email)
    {
        var v = Guard.OptionalText(email, "email", 254);
        if (v is not null && (!v.Contains('@', StringComparison.Ordinal) || v.Contains(' ', StringComparison.Ordinal)))
        {
            throw ValidationException.For("email", "Ange en giltig e-postadress.");
        }

        return v;
    }

    internal static string EscapeLike(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal);
}

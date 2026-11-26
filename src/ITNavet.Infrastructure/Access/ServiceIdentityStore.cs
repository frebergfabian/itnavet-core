using System.Security.Cryptography;
using System.Text;
using Dapper;
using ITNavet.Core.Audit;
using ITNavet.Core.Common;
using ITNavet.Infrastructure.Audit;
using ITNavet.Infrastructure.Data;

namespace ITNavet.Infrastructure.Access;

public sealed record ServiceIdentity(
    Guid Id, string Name, string Purpose, Guid OwnerUserId, string OwnerUserName, DateTime ExpiresAt, bool IsActive, DateTime CreatedAt);

public sealed record ServiceKeyInfo(Guid Id, string KeyPrefix, DateTime CreatedAt, DateTime ExpiresAt, DateTime? RevokedAt, DateTime? LastUsedAt);

/// <summary>Visas en gång vid skapande. Nyckeln lagras aldrig i klartext.</summary>
public sealed record CreatedServiceKey(Guid Id, string Key, DateTime ExpiresAt);

public sealed record AuthenticatedService(Guid ServiceIdentityId, Guid KeyId, string Name);

/// <summary>
/// Integrationsidentiteter med ägare, ändamål och utgångstid. Nycklar är 256 bitar från en
/// kryptografisk slumpkälla och lagras som SHA-256 (tillräckligt eftersom nyckeln inte kan gissas).
/// Flera nycklar kan vara giltiga samtidigt för rotation med överlapp; återkallelse gäller direkt.
/// </summary>
public sealed class ServiceIdentityStore
{
    public const string KeyPrefixLiteral = "itn_";
    public static readonly TimeSpan MaxLifetime = TimeSpan.FromDays(366);

    private readonly IDbConnectionFactory _db;
    private readonly TimeProvider _time;

    public ServiceIdentityStore(IDbConnectionFactory db, TimeProvider time)
    {
        DapperConfiguration.EnsureConfigured();
        _db = db;
        _time = time;
    }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    private const string Columns =
        """
        s.id AS Id, s.name AS Name, s.purpose AS Purpose, s.owner_user_id AS OwnerUserId, u.user_name AS OwnerUserName,
        s.expires_at AS ExpiresAt, s.is_active AS IsActive, s.created_at AS CreatedAt
        """;

    public async Task<IReadOnlyList<ServiceIdentity>> ListAsync(CancellationToken ct)
    {
        await using var c = await _db.OpenAsync(ct);
        return (await c.QueryAsync<ServiceIdentity>(
            $"SELECT {Columns} FROM core_service_identity s JOIN core_user u ON u.id = s.owner_user_id ORDER BY s.name")).ToList();
    }

    public async Task<ServiceIdentity?> GetAsync(Guid id, CancellationToken ct)
    {
        await using var c = await _db.OpenAsync(ct);
        return await c.QuerySingleOrDefaultAsync<ServiceIdentity>(
            $"SELECT {Columns} FROM core_service_identity s JOIN core_user u ON u.id = s.owner_user_id WHERE s.id = @id", new { id });
    }

    public async Task<ServiceIdentity> CreateAsync(string name, string purpose, Guid ownerUserId, DateTime expiresAt, AuditActor actor, CancellationToken ct)
    {
        name = Guard.Text(name, "name", 200);
        purpose = Guard.Text(purpose, "purpose", 1000);
        ValidateExpiry(expiresAt, "expiresAt");
        var id = Guid.NewGuid();
        var now = Now;
        await using var c = await _db.OpenAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM core_user WHERE id = @ownerUserId AND is_active = 1", new { ownerUserId }, tx) == 0)
        {
            throw ValidationException.For("ownerUserId", "Ägaren måste vara ett aktivt konto.");
        }

        try
        {
            await c.ExecuteAsync(
                """
                INSERT INTO core_service_identity (id, name, purpose, owner_user_id, expires_at, created_at, updated_at)
                VALUES (@id, @name, @purpose, @ownerUserId, @expiresAt, @now, @now)
                """,
                new { id, name, purpose, ownerUserId, expiresAt, now }, tx);
        }
        catch (MySqlConnector.MySqlException ex) when (ex.ErrorCode == MySqlConnector.MySqlErrorCode.DuplicateKeyEntry)
        {
            throw ValidationException.For("name", "Namnet används redan.");
        }

        await MySqlAuditWriter.WriteAsync(c, tx, actor.Event(AccessAuditOperations.ServiceIdentityCreated, "core.service_identity", id.ToString(),
            new Dictionary<string, string?> { ["name"] = name, ["owner"] = ownerUserId.ToString(), ["expires"] = expiresAt.ToString("O") }), now);
        await tx.CommitAsync(ct);
        return (await GetAsync(id, ct))!;
    }

    public async Task DeactivateAsync(Guid id, AuditActor actor, CancellationToken ct)
    {
        var now = Now;
        await using var c = await _db.OpenAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        if (await c.ExecuteAsync("UPDATE core_service_identity SET is_active = 0, updated_at = @now WHERE id = @id", new { id, now }, tx) == 0)
        {
            throw new NotFoundException();
        }

        await c.ExecuteAsync("UPDATE core_service_key SET revoked_at = @now WHERE service_identity_id = @id AND revoked_at IS NULL", new { id, now }, tx);
        await MySqlAuditWriter.WriteAsync(c, tx, actor.Event(AccessAuditOperations.ServiceIdentityDeactivated, "core.service_identity", id.ToString()), now);
        await tx.CommitAsync(ct);
    }

    public async Task<IReadOnlyList<ServiceKeyInfo>> ListKeysAsync(Guid serviceIdentityId, CancellationToken ct)
    {
        await using var c = await _db.OpenAsync(ct);
        return (await c.QueryAsync<ServiceKeyInfo>(
            """
            SELECT id AS Id, key_prefix AS KeyPrefix, created_at AS CreatedAt, expires_at AS ExpiresAt, revoked_at AS RevokedAt, last_used_at AS LastUsedAt
            FROM core_service_key WHERE service_identity_id = @serviceIdentityId ORDER BY created_at DESC
            """, new { serviceIdentityId })).ToList();
    }

    public async Task<CreatedServiceKey> CreateKeyAsync(Guid serviceIdentityId, DateTime expiresAt, AuditActor actor, CancellationToken ct)
    {
        var identity = await GetAsync(serviceIdentityId, ct) ?? throw new NotFoundException();
        if (!identity.IsActive)
        {
            throw new ConflictException("Integrationsidentiteten är inaktiverad.");
        }

        ValidateExpiry(expiresAt, "expiresAt");
        if (expiresAt > identity.ExpiresAt)
        {
            throw ValidationException.For("expiresAt", "Nyckeln kan inte gälla längre än identiteten.");
        }

        var prefix = RandomString(12);
        var key = $"{KeyPrefixLiteral}{prefix}_{Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_')}";
        var id = Guid.NewGuid();
        var now = Now;
        await using var c = await _db.OpenAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        await c.ExecuteAsync(
            """
            INSERT INTO core_service_key (id, service_identity_id, key_prefix, key_hash, created_at, expires_at)
            VALUES (@id, @serviceIdentityId, @prefix, @hash, @now, @expiresAt)
            """,
            new { id, serviceIdentityId, prefix, hash = Hash(key), now, expiresAt }, tx);
        await MySqlAuditWriter.WriteAsync(c, tx, actor.Event(AccessAuditOperations.ServiceKeyCreated, "core.service_identity", serviceIdentityId.ToString(),
            new Dictionary<string, string?> { ["key"] = id.ToString(), ["prefix"] = prefix, ["expires"] = expiresAt.ToString("O") }), now);
        await tx.CommitAsync(ct);
        return new CreatedServiceKey(id, key, expiresAt);
    }

    public async Task RevokeKeyAsync(Guid serviceIdentityId, Guid keyId, AuditActor actor, CancellationToken ct)
    {
        var now = Now;
        await using var c = await _db.OpenAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        if (await c.ExecuteAsync(
                "UPDATE core_service_key SET revoked_at = @now WHERE id = @keyId AND service_identity_id = @serviceIdentityId AND revoked_at IS NULL",
                new { keyId, serviceIdentityId, now }, tx) == 0)
        {
            throw new NotFoundException();
        }

        await MySqlAuditWriter.WriteAsync(c, tx, actor.Event(AccessAuditOperations.ServiceKeyRevoked, "core.service_identity", serviceIdentityId.ToString(),
            new Dictionary<string, string?> { ["key"] = keyId.ToString() }), now);
        await tx.CommitAsync(ct);
    }

    /// <summary>
    /// Kontrollerar en nyckel. Jämförelsen av hash är tidskonstant. Senaste användning skrivs
    /// högst en gång per minut.
    /// </summary>
    public async Task<AuthenticatedService?> AuthenticateAsync(string presentedKey, CancellationToken ct)
    {
        if (presentedKey.Length is < 20 or > 200 || !presentedKey.StartsWith(KeyPrefixLiteral, StringComparison.Ordinal))
        {
            return null;
        }

        var prefix = presentedKey.Substring(KeyPrefixLiteral.Length, 12);
        var now = Now;
        await using var c = await _db.OpenAsync(ct);
        var row = await c.QuerySingleOrDefaultAsync<(Guid KeyId, Guid ServiceIdentityId, string KeyHash, string Name, DateTime? LastUsedAt)>(
            """
            SELECT k.id, k.service_identity_id, k.key_hash, s.name, k.last_used_at
            FROM core_service_key k JOIN core_service_identity s ON s.id = k.service_identity_id
            WHERE k.key_prefix = @prefix AND k.revoked_at IS NULL AND k.expires_at > @now AND s.is_active = 1 AND s.expires_at > @now
            """, new { prefix, now });
        if (row.KeyHash is null ||
            !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(row.KeyHash), Encoding.ASCII.GetBytes(Hash(presentedKey))))
        {
            return null;
        }

        if (row.LastUsedAt is null || now - row.LastUsedAt.Value > TimeSpan.FromMinutes(1))
        {
            await c.ExecuteAsync("UPDATE core_service_key SET last_used_at = @now WHERE id = @id", new { now, id = row.KeyId });
        }

        return new AuthenticatedService(row.ServiceIdentityId, row.KeyId, row.Name);
    }

    private void ValidateExpiry(DateTime expiresAt, string field)
    {
        var utc = expiresAt.Kind == DateTimeKind.Local ? expiresAt.ToUniversalTime() : expiresAt;
        if (utc <= Now || utc > Now + MaxLifetime)
        {
            throw ValidationException.For(field, "Utgångstiden måste ligga inom ett år framåt.");
        }
    }

    private static string Hash(string key) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

    private static string RandomString(int length)
    {
        const string alphabet = "abcdefghijkmnopqrstuvwxyz23456789";
        return string.Create(length, 0, (span, _) =>
        {
            for (var i = 0; i < span.Length; i++)
            {
                span[i] = alphabet[RandomNumberGenerator.GetInt32(alphabet.Length)];
            }
        });
    }
}

using Dapper;
using ITNavet.Infrastructure.Data;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;

namespace ITNavet.Infrastructure.Identity;

/// <summary>
/// Dapper-baserad lagring för ASP.NET Core Identity. Identity står för lösenordshashning,
/// TOTP-verifiering, återställningskoder och spärrlogik; den här klassen lagrar bara.
/// Skillnader mot standardlagringen:
/// <list type="bullet">
/// <item>TOTP-hemligheten skyddas med Data Protection innan den sparas.</item>
/// <item>Återställningskoder lagras envägshashade (Identitys lösenordshashning) och markeras använda.</item>
/// </list>
/// </summary>
public sealed class UserStore :
    IUserPasswordStore<UserAccount>,
    IUserSecurityStampStore<UserAccount>,
    IUserLockoutStore<UserAccount>,
    IUserTwoFactorStore<UserAccount>,
    IUserAuthenticatorKeyStore<UserAccount>,
    IUserTwoFactorRecoveryCodeStore<UserAccount>
{
    private const string Columns =
        """
        id, user_name, normalized_user_name, display_name, password_hash, security_stamp, concurrency_stamp,
        authenticator_key_protected, two_factor_enabled, lockout_enabled, lockout_end, access_failed_count,
        is_active, created_at, updated_at, deactivated_at
        """;

    private readonly IDbConnectionFactory _db;
    private readonly IDataProtector _totpProtector;
    private readonly IPasswordHasher<UserAccount> _hasher;
    private readonly TimeProvider _time;

    public UserStore(IDbConnectionFactory db, IDataProtectionProvider dataProtection, IPasswordHasher<UserAccount> hasher, TimeProvider time)
    {
        DapperConfiguration.EnsureConfigured();
        _db = db;
        _totpProtector = dataProtection.CreateProtector("ITNavet.Identity.AuthenticatorKey.v1");
        _hasher = hasher;
        _time = time;
    }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    public async Task<IdentityResult> CreateAsync(UserAccount user, CancellationToken cancellationToken)
    {
        user.CreatedAt = user.UpdatedAt = Now;
        if (string.IsNullOrEmpty(user.ConcurrencyStamp))
        {
            user.ConcurrencyStamp = Guid.NewGuid().ToString();
        }

        await using var c = await _db.OpenAsync(cancellationToken);
        try
        {
            await c.ExecuteAsync(
                """
                INSERT INTO core_user (id, user_name, normalized_user_name, display_name, password_hash, security_stamp,
                    concurrency_stamp, authenticator_key_protected, two_factor_enabled, lockout_enabled, lockout_end,
                    access_failed_count, is_active, created_at, updated_at, deactivated_at)
                VALUES (@Id, @UserName, @NormalizedUserName, @DisplayName, @PasswordHash, @SecurityStamp,
                    @ConcurrencyStamp, @AuthenticatorKeyProtected, @TwoFactorEnabled, @LockoutEnabled, @LockoutEnd,
                    @AccessFailedCount, @IsActive, @CreatedAt, @UpdatedAt, @DeactivatedAt)
                """,
                user);
        }
        catch (MySqlConnector.MySqlException ex) when (ex.ErrorCode == MySqlConnector.MySqlErrorCode.DuplicateKeyEntry)
        {
            return IdentityResult.Failed(new IdentityErrorDescriber().DuplicateUserName(user.UserName));
        }

        return IdentityResult.Success;
    }

    public async Task<IdentityResult> UpdateAsync(UserAccount user, CancellationToken cancellationToken)
    {
        var previousStamp = user.ConcurrencyStamp;
        user.ConcurrencyStamp = Guid.NewGuid().ToString();
        user.UpdatedAt = Now;

        await using var c = await _db.OpenAsync(cancellationToken);
        var rows = await c.ExecuteAsync(
            """
            UPDATE core_user SET user_name = @UserName, normalized_user_name = @NormalizedUserName,
                display_name = @DisplayName, password_hash = @PasswordHash, security_stamp = @SecurityStamp,
                concurrency_stamp = @ConcurrencyStamp, authenticator_key_protected = @AuthenticatorKeyProtected,
                two_factor_enabled = @TwoFactorEnabled, lockout_enabled = @LockoutEnabled, lockout_end = @LockoutEnd,
                access_failed_count = @AccessFailedCount, is_active = @IsActive, updated_at = @UpdatedAt,
                deactivated_at = @DeactivatedAt
            WHERE id = @Id AND concurrency_stamp = @previousStamp
            """,
            new
            {
                user.UserName,
                user.NormalizedUserName,
                user.DisplayName,
                user.PasswordHash,
                user.SecurityStamp,
                user.ConcurrencyStamp,
                user.AuthenticatorKeyProtected,
                user.TwoFactorEnabled,
                user.LockoutEnabled,
                user.LockoutEnd,
                user.AccessFailedCount,
                user.IsActive,
                user.UpdatedAt,
                user.DeactivatedAt,
                user.Id,
                previousStamp,
            });

        if (rows == 0)
        {
            user.ConcurrencyStamp = previousStamp;
            return IdentityResult.Failed(new IdentityErrorDescriber().ConcurrencyFailure());
        }

        return IdentityResult.Success;
    }

    public Task<IdentityResult> DeleteAsync(UserAccount user, CancellationToken cancellationToken) =>
        // Konton inaktiveras i stället för att raderas så att audit och historik behåller sina referenser.
        throw new NotSupportedException("Konton raderas inte; de inaktiveras.");

    public async Task<UserAccount?> FindByIdAsync(string userId, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(userId, out var id))
        {
            return null;
        }

        await using var c = await _db.OpenAsync(cancellationToken);
        return await c.QuerySingleOrDefaultAsync<UserAccount>($"SELECT {Columns} FROM core_user WHERE id = @id", new { id });
    }

    public async Task<UserAccount?> FindByNameAsync(string normalizedUserName, CancellationToken cancellationToken)
    {
        await using var c = await _db.OpenAsync(cancellationToken);
        return await c.QuerySingleOrDefaultAsync<UserAccount>(
            $"SELECT {Columns} FROM core_user WHERE normalized_user_name = @normalizedUserName", new { normalizedUserName });
    }

    public Task<string> GetUserIdAsync(UserAccount user, CancellationToken cancellationToken) => Task.FromResult(user.Id.ToString());

    public Task<string?> GetUserNameAsync(UserAccount user, CancellationToken cancellationToken) => Task.FromResult<string?>(user.UserName);

    public Task SetUserNameAsync(UserAccount user, string? userName, CancellationToken cancellationToken)
    {
        user.UserName = userName ?? "";
        return Task.CompletedTask;
    }

    public Task<string?> GetNormalizedUserNameAsync(UserAccount user, CancellationToken cancellationToken) => Task.FromResult<string?>(user.NormalizedUserName);

    public Task SetNormalizedUserNameAsync(UserAccount user, string? normalizedName, CancellationToken cancellationToken)
    {
        user.NormalizedUserName = normalizedName ?? "";
        return Task.CompletedTask;
    }

    public Task SetPasswordHashAsync(UserAccount user, string? passwordHash, CancellationToken cancellationToken)
    {
        user.PasswordHash = passwordHash;
        return Task.CompletedTask;
    }

    public Task<string?> GetPasswordHashAsync(UserAccount user, CancellationToken cancellationToken) => Task.FromResult(user.PasswordHash);

    public Task<bool> HasPasswordAsync(UserAccount user, CancellationToken cancellationToken) => Task.FromResult(user.PasswordHash is not null);

    public Task SetSecurityStampAsync(UserAccount user, string stamp, CancellationToken cancellationToken)
    {
        user.SecurityStamp = stamp;
        return Task.CompletedTask;
    }

    public Task<string?> GetSecurityStampAsync(UserAccount user, CancellationToken cancellationToken) => Task.FromResult<string?>(user.SecurityStamp);

    public Task<DateTimeOffset?> GetLockoutEndDateAsync(UserAccount user, CancellationToken cancellationToken) =>
        Task.FromResult(user.LockoutEnd is { } end ? new DateTimeOffset(DateTime.SpecifyKind(end, DateTimeKind.Utc)) : (DateTimeOffset?)null);

    public Task SetLockoutEndDateAsync(UserAccount user, DateTimeOffset? lockoutEnd, CancellationToken cancellationToken)
    {
        user.LockoutEnd = lockoutEnd?.UtcDateTime;
        return Task.CompletedTask;
    }

    public Task<int> IncrementAccessFailedCountAsync(UserAccount user, CancellationToken cancellationToken) => Task.FromResult(++user.AccessFailedCount);

    public Task ResetAccessFailedCountAsync(UserAccount user, CancellationToken cancellationToken)
    {
        user.AccessFailedCount = 0;
        return Task.CompletedTask;
    }

    public Task<int> GetAccessFailedCountAsync(UserAccount user, CancellationToken cancellationToken) => Task.FromResult(user.AccessFailedCount);

    public Task<bool> GetLockoutEnabledAsync(UserAccount user, CancellationToken cancellationToken) => Task.FromResult(user.LockoutEnabled);

    public Task SetLockoutEnabledAsync(UserAccount user, bool enabled, CancellationToken cancellationToken)
    {
        user.LockoutEnabled = enabled;
        return Task.CompletedTask;
    }

    public Task SetTwoFactorEnabledAsync(UserAccount user, bool enabled, CancellationToken cancellationToken)
    {
        user.TwoFactorEnabled = enabled;
        return Task.CompletedTask;
    }

    public Task<bool> GetTwoFactorEnabledAsync(UserAccount user, CancellationToken cancellationToken) => Task.FromResult(user.TwoFactorEnabled);

    public Task SetAuthenticatorKeyAsync(UserAccount user, string key, CancellationToken cancellationToken)
    {
        user.AuthenticatorKeyProtected = _totpProtector.Protect(key);
        return Task.CompletedTask;
    }

    public Task<string?> GetAuthenticatorKeyAsync(UserAccount user, CancellationToken cancellationToken) =>
        Task.FromResult(user.AuthenticatorKeyProtected is null ? null : _totpProtector.Unprotect(user.AuthenticatorKeyProtected));

    /// <summary>Ersätter alla återställningskoder. Koderna hashas innan de lagras; klartext finns bara i svaret till användaren.</summary>
    public async Task ReplaceCodesAsync(UserAccount user, IEnumerable<string> recoveryCodes, CancellationToken cancellationToken)
    {
        var now = Now;
        var rows = recoveryCodes.Select(code => new { userId = user.Id, hash = _hasher.HashPassword(user, Normalize(code)), now }).ToList();

        await using var c = await _db.OpenAsync(cancellationToken);
        await using var tx = await c.BeginTransactionAsync(cancellationToken);
        await c.ExecuteAsync("DELETE FROM core_user_recovery_code WHERE user_id = @id", new { id = user.Id }, tx);
        await c.ExecuteAsync(
            "INSERT INTO core_user_recovery_code (user_id, code_hash, created_at) VALUES (@userId, @hash, @now)", rows, tx);
        await tx.CommitAsync(cancellationToken);
    }

    /// <summary>
    /// Löser in en kod en gång. Raden låses med FOR UPDATE så att två samtidiga försök med
    /// samma kod inte båda lyckas.
    /// </summary>
    public async Task<bool> RedeemCodeAsync(UserAccount user, string code, CancellationToken cancellationToken)
    {
        var normalized = Normalize(code);
        await using var c = await _db.OpenAsync(cancellationToken);
        await using var tx = await c.BeginTransactionAsync(cancellationToken);
        var candidates = await c.QueryAsync<(long Id, string CodeHash)>(
            "SELECT id, code_hash FROM core_user_recovery_code WHERE user_id = @id AND used_at IS NULL FOR UPDATE",
            new { id = user.Id }, tx);

        foreach (var (id, hash) in candidates)
        {
            if (_hasher.VerifyHashedPassword(user, hash, normalized) != PasswordVerificationResult.Failed)
            {
                await c.ExecuteAsync("UPDATE core_user_recovery_code SET used_at = @now WHERE id = @id", new { now = Now, id }, tx);
                await tx.CommitAsync(cancellationToken);
                return true;
            }
        }

        await tx.RollbackAsync(cancellationToken);
        return false;
    }

    public async Task<int> CountCodesAsync(UserAccount user, CancellationToken cancellationToken)
    {
        await using var c = await _db.OpenAsync(cancellationToken);
        return await c.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM core_user_recovery_code WHERE user_id = @id AND used_at IS NULL", new { id = user.Id });
    }

    private static string Normalize(string code) =>
        code.Trim().Replace(" ", "", StringComparison.Ordinal).Replace("-", "", StringComparison.Ordinal).ToUpperInvariant();

    public void Dispose()
    {
    }
}

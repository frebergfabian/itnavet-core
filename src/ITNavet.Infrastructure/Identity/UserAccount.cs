namespace ITNavet.Infrastructure.Identity;

/// <summary>
/// Ett autentiserbart konto. Används med ASP.NET Core Identity för lösenord, TOTP,
/// återställningskoder och spärrning. Ingen egen kryptografi.
/// </summary>
public sealed class UserAccount
{
    public Guid Id { get; set; }

    public string UserName { get; set; } = "";

    public string NormalizedUserName { get; set; } = "";

    public string DisplayName { get; set; } = "";

    public string? PasswordHash { get; set; }

    public string SecurityStamp { get; set; } = "";

    public string ConcurrencyStamp { get; set; } = "";

    /// <summary>TOTP-hemlighet skyddad med Data Protection. Läses aldrig ut annat än i registreringsflödet och vid verifiering.</summary>
    public string? AuthenticatorKeyProtected { get; set; }

    public bool TwoFactorEnabled { get; set; }

    public bool LockoutEnabled { get; set; } = true;

    public DateTime? LockoutEnd { get; set; }

    public int AccessFailedCount { get; set; }

    public bool IsActive { get; set; } = true;

    public DateTime CreatedAt { get; set; }

    public DateTime UpdatedAt { get; set; }

    public DateTime? DeactivatedAt { get; set; }
}

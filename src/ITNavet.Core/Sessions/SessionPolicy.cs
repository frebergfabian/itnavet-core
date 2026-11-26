namespace ITNavet.Core.Sessions;

/// <summary>
/// Tidsgränser för interaktiva sessioner. Standard är 30 minuters inaktivitet och åtta
/// timmar absolut livslängd (specifikationen avsnitt 5). Ändras via konfiguration.
/// </summary>
public sealed class SessionPolicyOptions
{
    public const string Section = "Sessions";

    public int IdleTimeoutMinutes { get; set; } = 30;

    public int AbsoluteTimeoutHours { get; set; } = 8;

    /// <summary>
    /// Hur ofta senaste aktivitet skrivs till databasen. Ger effektiv inaktivitetsgräns på
    /// IdleTimeout + högst detta intervall, men undviker en skrivning per anrop.
    /// </summary>
    public int ActivityWriteIntervalSeconds { get; set; } = 60;

    public TimeSpan IdleTimeout => TimeSpan.FromMinutes(IdleTimeoutMinutes);

    public TimeSpan AbsoluteTimeout => TimeSpan.FromHours(AbsoluteTimeoutHours);

    public TimeSpan ActivityWriteInterval => TimeSpan.FromSeconds(ActivityWriteIntervalSeconds);
}

public enum SessionState
{
    Valid,
    Missing,
    Revoked,
    IdleExpired,
    AbsoluteExpired,
    UserInactive,
    CredentialsChanged,
}

/// <summary>Det som behövs för att bedöma en session vid varje skyddat anrop.</summary>
public sealed record SessionSnapshot(
    DateTime LastSeenAtUtc,
    DateTime AbsoluteExpiresAtUtc,
    DateTime? RevokedAtUtc,
    bool UserIsActive,
    string UserSecurityStamp);

public static class SessionRules
{
    /// <summary>
    /// Bedömer sessionen. Säkerhetsstämpeln byts vid lösenordsbyte, MFA-återställning och
    /// spärrning; en cookie med gammal stämpel avvisas därför på nästa anrop.
    /// </summary>
    public static SessionState Evaluate(SessionSnapshot? session, string? cookieSecurityStamp, DateTime nowUtc, SessionPolicyOptions options)
    {
        if (session is null)
        {
            return SessionState.Missing;
        }

        if (session.RevokedAtUtc is not null)
        {
            return SessionState.Revoked;
        }

        if (!session.UserIsActive)
        {
            return SessionState.UserInactive;
        }

        if (cookieSecurityStamp is null || !string.Equals(cookieSecurityStamp, session.UserSecurityStamp, StringComparison.Ordinal))
        {
            return SessionState.CredentialsChanged;
        }

        if (nowUtc >= session.AbsoluteExpiresAtUtc)
        {
            return SessionState.AbsoluteExpired;
        }

        if (nowUtc - session.LastSeenAtUtc >= options.IdleTimeout)
        {
            return SessionState.IdleExpired;
        }

        return SessionState.Valid;
    }

    public static bool ShouldRecordActivity(DateTime lastSeenUtc, DateTime nowUtc, SessionPolicyOptions options) =>
        nowUtc - lastSeenUtc >= options.ActivityWriteInterval;
}

namespace ITNavet.Core.Audit;

public enum AuditActorKind
{
    User,
    Service,
    System,
    Anonymous,
    ServerCli,
}

public enum AuditOutcome
{
    Success,
    Failure,
    Denied,
}

/// <summary>
/// En säkerhetsaudithändelse. <see cref="Details"/> är en säker förändringsbeskrivning –
/// aldrig lösenord, TOTP-hemligheter, tokens eller hela request bodies.
/// </summary>
public sealed record AuditEvent(
    string Operation,
    AuditOutcome Outcome,
    AuditActorKind ActorKind,
    Guid? ActorUserId = null,
    string? TechnicalIdentity = null,
    Guid? OrganisationId = null,
    string? ResourceType = null,
    string? ResourceId = null,
    IReadOnlyDictionary<string, string?>? Details = null,
    string? CorrelationId = null,
    string? IpAddress = null);

/// <summary>Stabila operationsnamn. Ändra inte betydelsen av ett befintligt namn.</summary>
public static class AuditOperations
{
    public const string LoginPassword = "auth.login.password";
    public const string LoginMfa = "auth.login.mfa";
    public const string LoginRecoveryCode = "auth.login.recovery_code";
    public const string Logout = "auth.logout";
    public const string MfaEnrolled = "auth.mfa.enrolled";
    public const string MfaReset = "auth.mfa.reset";
    public const string PasswordChanged = "auth.password.changed";
    public const string AccountLockedOut = "auth.account.locked_out";
    public const string SessionRevoked = "auth.session.revoked";
    public const string BootstrapAdminCreated = "bootstrap.admin_created";
    public const string BootstrapRejected = "bootstrap.rejected";
    public const string AccessDenied = "authz.denied";
}

public interface IAuditWriter
{
    /// <summary>
    /// Skriver en händelse. Om skrivningen misslyckas för en händelse som sker utanför en
    /// verksamhetstransaktion (t.ex. inloggning) loggas den via kontrollerad fallback.
    /// </summary>
    Task WriteAsync(AuditEvent auditEvent, CancellationToken ct);
}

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

/// <summary>Vem som utför en ändring, för audit i samma transaktion som ändringen.</summary>
public sealed record AuditActor(AuditActorKind Kind, Guid? UserId, string? TechnicalIdentity, string? CorrelationId, string? IpAddress)
{
    public static readonly AuditActor System = new(AuditActorKind.System, null, "system", null, null);

    public AuditEvent Event(
        string operation,
        string? resourceType = null,
        string? resourceId = null,
        IReadOnlyDictionary<string, string?>? details = null,
        Guid? organisationId = null,
        AuditOutcome outcome = AuditOutcome.Success) =>
        new(operation, outcome, Kind, UserId, TechnicalIdentity, organisationId, resourceType, resourceId, details, CorrelationId, IpAddress);
}

public static class AccessAuditOperations
{
    public const string OrganisationChanged = "org.organisation.changed";
    public const string UnitChanged = "org.unit.changed";
    public const string UnitMoved = "org.unit.moved";
    public const string UserCreated = "access.user.created";
    public const string UserActivationChanged = "access.user.activation_changed";
    public const string RoleChanged = "access.role.changed";
    public const string AssignmentAdded = "access.assignment.added";
    public const string AssignmentRemoved = "access.assignment.removed";
    public const string GrantAdded = "access.grant.added";
    public const string GrantRemoved = "access.grant.removed";
    public const string DelegationAdded = "access.delegation.added";
    public const string DelegationRemoved = "access.delegation.removed";
    public const string GroupMappingAdded = "access.group_mapping.added";
    public const string GroupMappingRemoved = "access.group_mapping.removed";
    public const string AssignmentRefused = "access.assignment.refused";
    public const string ServiceIdentityCreated = "integration.identity.created";
    public const string ServiceIdentityDeactivated = "integration.identity.deactivated";
    public const string ServiceKeyCreated = "integration.key.created";
    public const string ServiceKeyRevoked = "integration.key.revoked";
    public const string ServiceKeyRejected = "integration.key.rejected";
    public const string ExternalLogin = "auth.login.external";
    public const string Reauthenticated = "auth.reauthenticated";
    public const string PersonExported = "privacy.person.exported";
}

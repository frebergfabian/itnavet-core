namespace ITNavet.Core.Security;

/// <summary>
/// Stabila tekniska nycklar för Core-rättigheter. Nycklarna lagras i core_permission och
/// får aldrig byta betydelse. Nya rättigheter är otilldelade tills någon uttryckligen
/// beviljar dem; det finns inget jokertecken som ger befintliga roller framtida rättigheter.
/// </summary>
public static class CorePermissions
{
    /// <summary>Krävs för all åtkomst till /admin och /api/v1/admin. Inloggning ensam räcker inte.</summary>
    public const string AdminAccess = "core.admin.access";

    /// <summary>Läsa säkerhetsaudit. Är skild från verksamhetshistorik.</summary>
    public const string AuditRead = "core.audit.read";

    /// <summary>Läsa detaljerad driftstatus (publik liveness/readiness visar bara minimalt).</summary>
    public const string SystemStatusRead = "core.system.status.read";
}

/// <summary>Stabila nycklar för systemroller.</summary>
public static class CoreRoles
{
    /// <summary>
    /// Sysadmin – DANGER. Skyddad roll som kan ändra systemets säkerhet. Ges aldrig genom
    /// generell gruppmappning och tilldelas aldrig vanliga användare automatiskt.
    /// </summary>
    public const string Sysadmin = "core.sysadmin";
}

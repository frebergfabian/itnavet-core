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

    public const string OrganisationsRead = "core.organisations.read";
    public const string OrganisationsManage = "core.organisations.manage";
    public const string PlacesRead = "core.places.read";
    public const string PlacesManage = "core.places.manage";
    public const string PeopleRead = "core.people.read";
    public const string PeopleManage = "core.people.manage";
    public const string UsersRead = "core.users.read";
    public const string UsersManage = "core.users.manage";
    public const string RolesRead = "core.roles.read";
    public const string RolesManage = "core.roles.manage";
    public const string AccessAssign = "core.access.assign";
    public const string AccessEvaluate = "core.access.evaluate";
    public const string AccessDelegate = "core.access.delegate";

    /// <summary>DANGER: dela ut globala rättigheter och skyddade roller. Kräver förnyad inloggning.</summary>
    public const string AccessGlobal = "core.access.global";
    public const string GroupMappingsManage = "core.group_mappings.manage";
    public const string ServiceIdentitiesManage = "core.service_identities.manage";
    public const string CasesRead = "core.cases.read";
    public const string CasesCreate = "core.cases.create";
    public const string CasesUpdate = "core.cases.update";
    public const string CasesExport = "core.cases.export";
    public const string CommentsInternal = "core.comments.internal";
    public const string PrivacyExport = "core.privacy.export";
    public const string JobsRead = "core.jobs.read";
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

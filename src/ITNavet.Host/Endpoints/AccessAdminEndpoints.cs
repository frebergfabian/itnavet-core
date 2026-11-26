using ITNavet.Core.Audit;
using ITNavet.Core.Common;
using ITNavet.Core.Security;
using ITNavet.Host.Security;
using ITNavet.Infrastructure.Access;
using ITNavet.Infrastructure.Audit;
using ITNavet.Infrastructure.Identity;
using ITNavet.Infrastructure.Security;
using ITNavet.Infrastructure.Sessions;
using Microsoft.AspNetCore.Identity;

namespace ITNavet.Host.Endpoints;

public sealed record CreateUserRequest(string? UserName, string? DisplayName, string? Password, Guid? PersonId);

public sealed record CreateRoleRequest(string? RoleKey, string? Name, string? Description);

public sealed record SetRolePermissionsRequest(IReadOnlyList<RolePermissionInput>? Permissions, bool Preview);

public sealed record AddAssignmentRequest(Guid UserId, Guid RoleId, ScopeDto? Scope, DateTime? ExpiresAt, bool Preview);

public sealed record AddGrantRequest(Guid? UserId, Guid? ServiceIdentityId, string? PermissionKey, string? Effect, ScopeDto? Scope);

public sealed record AddDelegationRequest(Guid UserId, string? PermissionKey, ScopeDto? Scope);

public sealed record AddGroupMappingRequest(string? Issuer, string? GroupId, string? Description, Guid RoleId, ScopeDto? Scope);

public sealed record CreateServiceIdentityRequest(string? Name, string? Purpose, Guid OwnerUserId, DateTime ExpiresAt);

public sealed record CreateServiceKeyRequest(DateTime ExpiresAt);

public sealed record EvaluationResponse(bool Allowed, string Reason, IReadOnlyList<string> Explanation);

/// <summary>
/// Administration av konton, roller, tilldelningar, delegeringar, gruppmappningar och
/// integrationsidentiteter. Allt kräver lokal session med MFA; skyddade ändringar kräver dessutom
/// core.access.global och förnyad inloggning (prövas i AccessAdministration).
/// </summary>
internal static class AccessAdminEndpoints
{
    public static void MapAccessAdminEndpoints(this IEndpointRouteBuilder app)
    {
        var admin = app.MapGroup("/api/v1/admin").WithTags("Behörigheter").RequireAdmin();

        admin.MapGet("/users", async (string? q, int? page, int? pageSize, AccessAdministration a, CancellationToken ct) =>
                Results.Ok(await a.SearchUsersAsync(q, PageRequest.Create(page, pageSize), ct)))
            .RequirePermission(CorePermissions.UsersRead);
        admin.MapGet("/users/{id:guid}", async (Guid id, AccessAdministration a, CancellationToken ct) =>
                await a.GetUserAsync(id, ct) is { } u ? Results.Ok(u) : Results.NotFound())
            .RequirePermission(CorePermissions.UsersRead);
        admin.MapPost("/users", CreateUserAsync).RequirePermission(CorePermissions.UsersManage);
        admin.MapPost("/users/{id:guid}/deactivate", (Guid id, AccessContext access, UserManager<UserAccount> users, ISessionStore sessions, IAuditWriter audit, CancellationToken ct) =>
                SetActiveAsync(id, false, access, users, sessions, audit, ct))
            .RequirePermission(CorePermissions.UsersManage);
        admin.MapPost("/users/{id:guid}/activate", (Guid id, AccessContext access, UserManager<UserAccount> users, ISessionStore sessions, IAuditWriter audit, CancellationToken ct) =>
                SetActiveAsync(id, true, access, users, sessions, audit, ct))
            .RequirePermission(CorePermissions.UsersManage);
        admin.MapGet("/users/{id:guid}/effective-access", async (Guid id, AccessAdministration a, CancellationToken ct) =>
                Results.Ok(await a.GetEffectiveAccessAsync(PrincipalRef.User(id), ct)))
            .RequirePermission(CorePermissions.AccessEvaluate);

        admin.MapGet("/permissions", async (AccessAdministration a, CancellationToken ct) => Results.Ok(await a.ListPermissionsAsync(ct)))
            .RequirePermission(CorePermissions.RolesRead);
        admin.MapGet("/permissions/evaluate", EvaluateAsync).RequirePermission(CorePermissions.AccessEvaluate);
        admin.MapGet("/matrix", async (AccessAdministration a, CancellationToken ct) => Results.Ok(await a.GetMatrixAsync(ct)))
            .RequirePermission(CorePermissions.RolesRead);

        admin.MapGet("/roles", async (AccessAdministration a, CancellationToken ct) => Results.Ok(await a.ListRolesAsync(ct)))
            .RequirePermission(CorePermissions.RolesRead);
        admin.MapGet("/roles/{id:guid}", async (Guid id, AccessAdministration a, HttpContext http, CancellationToken ct) =>
            {
                var role = await a.GetRoleAsync(id, ct) ?? throw new NotFoundException();
                Versioning.SetETag(http, role.Version);
                return Results.Ok(new { role, grants = await a.GetRoleGrantsAsync(id, ct) });
            })
            .RequirePermission(CorePermissions.RolesRead);
        admin.MapPost("/roles", async (CreateRoleRequest r, AccessAdministration a, AccessContext access, CancellationToken ct) =>
                Results.Ok(await a.CreateRoleAsync(r.RoleKey ?? "", r.Name ?? "", r.Description ?? "", await access.AdminActorAsync(), ct)))
            .RequirePermission(CorePermissions.RolesManage);
        admin.MapPut("/roles/{id:guid}/permissions", async (Guid id, SetRolePermissionsRequest r, AccessAdministration a, AccessContext access, HttpContext http, CancellationToken ct) =>
            {
                var version = r.Preview ? 0 : Versioning.RequireIfMatch(http);
                return Results.Ok(await a.SetRolePermissionsAsync(id, version, r.Permissions ?? [], r.Preview, await access.AdminActorAsync(), ct));
            })
            .RequirePermission(CorePermissions.RolesManage);

        admin.MapGet("/role-assignments", async (Guid? userId, AccessAdministration a, CancellationToken ct) =>
                Results.Ok(await a.ListAssignmentsAsync(userId, ct)))
            .RequirePermissionInAnyScope(CorePermissions.AccessAssign);
        admin.MapPost("/role-assignments", async (AddAssignmentRequest r, AccessAdministration a, AccessContext access, CancellationToken ct) =>
            {
                var scope = (r.Scope ?? throw ValidationException.For("scope", "Ange avgränsning.")).ToScope();
                var actor = await access.AdminActorAsync();
                return r.Preview
                    ? Results.Ok(await a.PreviewAssignmentAsync(r.UserId, r.RoleId, scope, actor, ct))
                    : Results.Ok(await a.AddAssignmentAsync(r.UserId, r.RoleId, scope, r.ExpiresAt, actor, ct));
            })
            .RequirePermissionInAnyScope(CorePermissions.AccessAssign);
        admin.MapDelete("/role-assignments/{id:guid}", async (Guid id, AccessAdministration a, AccessContext access, CancellationToken ct) =>
            {
                await a.RemoveAssignmentAsync(id, await access.AdminActorAsync(), ct);
                return Results.NoContent();
            })
            .RequirePermissionInAnyScope(CorePermissions.AccessAssign);

        admin.MapGet("/grants", async (Guid? userId, Guid? serviceIdentityId, AccessAdministration a, CancellationToken ct) =>
                Results.Ok(await a.ListDirectGrantsAsync(userId, serviceIdentityId, ct)))
            .RequirePermissionInAnyScope(CorePermissions.AccessAssign);
        admin.MapPost("/grants", async (AddGrantRequest r, AccessAdministration a, AccessContext access, CancellationToken ct) =>
                Results.Ok(await a.AddDirectGrantAsync(r.UserId, r.ServiceIdentityId, r.PermissionKey ?? "", r.Effect ?? "",
                    (r.Scope ?? throw ValidationException.For("scope", "Ange avgränsning.")).ToScope(), await access.AdminActorAsync(), ct)))
            .RequirePermissionInAnyScope(CorePermissions.AccessAssign);
        admin.MapDelete("/grants/{id:guid}", async (Guid id, AccessAdministration a, AccessContext access, CancellationToken ct) =>
            {
                await a.RemoveDirectGrantAsync(id, await access.AdminActorAsync(), ct);
                return Results.NoContent();
            })
            .RequirePermissionInAnyScope(CorePermissions.AccessAssign);

        admin.MapGet("/delegations", async (Guid? userId, AccessAdministration a, CancellationToken ct) =>
                Results.Ok(await a.ListDelegationsAsync(userId, ct)))
            .RequirePermissionInAnyScope(CorePermissions.AccessAssign);
        admin.MapPost("/delegations", async (AddDelegationRequest r, AccessAdministration a, AccessContext access, CancellationToken ct) =>
                Results.Ok(await a.AddDelegationAsync(r.UserId, r.PermissionKey ?? "",
                    (r.Scope ?? throw ValidationException.For("scope", "Ange avgränsning.")).ToScope(), await access.AdminActorAsync(), ct)))
            .RequirePermission(CorePermissions.AccessDelegate);
        admin.MapDelete("/delegations/{id:guid}", async (Guid id, AccessAdministration a, AccessContext access, CancellationToken ct) =>
            {
                await a.RemoveDelegationAsync(id, await access.AdminActorAsync(), ct);
                return Results.NoContent();
            })
            .RequirePermission(CorePermissions.AccessDelegate);

        admin.MapGet("/group-mappings", async (AccessAdministration a, CancellationToken ct) => Results.Ok(await a.ListGroupMappingsAsync(ct)))
            .RequirePermissionInAnyScope(CorePermissions.GroupMappingsManage);
        admin.MapPost("/group-mappings", async (AddGroupMappingRequest r, AccessAdministration a, AccessContext access, CancellationToken ct) =>
                Results.Ok(await a.AddGroupMappingAsync(r.Issuer ?? "", r.GroupId ?? "", r.Description ?? "", r.RoleId,
                    (r.Scope ?? throw ValidationException.For("scope", "Ange avgränsning.")).ToScope(), await access.AdminActorAsync(), ct)))
            .RequirePermissionInAnyScope(CorePermissions.GroupMappingsManage);
        admin.MapDelete("/group-mappings/{id:guid}", async (Guid id, AccessAdministration a, AccessContext access, CancellationToken ct) =>
            {
                await a.RemoveGroupMappingAsync(id, await access.AdminActorAsync(), ct);
                return Results.NoContent();
            })
            .RequirePermissionInAnyScope(CorePermissions.GroupMappingsManage);

        var si = admin.MapGroup("/service-identities").RequirePermission(CorePermissions.ServiceIdentitiesManage);
        si.MapGet("/", async (ServiceIdentityStore s, CancellationToken ct) => Results.Ok(await s.ListAsync(ct)));
        si.MapPost("/", async (CreateServiceIdentityRequest r, ServiceIdentityStore s, AccessContext access, CancellationToken ct) =>
            Results.Ok(await s.CreateAsync(r.Name ?? "", r.Purpose ?? "", r.OwnerUserId, r.ExpiresAt, access.Actor, ct)));
        si.MapPost("/{id:guid}/deactivate", async (Guid id, ServiceIdentityStore s, AccessContext access, CancellationToken ct) =>
        {
            await s.DeactivateAsync(id, access.Actor, ct);
            return Results.NoContent();
        });
        si.MapGet("/{id:guid}/keys", async (Guid id, ServiceIdentityStore s, CancellationToken ct) => Results.Ok(await s.ListKeysAsync(id, ct)));
        si.MapPost("/{id:guid}/keys", async (Guid id, CreateServiceKeyRequest r, ServiceIdentityStore s, AccessContext access, CancellationToken ct) =>
            Results.Ok(await s.CreateKeyAsync(id, r.ExpiresAt, access.Actor, ct)));
        si.MapDelete("/{id:guid}/keys/{keyId:guid}", async (Guid id, Guid keyId, ServiceIdentityStore s, AccessContext access, CancellationToken ct) =>
        {
            await s.RevokeKeyAsync(id, keyId, access.Actor, ct);
            return Results.NoContent();
        });
    }

    private static async Task<IResult> CreateUserAsync(
        CreateUserRequest r, UserManager<UserAccount> users, AccessContext access, AccessAdministration admin, IAuditWriter audit, CancellationToken ct)
    {
        var user = new UserAccount
        {
            Id = Guid.NewGuid(),
            UserName = Guard.Text(r.UserName, "userName", 100),
            DisplayName = Guard.Text(r.DisplayName, "displayName", 200),
        };
        var result = await users.CreateAsync(user, r.Password ?? "");
        if (!result.Succeeded)
        {
            throw new ValidationException(result.Errors.GroupBy(e => e.Code.Contains("Password", StringComparison.Ordinal) ? "password" : "userName")
                .ToDictionary(g => g.Key, g => g.Select(e => e.Description).ToArray()));
        }

        if (r.PersonId is { } personId)
        {
            await admin.LinkUserToPersonAsync(user.Id, personId, ct);
        }

        await audit.WriteAsync(access.Actor.Event(AccessAuditOperations.UserCreated, "core.user", user.Id.ToString(),
            new Dictionary<string, string?> { ["user_name"] = user.UserName }), ct);
        return Results.Ok(new { user.Id, user.UserName, user.DisplayName, mfaEnrollmentRequired = true });
    }

    private static async Task<IResult> SetActiveAsync(
        Guid id, bool active, AccessContext access, UserManager<UserAccount> users, ISessionStore sessions, IAuditWriter audit, CancellationToken ct)
    {
        if (id == access.UserId)
        {
            throw new ForbiddenException("Du kan inte ändra ditt eget konto här.");
        }

        var user = await users.FindByIdAsync(id.ToString()) ?? throw new NotFoundException();
        user.IsActive = active;
        user.DeactivatedAt = active ? null : DateTime.UtcNow;
        await users.UpdateAsync(user);
        await users.UpdateSecurityStampAsync(user);
        if (!active)
        {
            await sessions.RevokeAllAsync(id, SessionRevocationReasons.AccountDeactivated, null, ct);
        }

        await audit.WriteAsync(access.Actor.Event(AccessAuditOperations.UserActivationChanged, "core.user", id.ToString(),
            new Dictionary<string, string?> { ["active"] = active ? "true" : "false" }), ct);
        return Results.NoContent();
    }

    private static async Task<IResult> EvaluateAsync(
        Guid userId, string permission, Guid? organisationId, Guid? unitId, Guid? resourceId, string? moduleId,
        IAccessEvaluator evaluator, CancellationToken ct)
    {
        var resource = organisationId is { } org ? new ResourceContext(org, unitId, null, moduleId, resourceId) : null;
        var decision = await evaluator.EvaluateAsync(PrincipalRef.User(userId), permission, resource, ct);
        return Results.Ok(new EvaluationResponse(decision.Allowed, decision.Reason, decision.Considered.Select(AccessAdministration.Explain).ToList()));
    }
}

using ITNavet.Core.Audit;
using ITNavet.Core.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Options;

namespace ITNavet.Host.Security;

/// <summary>
/// Krav på en permission. Global: rättigheten måste gälla i Global-scope (operation utan resurs).
/// AnyScope: rättigheten finns i någon avgränsning – används för listor och vyer där varje objekt
/// sedan filtreras eller kontrolleras med samma beslutslogik.
/// </summary>
internal sealed class PermissionRequirement(string permission, bool anyScope) : IAuthorizationRequirement
{
    public string Permission { get; } = permission;

    public bool AnyScope { get; } = anyScope;
}

/// <summary>Kräver lokal session med MFA. Gäller hela administrationen; API-nycklar och federerade sessioner nekas.</summary>
internal sealed class InteractiveMfaRequirement : IAuthorizationRequirement;

internal sealed class PermissionHandler(IAccessEvaluator evaluator, IAuditWriter audit, IHttpContextAccessor http)
    : AuthorizationHandler<PermissionRequirement>
{
    protected override async Task HandleRequirementAsync(AuthorizationHandlerContext context, PermissionRequirement requirement)
    {
        var principal = context.User.GetPrincipal();
        if (principal is null)
        {
            return;
        }

        var ct = http.HttpContext?.RequestAborted ?? CancellationToken.None;
        bool allowed;
        string reason;
        if (requirement.AnyScope)
        {
            allowed = await evaluator.AllowedInAnyScopeAsync(principal, requirement.Permission, ct);
            reason = allowed ? "" : "Rättigheten saknas i alla avgränsningar";
        }
        else
        {
            var decision = await evaluator.EvaluateAsync(principal, requirement.Permission, null, ct);
            (allowed, reason) = (decision.Allowed, decision.Reason);
        }

        if (allowed)
        {
            context.Succeed(requirement);
            return;
        }

        await audit.WriteAsync(new AuditEvent(AuditOperations.AccessDenied, AuditOutcome.Denied,
            principal.Kind == PrincipalKind.Service ? AuditActorKind.Service : AuditActorKind.User,
            ActorUserId: principal.Kind == PrincipalKind.User ? principal.Id : null,
            TechnicalIdentity: principal.Kind == PrincipalKind.Service ? $"service:{principal.Id}" : null,
            CorrelationId: http.HttpContext?.TraceIdentifier,
            ResourceType: "endpoint", ResourceId: http.HttpContext?.Request.Path.Value,
            Details: new Dictionary<string, string?> { ["permission"] = requirement.Permission, ["reason"] = reason }), ct);
    }
}

internal sealed class InteractiveMfaHandler : AuthorizationHandler<InteractiveMfaRequirement>
{
    protected override Task HandleRequirementAsync(AuthorizationHandlerContext context, InteractiveMfaRequirement requirement)
    {
        if (context.User.IsInteractiveMfaSession())
        {
            context.Succeed(requirement);
        }

        return Task.CompletedTask;
    }
}

/// <summary>Policyer skapas vid behov: "perm:nyckel", "permany:nyckel" och "admin".</summary>
internal sealed class PermissionPolicyProvider(IOptions<AuthorizationOptions> options) : DefaultAuthorizationPolicyProvider(options)
{
    public const string Prefix = "perm:";
    public const string AnyPrefix = "permany:";
    public const string Admin = "admin";
    public const string Authenticated = "authenticated";

    public override async Task<AuthorizationPolicy?> GetPolicyAsync(string policyName)
    {
        var builder = new AuthorizationPolicyBuilder(AuthSchemes.Auto).RequireAuthenticatedUser();
        if (policyName == Admin)
        {
            return builder.AddRequirements(new InteractiveMfaRequirement(), new PermissionRequirement(CorePermissions.AdminAccess, anyScope: true)).Build();
        }

        if (policyName == Authenticated)
        {
            return builder.Build();
        }

        if (policyName.StartsWith(AnyPrefix, StringComparison.Ordinal))
        {
            return builder.AddRequirements(new PermissionRequirement(policyName[AnyPrefix.Length..], anyScope: true)).Build();
        }

        if (policyName.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return builder.AddRequirements(new PermissionRequirement(policyName[Prefix.Length..], anyScope: false)).Build();
        }

        return await base.GetPolicyAsync(policyName);
    }
}

internal static class PermissionEndpointExtensions
{
    /// <summary>Rättigheten måste gälla globalt (operation utan resurs).</summary>
    public static TBuilder RequirePermission<TBuilder>(this TBuilder builder, string permission)
        where TBuilder : IEndpointConventionBuilder =>
        builder.RequireAuthorization(PermissionPolicyProvider.Prefix + permission);

    /// <summary>Rättigheten i någon avgränsning; handlern filtrerar eller kontrollerar varje objekt.</summary>
    public static TBuilder RequirePermissionInAnyScope<TBuilder>(this TBuilder builder, string permission)
        where TBuilder : IEndpointConventionBuilder =>
        builder.RequireAuthorization(PermissionPolicyProvider.AnyPrefix + permission);

    /// <summary>Administration: lokal session med MFA och core.admin.access i någon avgränsning.</summary>
    public static TBuilder RequireAdmin<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder =>
        builder.RequireAuthorization(PermissionPolicyProvider.Admin);
}

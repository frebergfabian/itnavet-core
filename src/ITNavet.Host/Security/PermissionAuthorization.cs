using ITNavet.Core.Audit;
using ITNavet.Core.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Options;

namespace ITNavet.Host.Security;

/// <summary>Krav på en specifik permission, utvärderad av den centrala <see cref="IAccessEvaluator"/>.</summary>
internal sealed class PermissionRequirement(string permission) : IAuthorizationRequirement
{
    public string Permission { get; } = permission;
}

internal sealed class PermissionHandler(IAccessEvaluator evaluator, IAuditWriter audit, IHttpContextAccessor http)
    : AuthorizationHandler<PermissionRequirement>
{
    protected override async Task HandleRequirementAsync(AuthorizationHandlerContext context, PermissionRequirement requirement)
    {
        var userId = context.User.GetUserId();
        if (userId is null || context.User.GetSessionId() is null)
        {
            return;
        }

        var ct = http.HttpContext?.RequestAborted ?? CancellationToken.None;
        var decision = await evaluator.EvaluateAsync(userId.Value, requirement.Permission, null, ct);
        if (decision.Allowed)
        {
            context.Succeed(requirement);
            return;
        }

        await audit.WriteAsync(new AuditEvent(AuditOperations.AccessDenied, AuditOutcome.Denied, AuditActorKind.User,
            ActorUserId: userId, CorrelationId: http.HttpContext?.TraceIdentifier,
            ResourceType: "endpoint", ResourceId: http.HttpContext?.Request.Path.Value,
            Details: new Dictionary<string, string?> { ["permission"] = requirement.Permission, ["reason"] = decision.Reason }), ct);
    }
}

/// <summary>Policyn "perm:nyckel" skapas vid behov så att varje endpoint kan ange sin permission.</summary>
internal sealed class PermissionPolicyProvider(IOptions<AuthorizationOptions> options) : DefaultAuthorizationPolicyProvider(options)
{
    public const string Prefix = "perm:";

    public override async Task<AuthorizationPolicy?> GetPolicyAsync(string policyName)
    {
        if (!policyName.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return await base.GetPolicyAsync(policyName);
        }

        return new AuthorizationPolicyBuilder(AuthSchemes.Application)
            .RequireAuthenticatedUser()
            .AddRequirements(new PermissionRequirement(policyName[Prefix.Length..]))
            .Build();
    }
}

internal static class PermissionEndpointExtensions
{
    public static TBuilder RequirePermission<TBuilder>(this TBuilder builder, string permission)
        where TBuilder : IEndpointConventionBuilder =>
        builder.RequireAuthorization(PermissionPolicyProvider.Prefix + permission);
}

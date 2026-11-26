using ITNavet.Core.Audit;
using ITNavet.Core.Security;
using ITNavet.Core.Sessions;
using ITNavet.Infrastructure.Audit;
using ITNavet.Infrastructure.Bootstrap;
using ITNavet.Infrastructure.Data;
using ITNavet.Infrastructure.Identity;
using ITNavet.Infrastructure.Migrations;
using ITNavet.Infrastructure.Security;
using ITNavet.Infrastructure.Sessions;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace ITNavet.Infrastructure;

public static class InfrastructureServices
{
    public static IServiceCollection AddItNavetInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<DatabaseOptions>()
            .Bind(configuration.GetSection(DatabaseOptions.Section))
            .Validate(o => !string.IsNullOrWhiteSpace(o.ConnectionString), "Database:ConnectionString saknas.")
            .ValidateOnStart();
        services.AddOptions<SessionPolicyOptions>()
            .Bind(configuration.GetSection(SessionPolicyOptions.Section))
            .Validate(o => o.IdleTimeoutMinutes is >= 1 and <= 720, "Sessions:IdleTimeoutMinutes måste vara 1–720.")
            .Validate(o => o.AbsoluteTimeoutHours is >= 1 and <= 24, "Sessions:AbsoluteTimeoutHours måste vara 1–24.")
            .ValidateOnStart();

        services.AddOptions<IdentityProviderPolicyOptions>().Bind(configuration.GetSection(IdentityProviderPolicyOptions.Section));

        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<IDbConnectionFactory, MySqlConnectionFactory>();
        services.AddSingleton<MigrationRunner>();
        services.AddSingleton<IAuditWriter, MySqlAuditWriter>();
        services.AddSingleton<AuditReader>();
        services.AddSingleton<ISessionStore, SessionStore>();
        services.AddSingleton<TotpReplayGuard>();
        services.AddSingleton<IGrantSource, MySqlGrantSource>();
        services.AddSingleton<IAccessEvaluator, AccessEvaluator>();
        services.AddScoped<BootstrapService>();
        services.AddSingleton<Registers.OrganisationStore>();
        services.AddSingleton<Registers.PersonStore>();
        services.AddSingleton<Access.ServiceIdentityStore>();
        services.AddScoped<Access.AccessAdministration>();
        services.AddScoped<ExternalLoginService>();
        services.AddScoped<IUserStore<UserAccount>, UserStore>();
        return services;
    }

    /// <summary>Identity-inställningar som gäller både webbappen och serverlokala kommandon.</summary>
    public static void ConfigureIdentity(IdentityOptions o)
    {
        // Längd framför teckenklasser (ASVS V6). Ingen sammansättningsregel.
        o.Password.RequiredLength = 12;
        o.Password.RequireDigit = false;
        o.Password.RequireLowercase = false;
        o.Password.RequireUppercase = false;
        o.Password.RequireNonAlphanumeric = false;
        o.Password.RequiredUniqueChars = 4;

        // Tillfällig spärr: begränsar gissningar utan att möjliggöra permanent utelåsning av andra.
        o.Lockout.AllowedForNewUsers = true;
        o.Lockout.MaxFailedAccessAttempts = 5;
        o.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);

        o.User.RequireUniqueEmail = false;
        o.User.AllowedUserNameCharacters = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789-._@";
        o.SignIn.RequireConfirmedAccount = false;
        o.SignIn.RequireConfirmedEmail = false;
    }
}

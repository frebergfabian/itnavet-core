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

        services.AddOptions<ITNavet.Core.Cases.BusinessOptions>().Bind(configuration.GetSection(ITNavet.Core.Cases.BusinessOptions.Section))
            .Validate(o => TimeZoneInfo.TryFindSystemTimeZoneById(o.TimeZone, out _), "Business:TimeZone är inte en känd tidszon.")
            .ValidateOnStart();
        services.AddOptions<Work.AttachmentOptions>().Bind(configuration.GetSection(Work.AttachmentOptions.Section))
            .Validate(o => !string.IsNullOrWhiteSpace(o.StoragePath) && !string.IsNullOrWhiteSpace(o.QuarantinePath), "Attachments:StoragePath och QuarantinePath krävs.")
            .Validate(o => o.ScanMode is "Required" or "Disabled", "Attachments:ScanMode måste vara Required eller Disabled.")
            .Validate(o => o.MaxBytes is > 0 and <= 1024L * 1024 * 1024, "Attachments:MaxBytes måste vara 1 byte–1 GiB.")
            .ValidateOnStart();
        services.AddOptions<Work.JobOptions>().Bind(configuration.GetSection(Work.JobOptions.Section));
        services.AddSingleton<Work.CaseStore>();
        services.AddSingleton<Work.ResourceRegistry>();
        services.AddSingleton<Work.CommentStore>();
        services.AddSingleton<Work.NotificationStore>();
        services.AddSingleton<Work.JobQueue>();
        services.AddSingleton<Work.JobRunner>();
        services.AddSingleton<Work.IAttachmentScanner, Work.ClamdScanner>();
        services.AddSingleton<Work.AttachmentService>();
        services.AddScoped<Work.SearchService>();
        services.AddScoped<Work.PersonDataExport>();
        services.AddScoped<Work.IJobHandler, Work.AttachmentScanJob>();
        services.AddScoped<Work.IJobHandler, Work.ScanPendingAttachmentsJob>();
        services.AddScoped<Work.IOutboxSubscriber, Work.CaseNotificationSubscriber>();
        services.AddSingleton<Packages.PackageService>();
        services.AddSingleton<Work.MaintenanceState>();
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

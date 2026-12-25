using BlueMail.Application.Common;
using BlueMail.Application.Features.Admin.Tenants;
using BlueMail.Application.Features.Admin.Users;
using BlueMail.Application.Seeding;
using BlueMail.Domain.Identity;
using BlueMail.Infrastructure.Persistence;
using BlueMail.MailStore;
using FluentValidation;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace BlueMail.Application;

public static class ApplicationServices
{
    /// <summary>Services every process needs: mail store, provisioning, seeding.</summary>
    public static IServiceCollection AddBlueMailApplicationCore(this IServiceCollection services)
    {
        services.AddBlueMailMailStore();
        services.AddBlueMailSendingCore();
        services.AddScoped<UserProvisioning>();
        services.AddScoped<Features.AdminCenter.ActivityRecorder>();
        services.AddScoped<TenantProvisioning>();
        services.AddScoped<SampleDataSeeder>();
        return services;
    }

    /// <summary>MediatR features of the web API. They need an authenticated <see cref="ICurrentUser"/>.</summary>
    public static IServiceCollection AddBlueMailApiFeatures(this IServiceCollection services)
    {
        services.AddBlueMailApplicationCore();
        services.AddScoped<Features.Mail.MailboxOpener>();
        services.AddScoped<Features.Mail.SignedContent>();
        services.AddSingleton<Features.Mail.WopiFileIds>();
        services.AddSingleton<Features.Mail.OfficeDiscovery>();
        services.AddSingleton<Features.Mail.DriveClient>();
        services.AddScoped<Features.Mail.DriveAccess>();
        services.AddScoped<Features.Mail.DriveSharing>();
        services.AddSingleton<Features.Me.LauncherTileSource>();
        services.AddScoped<Features.Me.LauncherTiles>();
        services.AddScoped<Features.Me.OrgMessages>();
        services.AddScoped<Features.Mail.WopiHost>();
        services.AddScoped<Features.Sending.UploadService>();
        services.AddScoped<Features.Sending.LargeFiles>();
        services.AddMediatR(cfg =>
        {
            cfg.RegisterServicesFromAssembly(typeof(ApplicationServices).Assembly);
            cfg.AddOpenBehavior(typeof(ValidationBehavior<,>));
        });
        services.AddValidatorsFromAssembly(typeof(ApplicationServices).Assembly, includeInternalTypes: true);
        return services;
    }

    /// <summary>Drafts, sending and the dispatcher: used by the API and by BlueMail.Outbound (no ICurrentUser needed).</summary>
    public static IServiceCollection AddBlueMailSendingCore(this IServiceCollection services)
    {
        services.TryAddScoped<Features.Sending.DkimKeyService>(); // BlueID registration may have added it
        services.AddScoped<Features.SecureMail.SmimeService>();
        services.AddScoped<Features.SecureMail.SmimeSending>();
        services.AddSingleton<Features.SecureMail.SmimeRevocation>();
        services.AddScoped<BlueMail.MailStore.ISmimeOpener, Features.SecureMail.SmimeOpener>();
        services.AddScoped<Features.Sending.MimeComposer>();
        services.AddScoped<Features.Sending.SenderPolicy>();
        services.AddScoped<Features.Sending.DraftService>();
        services.AddScoped<Features.Sending.SendService>();
        services.AddScoped<Features.Sending.TenantSendingLimit>();
        services.AddSingleton<Features.Sending.OutgoingDispatcher>();
        services.AddScoped<Features.Mail.SearchContexts>();
        services.AddSingleton<Features.Rules.Srs>();
        services.AddSingleton<Features.Sending.Verp>();
        services.AddSingleton(new Features.Sending.AbuseOptions());
        services.AddScoped<Features.Sending.SenderReputation>();
        services.AddScoped<Features.Sending.FeedbackProcessor>();
        services.AddScoped<Features.Sending.AggregateReportProcessor>();
        services.AddScoped<Features.Sending.ConfidentialService>();
        services.AddScoped<Features.Rules.SystemMail>();
        services.AddScoped<Features.Rules.SrsBounces>();
        services.AddScoped<Features.Calendar.Invites>();
        services.AddScoped<Features.Calendar.Calendars>();
        services.AddScoped<Features.Calendar.RoomBooker>();
        services.AddScoped<Features.Rules.MailboxRules>();
        services.AddScoped<Features.Rules.AwayDecliner>();
        services.AddScoped<Features.Rules.InviteTracker>();
        services.AddScoped<Features.Calendar.ReservationImporter>();
        services.AddScoped<Features.Rules.InboxOrganizer>();
        services.AddScoped<Features.Mail.SnoozeService>();
        services.AddScoped<Features.Admin.Policies.PolicyService>();
        services.AddScoped<Features.Admin.Policies.RoutingEngine>();
        services.AddScoped<Features.Admin.Directory.GroupPosting>();
        services.AddScoped<Features.Sending.OtherTenantInbound>();
        services.AddScoped<Features.Contacts.ContactRecorder>();
        services.AddScoped<Features.Rules.FilterRules>();
        services.AddScoped<Features.Antispam.BayesStore>();
        services.AddScoped<Features.Antispam.SpamLearning>();
        services.AddScoped<Features.Antispam.Greylisting>();
        services.AddScoped<Features.Antispam.PhishingReports>();
        return services;
    }
}

using BlueMail.Infrastructure.Health;
using Microsoft.Extensions.DependencyInjection;

namespace BlueMail.Infrastructure;

public static class ServiceHeartbeatRegistration
{
    /// <summary>For the process that runs <paramref name="component"/> (one of <see cref="MailComponents"/>).</summary>
    public static IServiceCollection AddServiceHeartbeat(this IServiceCollection services, string component)
    {
        services.AddHostedService(sp => ActivatorUtilities.CreateInstance<ServiceHeartbeat>(sp, component));
        return services;
    }
}

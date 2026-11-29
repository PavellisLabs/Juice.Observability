using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Juice.Observability.Notifications.Incidents
{
    /// <summary>
    /// Composes the incident notice worker (<c>Incidents:Notifications</c>, hardening H1): the options checked at start and the leased <c>incident-notices</c>
    /// worker. Called by <see cref="NotificationsRegistration.AddPlatformNotifications"/> inside the pipeline's gate, so a pipeline that didn't start has no
    /// worker. Core only: no escalation module is needed.
    /// </summary>
    public static class IncidentNoticeComposition
    {
        public static IServiceCollection Add(IServiceCollection services, IConfiguration configuration)
        {
            services.AddOptions<IncidentNoticeOptions>().Bind(configuration.GetSection(IncidentNoticeOptions.Section)).ValidateOnStart();
            services.AddSingleton<IValidateOptions<IncidentNoticeOptions>, IncidentNoticeOptionsValidation>();
            services.AddScoped<IncidentNoticeSender>();
            services.AddHostedService<IncidentNoticeWorker>();
            return services;
        }
    }

    internal sealed class IncidentNoticeOptionsValidation : IValidateOptions<IncidentNoticeOptions>
    {
        public ValidateOptionsResult Validate(string? name, IncidentNoticeOptions options)
            => options.Problems().ToList() is { Count: > 0 } problems ? ValidateOptionsResult.Fail(problems) : ValidateOptionsResult.Success;
    }
}

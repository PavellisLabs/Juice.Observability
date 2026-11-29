using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Juice.Observability.Notifications.Incidents
{
    /// <summary>Composes the incident notice worker (<c>Incidents:Notifications</c>). Slice B fills this in; until then it registers nothing.</summary>
    public static class IncidentNoticeComposition
    {
        public static IServiceCollection Add(IServiceCollection services, IConfiguration configuration) => services;
    }
}

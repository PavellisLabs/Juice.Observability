using System.Diagnostics;

namespace Juice.Observability.Extensibility;

/// <summary>
/// The spans of one run or validation. When <see cref="Enabled"/> is true, spans started on <see cref="Executions"/> are exported (to the platform's integration
/// receiver) with the instance's identity, which the Collector takes from the instance's token and not from the span. When it is false the source is still
/// usable and records nothing, so a plugin never needs to check. At most a bounded number of spans per run are exported.
/// </summary>
public interface IIntegrationTelemetry
{
    bool Enabled { get; }

    ActivitySource Executions { get; }
}

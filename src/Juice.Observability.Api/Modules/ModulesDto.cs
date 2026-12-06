using Juice.Observability.Extensibility;

namespace Juice.Observability.Api
{
    /// <summary>
    /// What a site runs (<c>GET /api/v1/modules</c>, any platform role): names and versions, read without the database.
    /// <see cref="Unclaimed"/> names the features that moved out of the core into a module (<c>slos</c>) which hold data in this database and have no module here:
    /// found by a check at start, null until it has answered (and when it couldn't read the database). The data is left as it is.
    /// </summary>
    public sealed record ModulesDto(string CoreVersion, IReadOnlyList<ModuleDto> Items, IReadOnlyList<string>? Unclaimed = null);

    /// <summary><see cref="Kind"/> is <c>core</c> for the platform itself and <c>module</c> for every other; <see cref="Capabilities"/> is empty for a module that declares none.</summary>
    public sealed record ModuleDto(string Name, string DisplayName, string Version, string Kind, string SupportedCore, ConsoleManifest? Console, IReadOnlyList<CapabilityInfo> Capabilities);
}

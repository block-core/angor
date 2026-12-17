namespace Angor.Sdk.Funding.Projects;

/// <summary>
/// Well-known error strings returned by project discovery so the UI can tell
/// "a service is unreachable" apart from an ordinary empty result.
/// </summary>
public static class ProjectDiscoveryErrors
{
    public const string RelaysUnavailable = "Project discovery is unavailable. Please try again shortly.";
    public const string IndexerUnavailable = "Projects were found on the relays but could not be verified with the indexer. Please try again shortly.";
}

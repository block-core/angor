namespace Angor.Sdk.Funding.Projects;

/// <summary>
/// Well-known error strings returned by project discovery so the UI can tell
/// "nothing matched" apart from "a service is unreachable".
/// </summary>
public static class ProjectDiscoveryErrors
{
    public const string RelaysUnavailable = "Project discovery is unavailable. Please try again shortly.";
    public const string IndexerUnavailable = "Projects were found on the relays but could not be verified with the indexer. Please try again shortly.";
    public const string NoValidProjects = "No valid on-chain projects found from Nostr events";
}

public static class ProjectNetworkFilter
{
    /// <summary>
    /// True when a project published with <paramref name="projectNetworkName"/> belongs to the
    /// currently selected network. Projects with an empty NetworkName are legacy testnet projects
    /// created before the field existed.
    /// </summary>
    public static bool IsMatchingNetwork(string? projectNetworkName, string currentNetworkName)
    {
        if (string.IsNullOrEmpty(projectNetworkName))
        {
            return currentNetworkName != "Main" && currentNetworkName != "Liquid";
        }

        return string.Equals(projectNetworkName, currentNetworkName, StringComparison.OrdinalIgnoreCase);
    }
}

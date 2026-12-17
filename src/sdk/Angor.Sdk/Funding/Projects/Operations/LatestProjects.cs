using Angor.Sdk.Funding.Projects.Dtos;
using Angor.Sdk.Funding.Services;
using Angor.Shared;
using CSharpFunctionalExtensions;
using MediatR;

namespace Angor.Sdk.Funding.Projects.Operations;

public static class LatestProjects
{
    public record LatestProjectsRequest : IRequest<Result<LatestProjectsResponse>>;

    public record LatestProjectsResponse(IEnumerable<ProjectDto> Projects);

    /// <summary>Shared by the handler and <c>DocumentProjectService</c> discovery so both apply the same rule.</summary>
    internal static bool IsMatchingNetwork(string projectNetworkName, string currentNetworkName)
    {
        // Projects created before NetworkName existed have an empty value on BOTH networks (mainnet, 2026-12-17:
        // 6 of the 12 renderable projects). Treating them as testnet hid real mainnet projects. Every project
        // reaching this filter has already been validated against the current network's indexer, which is the
        // authority for legacy projects, so an empty name is accepted.
        if (string.IsNullOrEmpty(projectNetworkName))
        {
            return true;
        }

        return string.Equals(projectNetworkName, currentNetworkName, StringComparison.OrdinalIgnoreCase);
    }

    public class LatestProjectsHandler(IProjectService projectService, INetworkConfiguration networkConfiguration)
        : IRequestHandler<LatestProjectsRequest, Result<LatestProjectsResponse>>
    {
        public async Task<Result<LatestProjectsResponse>> Handle(LatestProjectsRequest request, CancellationToken cancellationToken)
        {
            var currentNetworkName = networkConfiguration.GetNetwork().Name;

            var projects = await projectService.LatestFromNostrAsync();
            return projects.Map(sequence => new LatestProjectsResponse(
                sequence
                    .Where(p => IsMatchingNetwork(p.NetworkName, currentNetworkName))
                    .OrderByDescending(p => p.StartingDate)
                    .Select(project => project.ToDto())));
        }
    }
}

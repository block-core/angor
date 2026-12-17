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

    public class LatestProjectsHandler(IProjectService projectService, INetworkConfiguration networkConfiguration)
        : IRequestHandler<LatestProjectsRequest, Result<LatestProjectsResponse>>
    {
        public async Task<Result<LatestProjectsResponse>> Handle(LatestProjectsRequest request, CancellationToken cancellationToken)
        {
            var currentNetworkName = networkConfiguration.GetNetwork().Name;

            var projects = await projectService.LatestFromNostrAsync(currentNetworkName);
            return projects.Map(sequence => new LatestProjectsResponse(
                sequence
                    .Where(p => ProjectNetworkFilter.IsMatchingNetwork(p.NetworkName, currentNetworkName))
                    .OrderByDescending(p => p.StartingDate)
                    .Select(project => project.ToDto())));
        }
    }
}

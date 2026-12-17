using Angor.Data.Documents.Interfaces;
using Angor.Sdk.Funding.Projects;
using Angor.Sdk.Funding.Projects.Domain;
using Angor.Sdk.Funding.Shared;
using Angor.Sdk.Funding.Services;
using CSharpFunctionalExtensions;
using Angor.Shared.Models;
using Angor.Shared.Services;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Angor.Sdk.Tests.Funding.Projects;

public class ProjectDiscoveryRecoveryTests
{
    [Fact]
    public async Task Discovery_WhenFirstRelayCompletesBeforeConnectionsSettle_Retries()
    {
        var relay = new Mock<IRelayService>();
        int attempts = 0;
        relay.Setup(x => x.LookupLatestProjects<ProjectInfo>(
                It.IsAny<Action<EventInfo<ProjectInfo>>>(), It.IsAny<Action>(), 30, It.IsAny<DateTime?>()))
            .Callback<Action<EventInfo<ProjectInfo>>, Action, int, DateTime?>((next, complete, _, _) =>
            {
                if (++attempts == 2)
                    next(new EventInfo<ProjectInfo>("event", new ProjectInfo { ProjectIdentifier = "project" }));
                complete();
            });
        var service = new DocumentProjectService(Mock.Of<IGenericDocumentCollection<Project>>(),
            relay.Object, Mock.Of<IAngorIndexerService>(), NullLogger<DocumentProjectService>.Instance);

        var result = await service.LatestFromNostrAsync();

        attempts.Should().Be(2);
        result.IsSuccess.Should().BeTrue(); // Discovery succeeded; the fake project is unknown to the indexer and ignored.
        result.Value.Should().BeEmpty();
    }

    // Deliberate behaviour change: one project whose on-chain validation fails (e.g. its indexer request
    // errors) is skipped; it no longer fails the whole discovery. Other discovered projects are still returned.
    [Fact]
    public async Task Discovery_WhenOneProjectValidationFails_SkipsItAndReturnsTheOthers()
    {
        // Arrange
        var relay = new Mock<IRelayService>();
        relay.Setup(x => x.LookupLatestProjects<ProjectInfo>(
                It.IsAny<Action<EventInfo<ProjectInfo>>>(), It.IsAny<Action>(), 30, It.IsAny<DateTime?>()))
            .Callback<Action<EventInfo<ProjectInfo>>, Action, int, DateTime?>((next, complete, _, _) =>
            {
                next(new EventInfo<ProjectInfo>("event-bad", new ProjectInfo { ProjectIdentifier = "bad" }));
                next(new EventInfo<ProjectInfo>("event-good", new ProjectInfo { ProjectIdentifier = "good" }));
                complete();
            });

        var indexer = new Mock<IAngorIndexerService>();
        indexer.Setup(x => x.GetProjectByIdAsync("bad")).ThrowsAsync(new HttpRequestException("offline"));
        indexer.Setup(x => x.GetProjectByIdAsync("good"))
            .ReturnsAsync(new ProjectIndexerData { ProjectIdentifier = "good", NostrEventId = "event-good" });

        var goodProject = new Project { Id = new ProjectId("good") };
        var collection = new Mock<IGenericDocumentCollection<Project>>();
        collection.Setup(x => x.FindByIdsAsync(It.IsAny<IEnumerable<string>>()))
            .ReturnsAsync(Result.Success<IEnumerable<Project>>(new[] { goodProject }));

        var service = new DocumentProjectService(collection.Object, relay.Object, indexer.Object,
            NullLogger<DocumentProjectService>.Instance);

        // Act
        var result = await service.LatestFromNostrAsync();

        // Assert
        result.IsSuccess.Should().BeTrue();
        result.Value.Select(p => p.Id.Value).Should().BeEquivalentTo("good");
        collection.Verify(x => x.FindByIdsAsync(It.Is<IEnumerable<string>>(ids => ids.SequenceEqual(new[] { "good" }))),
            Times.Once);
        collection.Verify(x => x.FindByIdsAsync(It.Is<IEnumerable<string>>(ids => ids.Contains("bad"))), Times.Never);
    }

    [Fact]
    public async Task Discovery_WhenEveryIndexerCallFails_ReturnsIndexerUnavailable()
    {
        // Arrange
        var relay = new Mock<IRelayService>();
        relay.Setup(x => x.LookupLatestProjects<ProjectInfo>(
                It.IsAny<Action<EventInfo<ProjectInfo>>>(), It.IsAny<Action>(), 30, It.IsAny<DateTime?>()))
            .Callback<Action<EventInfo<ProjectInfo>>, Action, int, DateTime?>((next, complete, _, _) =>
            {
                next(new EventInfo<ProjectInfo>("event", new ProjectInfo { ProjectIdentifier = "project" }));
                complete();
            });
        var indexer = new Mock<IAngorIndexerService>();
        indexer.Setup(x => x.GetProjectByIdAsync("project")).ThrowsAsync(new HttpRequestException("offline"));
        var service = new DocumentProjectService(Mock.Of<IGenericDocumentCollection<Project>>(),
            relay.Object, indexer.Object, NullLogger<DocumentProjectService>.Instance);

        // Act
        var result = await service.LatestFromNostrAsync();

        // Assert
        result.IsFailure.Should().BeTrue();
        result.Error.Should().Be(ProjectDiscoveryErrors.IndexerUnavailable);
    }

    // Anyone can publish kind-3030 events. Events the indexer does not know must be ignored, never
    // surfaced as an error, so a flood of bogus events cannot break discovery for everyone.
    [Fact]
    public async Task Discovery_WhenProjectIsUnknownToIndexer_IgnoresIt()
    {
        var relay = new Mock<IRelayService>();
        relay.Setup(x => x.LookupLatestProjects<ProjectInfo>(
                It.IsAny<Action<EventInfo<ProjectInfo>>>(), It.IsAny<Action>(), 30, It.IsAny<DateTime?>()))
            .Callback<Action<EventInfo<ProjectInfo>>, Action, int, DateTime?>((next, complete, _, _) =>
            {
                next(new EventInfo<ProjectInfo>("event", new ProjectInfo { ProjectIdentifier = "project" }));
                complete();
            });
        var indexer = new Mock<IAngorIndexerService>();
        indexer.Setup(x => x.GetProjectByIdAsync("project")).ReturnsAsync((ProjectIndexerData?)null);
        var service = new DocumentProjectService(Mock.Of<IGenericDocumentCollection<Project>>(),
            relay.Object, indexer.Object, NullLogger<DocumentProjectService>.Instance);

        var result = await service.LatestFromNostrAsync();

        result.IsSuccess.Should().BeTrue();
        result.Value.Should().BeEmpty();
    }

    [Fact]
    public async Task Discovery_WhenFirstPageIsUnverifiedSpam_PagesBackUntilVerifiedProjectsFound()
    {
        var relay = new Mock<IRelayService>();
        var newest = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        relay.Setup(x => x.LookupLatestProjects<ProjectInfo>(
                It.IsAny<Action<EventInfo<ProjectInfo>>>(), It.IsAny<Action>(), 30, It.IsAny<DateTime?>()))
            .Callback<Action<EventInfo<ProjectInfo>>, Action, int, DateTime?>((next, complete, limit, until) =>
            {
                if (until == null)
                {
                    // 30 spam events claiming to be mainnet projects, none known to the indexer
                    for (var i = 0; i < limit; i++)
                        next(new EventInfo<ProjectInfo>($"spam-{i}",
                            new ProjectInfo { ProjectIdentifier = $"spam-{i}", NetworkName = "Main" },
                            newest.AddMinutes(-i)));
                }
                else
                {
                    next(new EventInfo<ProjectInfo>("real-event",
                        new ProjectInfo { ProjectIdentifier = "real", NetworkName = "Main" },
                        until.Value.AddMinutes(-1)));
                }
                complete();
            });

        var indexer = new Mock<IAngorIndexerService>();
        indexer.Setup(x => x.GetProjectByIdAsync(It.Is<string>(id => id.StartsWith("spam-"))))
            .ReturnsAsync((ProjectIndexerData?)null);
        indexer.Setup(x => x.GetProjectByIdAsync("real"))
            .ReturnsAsync(new ProjectIndexerData { ProjectIdentifier = "real", NostrEventId = "real-event" });

        var realProject = new Project { Id = new ProjectId("real"), NetworkName = "Main" };
        var collection = new Mock<IGenericDocumentCollection<Project>>();
        collection.Setup(x => x.FindByIdsAsync(It.IsAny<IEnumerable<string>>()))
            .ReturnsAsync(Result.Success<IEnumerable<Project>>(new[] { realProject }));

        var service = new DocumentProjectService(collection.Object, relay.Object, indexer.Object,
            NullLogger<DocumentProjectService>.Instance);

        var result = await service.LatestFromNostrAsync("Main");

        result.IsSuccess.Should().BeTrue();
        result.Value.Select(p => p.Id.Value).Should().BeEquivalentTo("real");
        collection.Verify(x => x.FindByIdsAsync(It.Is<IEnumerable<string>>(ids => ids.SequenceEqual(new[] { "real" }))), Times.Once);
    }

    // Relays are shared between networks. When the newest page is full of other-network projects,
    // discovery must page further back (using the oldest created_at as cursor) and must not hit the
    // indexer for projects that don't belong to the current network.
    [Fact]
    public async Task Discovery_WhenFirstPageIsOtherNetwork_PagesBackUntilCurrentNetworkProjectsFound()
    {
        var relay = new Mock<IRelayService>();
        var untils = new List<DateTime?>();
        var newest = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        relay.Setup(x => x.LookupLatestProjects<ProjectInfo>(
                It.IsAny<Action<EventInfo<ProjectInfo>>>(), It.IsAny<Action>(), 30, It.IsAny<DateTime?>()))
            .Callback<Action<EventInfo<ProjectInfo>>, Action, int, DateTime?>((next, complete, limit, until) =>
            {
                untils.Add(until);
                if (until == null)
                {
                    for (var i = 0; i < limit; i++)
                        next(new EventInfo<ProjectInfo>($"test-{i}",
                            new ProjectInfo { ProjectIdentifier = $"test-{i}", NetworkName = "Angornet" },
                            newest.AddMinutes(-i)));
                }
                else
                {
                    next(new EventInfo<ProjectInfo>("main-event",
                        new ProjectInfo { ProjectIdentifier = "main", NetworkName = "Main" },
                        until.Value.AddMinutes(-1)));
                }
                complete();
            });

        var indexer = new Mock<IAngorIndexerService>();
        indexer.Setup(x => x.GetProjectByIdAsync("main"))
            .ReturnsAsync(new ProjectIndexerData { ProjectIdentifier = "main", NostrEventId = "main-event" });

        var mainProject = new Project { Id = new ProjectId("main"), NetworkName = "Main" };
        var collection = new Mock<IGenericDocumentCollection<Project>>();
        collection.Setup(x => x.FindByIdsAsync(It.IsAny<IEnumerable<string>>()))
            .ReturnsAsync(Result.Success<IEnumerable<Project>>(new[] { mainProject }));

        var service = new DocumentProjectService(collection.Object, relay.Object, indexer.Object,
            NullLogger<DocumentProjectService>.Instance);

        var result = await service.LatestFromNostrAsync("Main");

        result.IsSuccess.Should().BeTrue();
        result.Value.Select(p => p.Id.Value).Should().BeEquivalentTo("main");
        untils.Count.Should().BeGreaterThan(1);
        untils[0].Should().BeNull();
        untils[1].Should().Be(newest.AddMinutes(-29).AddSeconds(-1));
        indexer.Verify(x => x.GetProjectByIdAsync(It.Is<string>(id => id.StartsWith("test-"))), Times.Never);
    }

    [Fact]
    public async Task Discovery_WhenNoEventsBelongToCurrentNetwork_ReturnsEmptySuccess()
    {
        var relay = new Mock<IRelayService>();
        relay.Setup(x => x.LookupLatestProjects<ProjectInfo>(
                It.IsAny<Action<EventInfo<ProjectInfo>>>(), It.IsAny<Action>(), 30, It.IsAny<DateTime?>()))
            .Callback<Action<EventInfo<ProjectInfo>>, Action, int, DateTime?>((next, complete, _, until) =>
            {
                if (until == null)
                    next(new EventInfo<ProjectInfo>("event",
                        new ProjectInfo { ProjectIdentifier = "test", NetworkName = "Angornet" },
                        DateTime.UtcNow));
                complete();
            });
        var indexer = new Mock<IAngorIndexerService>();
        var service = new DocumentProjectService(Mock.Of<IGenericDocumentCollection<Project>>(),
            relay.Object, indexer.Object, NullLogger<DocumentProjectService>.Instance);

        var result = await service.LatestFromNostrAsync("Main");

        result.IsSuccess.Should().BeTrue();
        result.Value.Should().BeEmpty();
        indexer.Verify(x => x.GetProjectByIdAsync(It.IsAny<string>()), Times.Never);
    }
}

using Angor.Data.Documents.Interfaces;
using Angor.Sdk.Funding.Projects;
using Angor.Sdk.Funding.Projects.Domain;
using Angor.Sdk.Funding.Shared;
using Angor.Sdk.Funding.Services;
using CSharpFunctionalExtensions;
using Angor.Shared;
using Angor.Shared.Models;
using Angor.Shared.Networks;
using Angor.Shared.Services;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Angor.Sdk.Tests.Funding.Projects;

public class ProjectDiscoveryRecoveryTests
{
    /// <summary>Test projects below carry no NetworkName, which the legacy rule treats as a testnet project.</summary>
    private static INetworkConfiguration AngornetConfiguration() => NetworkConfigurationFor(AngorNetwork.Angornet());

    private static INetworkConfiguration NetworkConfigurationFor(AngorNetwork network)
    {
        var config = new Mock<INetworkConfiguration>();
        config.Setup(x => x.GetNetwork()).Returns(network);
        return config.Object;
    }

    [Fact]
    public async Task Discovery_WhenFirstRelayCompletesBeforeConnectionsSettle_Retries()
    {
        var relay = new Mock<IRelayService>();
        int attempts = 0;
        relay.Setup(x => x.LookupLatestProjects<ProjectInfo>(
                It.IsAny<Action<EventInfo<ProjectInfo>>>(), It.IsAny<Action>(), It.IsAny<int>()))
            .Callback<Action<EventInfo<ProjectInfo>>, Action, int>((next, complete, _) =>
            {
                if (++attempts == 2)
                    next(new EventInfo<ProjectInfo>("event", new ProjectInfo { ProjectIdentifier = "project" }));
                complete();
            });
        var service = new DocumentProjectService(Mock.Of<IGenericDocumentCollection<Project>>(),
            relay.Object, Mock.Of<IAngorIndexerService>(), AngornetConfiguration(), NullLogger<DocumentProjectService>.Instance);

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
                It.IsAny<Action<EventInfo<ProjectInfo>>>(), It.IsAny<Action>(), It.IsAny<int>()))
            .Callback<Action<EventInfo<ProjectInfo>>, Action, int>((next, complete, _) =>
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
            AngornetConfiguration(), NullLogger<DocumentProjectService>.Instance);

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
                It.IsAny<Action<EventInfo<ProjectInfo>>>(), It.IsAny<Action>(), It.IsAny<int>()))
            .Callback<Action<EventInfo<ProjectInfo>>, Action, int>((next, complete, _) =>
            {
                next(new EventInfo<ProjectInfo>("event", new ProjectInfo { ProjectIdentifier = "project" }));
                complete();
            });
        var indexer = new Mock<IAngorIndexerService>();
        indexer.Setup(x => x.GetProjectByIdAsync("project")).ThrowsAsync(new HttpRequestException("offline"));
        var service = new DocumentProjectService(Mock.Of<IGenericDocumentCollection<Project>>(),
            relay.Object, indexer.Object, AngornetConfiguration(), NullLogger<DocumentProjectService>.Instance);

        // Act
        var result = await service.LatestFromNostrAsync();

        // Assert
        result.IsFailure.Should().BeTrue();
        result.Error.Should().Be(ProjectDiscoveryErrors.IndexerUnavailable);
    }

    // Anyone can publish kind-3030 events. Events the indexer does not know are ignored, never surfaced as an
    // error: the trusted path to a project is searching by its id, discovery is only a convenience list.
    [Fact]
    public async Task Discovery_WhenProjectIsUnknownToIndexer_IgnoresIt()
    {
        var relay = new Mock<IRelayService>();
        relay.Setup(x => x.LookupLatestProjects<ProjectInfo>(
                It.IsAny<Action<EventInfo<ProjectInfo>>>(), It.IsAny<Action>(), It.IsAny<int>()))
            .Callback<Action<EventInfo<ProjectInfo>>, Action, int>((next, complete, _) =>
            {
                next(new EventInfo<ProjectInfo>("event", new ProjectInfo { ProjectIdentifier = "project" }));
                complete();
            });
        var indexer = new Mock<IAngorIndexerService>();
        indexer.Setup(x => x.GetProjectByIdAsync("project")).ReturnsAsync((ProjectIndexerData?)null);
        var service = new DocumentProjectService(Mock.Of<IGenericDocumentCollection<Project>>(),
            relay.Object, indexer.Object, AngornetConfiguration(), NullLogger<DocumentProjectService>.Instance);

        var result = await service.LatestFromNostrAsync();

        result.IsSuccess.Should().BeTrue();
        result.Value.Should().BeEmpty();
    }

    // The page is taken from verified projects, so unverified events newer than the real ones cannot push
    // them off the page.
    [Fact]
    public async Task Discovery_TakesPageFromVerifiedProjects_UnverifiedEventsDoNotCrowdOutRealOnes()
    {
        var relay = new Mock<IRelayService>();
        relay.Setup(x => x.LookupLatestProjects<ProjectInfo>(
                It.IsAny<Action<EventInfo<ProjectInfo>>>(), It.IsAny<Action>(), It.IsAny<int>()))
            .Callback<Action<EventInfo<ProjectInfo>>, Action, int>((next, complete, _) =>
            {
                for (var i = 0; i < 40; i++)
                    next(new EventInfo<ProjectInfo>($"spam-{i}",
                        new ProjectInfo { ProjectIdentifier = $"spam-{i}", NetworkName = "Main", StartDate = new DateTime(2026, 6, 1).AddDays(i) }));
                next(new EventInfo<ProjectInfo>("real-event",
                    new ProjectInfo { ProjectIdentifier = "real", NetworkName = "Main", StartDate = new DateTime(2025, 1, 1) }));
                complete();
            });

        var indexer = new Mock<IAngorIndexerService>();
        indexer.Setup(x => x.GetProjectByIdAsync(It.Is<string>(id => id.StartsWith("spam-"))))
            .ReturnsAsync((ProjectIndexerData?)null);
        indexer.Setup(x => x.GetProjectByIdAsync("real"))
            .ReturnsAsync(new ProjectIndexerData { ProjectIdentifier = "real", NostrEventId = "real-event" });

        var collection = new Mock<IGenericDocumentCollection<Project>>();
        collection.Setup(x => x.FindByIdsAsync(It.IsAny<IEnumerable<string>>()))
            .ReturnsAsync(Result.Success<IEnumerable<Project>>(new[] { new Project { Id = new ProjectId("real") } }));

        var service = new DocumentProjectService(collection.Object, relay.Object, indexer.Object,
            NetworkConfigurationFor(AngorNetwork.Main()), NullLogger<DocumentProjectService>.Instance);

        var result = await service.LatestFromNostrAsync();

        result.IsSuccess.Should().BeTrue();
        result.Value.Select(p => p.Id.Value).Should().BeEquivalentTo("real");
    }

    [Fact]
    public async Task Discovery_WhenNoEventsBelongToCurrentNetwork_ReturnsEmptySuccessWithoutIndexerCalls()
    {
        var relay = new Mock<IRelayService>();
        relay.Setup(x => x.LookupLatestProjects<ProjectInfo>(
                It.IsAny<Action<EventInfo<ProjectInfo>>>(), It.IsAny<Action>(), It.IsAny<int>()))
            .Callback<Action<EventInfo<ProjectInfo>>, Action, int>((next, complete, _) =>
            {
                next(new EventInfo<ProjectInfo>("event", new ProjectInfo { ProjectIdentifier = "test", NetworkName = "Angornet" }));
                complete();
            });
        var indexer = new Mock<IAngorIndexerService>();
        var service = new DocumentProjectService(Mock.Of<IGenericDocumentCollection<Project>>(),
            relay.Object, indexer.Object, NetworkConfigurationFor(AngorNetwork.Main()), NullLogger<DocumentProjectService>.Instance);

        var result = await service.LatestFromNostrAsync();

        result.IsSuccess.Should().BeTrue();
        result.Value.Should().BeEmpty();
        indexer.Verify(x => x.GetProjectByIdAsync(It.IsAny<string>()), Times.Never);
    }

    // Regression: mainnet and Angornet projects share relay.angor.io / relay2.angor.io and the newest events are
    // frequently all Angornet. Validating those against the mainnet indexer always fails, which used to leave
    // mainnet users with an empty Find Projects page. Other-network events must be dropped before validation.
    [Fact]
    public async Task Discovery_OnMainnet_IgnoresAngornetEventsBeforeIndexerValidation()
    {
        // Arrange
        var relay = new Mock<IRelayService>();
        var requestedLimit = 0;
        relay.Setup(x => x.LookupLatestProjects<ProjectInfo>(
                It.IsAny<Action<EventInfo<ProjectInfo>>>(), It.IsAny<Action>(), It.IsAny<int>()))
            .Callback<Action<EventInfo<ProjectInfo>>, Action, int>((next, complete, limit) =>
            {
                requestedLimit = limit;
                next(new EventInfo<ProjectInfo>("event-test-1", new ProjectInfo { ProjectIdentifier = "test-1", NetworkName = "Angornet" }));
                next(new EventInfo<ProjectInfo>("event-legacy", new ProjectInfo { ProjectIdentifier = "legacy-testnet" })); // no NetworkName
                next(new EventInfo<ProjectInfo>("event-main", new ProjectInfo { ProjectIdentifier = "main", NetworkName = "Main" }));
                complete();
            });

        var indexer = new Mock<IAngorIndexerService>();
        indexer.Setup(x => x.GetProjectByIdAsync("main"))
            .ReturnsAsync(new ProjectIndexerData { ProjectIdentifier = "main", NostrEventId = "event-main" });

        var collection = new Mock<IGenericDocumentCollection<Project>>();
        collection.Setup(x => x.FindByIdsAsync(It.IsAny<IEnumerable<string>>()))
            .ReturnsAsync(Result.Success<IEnumerable<Project>>(new[] { new Project { Id = new ProjectId("main") } }));

        var service = new DocumentProjectService(collection.Object, relay.Object, indexer.Object,
            NetworkConfigurationFor(AngorNetwork.Main()), NullLogger<DocumentProjectService>.Instance);

        // Act
        var result = await service.LatestFromNostrAsync();

        // Assert
        result.IsSuccess.Should().BeTrue();
        result.Value.Select(p => p.Id.Value).Should().BeEquivalentTo("main");
        requestedLimit.Should().BeGreaterThan(30, "a 30-event window on the shared relays is often 100% Angornet");
        indexer.Verify(x => x.GetProjectByIdAsync("main"), Times.Once);
        indexer.Verify(x => x.GetProjectByIdAsync("test-1"), Times.Never);
        indexer.Verify(x => x.GetProjectByIdAsync("legacy-testnet"), Times.Never);
    }
}

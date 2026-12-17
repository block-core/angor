using Angor.Data.Documents.Interfaces;
using Angor.Sdk.Funding.Projects.Domain;
using Angor.Sdk.Funding.Shared;
using Angor.Sdk.Funding.Projects.Operations;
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
        result.IsFailure.Should().BeTrue();
        result.Error.Should().Contain("on-chain"); // Discovery succeeded; the fake project has no transaction.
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
    public async Task Discovery_WhenEveryProjectValidationFails_ReturnsNoValidProjectsFailure()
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
        result.Error.Should().Contain("No valid on-chain projects");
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
        // Legacy events without NetworkName exist on both networks; the indexer decides (here: not on mainnet).
        indexer.Verify(x => x.GetProjectByIdAsync("legacy-testnet"), Times.Once);
    }

    // Regression: six mainnet projects were created before NetworkName existed. The handler treated an empty
    // name as testnet and hid them on mainnet even though the mainnet indexer had validated them on-chain.
    [Fact]
    public void IsMatchingNetwork_WhenProjectHasNoNetworkName_MatchesEveryNetwork()
    {
        LatestProjects.IsMatchingNetwork(null!, "Main").Should().BeTrue();
        LatestProjects.IsMatchingNetwork("", "Angornet").Should().BeTrue();
        LatestProjects.IsMatchingNetwork("Angornet", "Main").Should().BeFalse();
        LatestProjects.IsMatchingNetwork("main", "Main").Should().BeTrue();
    }

    // Regression: the shared relays hold dozens of duplicate 3030 events per project, so a page of events held
    // only 3 distinct mainnet projects while the indexer listed 39. Discovery tops the page up from the indexer.
    [Fact]
    public async Task Discovery_WhenRelaysYieldLessThanAPage_TopsUpFromIndexerListWithoutDuplicates()
    {
        // Arrange
        var relay = new Mock<IRelayService>();
        relay.Setup(x => x.LookupLatestProjects<ProjectInfo>(
                It.IsAny<Action<EventInfo<ProjectInfo>>>(), It.IsAny<Action>(), It.IsAny<int>()))
            .Callback<Action<EventInfo<ProjectInfo>>, Action, int>((next, complete, _) =>
            {
                next(new EventInfo<ProjectInfo>("event-a", new ProjectInfo { ProjectIdentifier = "a", NetworkName = "Main" }));
                complete();
            });

        var indexer = new Mock<IAngorIndexerService>();
        indexer.Setup(x => x.GetProjectByIdAsync("a"))
            .ReturnsAsync(new ProjectIndexerData { ProjectIdentifier = "a", NostrEventId = "event-a" });
        indexer.Setup(x => x.GetProjectsAsync(null, It.IsAny<int>()))
            .ReturnsAsync(new List<ProjectIndexerData>
            {
                new() { ProjectIdentifier = "a" }, // already discovered via relays — must not be requested twice
                new() { ProjectIdentifier = "b" },
                new() { ProjectIdentifier = "c" },
            });

        IEnumerable<string>? requestedIds = null;
        var collection = new Mock<IGenericDocumentCollection<Project>>();
        collection.Setup(x => x.FindByIdsAsync(It.IsAny<IEnumerable<string>>()))
            .Callback<IEnumerable<string>>(ids => requestedIds = ids.ToList())
            .ReturnsAsync((IEnumerable<string> ids) =>
                Result.Success(ids.Select(id => new Project { Id = new ProjectId(id) })));

        var service = new DocumentProjectService(collection.Object, relay.Object, indexer.Object,
            NetworkConfigurationFor(AngorNetwork.Main()), NullLogger<DocumentProjectService>.Instance);

        // Act
        var result = await service.LatestFromNostrAsync();

        // Assert
        result.IsSuccess.Should().BeTrue();
        requestedIds.Should().BeEquivalentTo("a", "b", "c");
        result.Value.Select(p => p.Id.Value).Should().BeEquivalentTo("a", "b", "c");
    }

    [Fact]
    public async Task Discovery_WhenIndexerListIsUnavailable_StillReturnsRelayProjects()
    {
        // Arrange
        var relay = new Mock<IRelayService>();
        relay.Setup(x => x.LookupLatestProjects<ProjectInfo>(
                It.IsAny<Action<EventInfo<ProjectInfo>>>(), It.IsAny<Action>(), It.IsAny<int>()))
            .Callback<Action<EventInfo<ProjectInfo>>, Action, int>((next, complete, _) =>
            {
                next(new EventInfo<ProjectInfo>("event-a", new ProjectInfo { ProjectIdentifier = "a", NetworkName = "Main" }));
                complete();
            });
        var indexer = new Mock<IAngorIndexerService>();
        indexer.Setup(x => x.GetProjectByIdAsync("a"))
            .ReturnsAsync(new ProjectIndexerData { ProjectIdentifier = "a", NostrEventId = "event-a" });
        indexer.Setup(x => x.GetProjectsAsync(null, It.IsAny<int>())).ThrowsAsync(new HttpRequestException("offline"));
        var collection = new Mock<IGenericDocumentCollection<Project>>();
        collection.Setup(x => x.FindByIdsAsync(It.IsAny<IEnumerable<string>>()))
            .ReturnsAsync(Result.Success<IEnumerable<Project>>(new[] { new Project { Id = new ProjectId("a") } }));
        var service = new DocumentProjectService(collection.Object, relay.Object, indexer.Object,
            NetworkConfigurationFor(AngorNetwork.Main()), NullLogger<DocumentProjectService>.Instance);

        // Act
        var result = await service.LatestFromNostrAsync();

        // Assert
        result.IsSuccess.Should().BeTrue();
        result.Value.Select(p => p.Id.Value).Should().BeEquivalentTo("a");
    }

    // Regression (seen on a Pixel 9a, warm start): the indexer list adds projects whose kind-3030 event no longer
    // exists on any relay. The relay lookup for them returned nothing and the whole read failed, so the UI showed
    // "Couldn't refresh projects" above 12 perfectly good cached projects.
    [Fact]
    public async Task Discovery_WhenToppedUpProjectsHaveNoRelayEvent_StillReturnsCachedProjects()
    {
        // Arrange
        var relay = new Mock<IRelayService>();
        relay.Setup(x => x.LookupLatestProjects<ProjectInfo>(
                It.IsAny<Action<EventInfo<ProjectInfo>>>(), It.IsAny<Action>(), It.IsAny<int>()))
            .Callback<Action<EventInfo<ProjectInfo>>, Action, int>((next, complete, _) =>
            {
                next(new EventInfo<ProjectInfo>("event-cached", new ProjectInfo { ProjectIdentifier = "cached", NetworkName = "Main" }));
                complete();
            });
        relay.Setup(x => x.LookupProjectsInfoByEventIds<ProjectInfo>(
                It.IsAny<Action<ProjectInfo>>(), It.IsAny<Action>(), It.IsAny<string[]>()))
            .Callback<Action<ProjectInfo>, Action, string[]>((_, complete, _) => complete()); // relays have nothing

        var indexer = new Mock<IAngorIndexerService>();
        indexer.Setup(x => x.GetProjectByIdAsync("cached"))
            .ReturnsAsync(new ProjectIndexerData { ProjectIdentifier = "cached", NostrEventId = "event-cached" });
        indexer.Setup(x => x.GetProjectByIdAsync("lost"))
            .ReturnsAsync(new ProjectIndexerData { ProjectIdentifier = "lost", NostrEventId = "event-lost", FounderKey = "f" });
        indexer.Setup(x => x.GetProjectsAsync(null, It.IsAny<int>()))
            .ReturnsAsync(new List<ProjectIndexerData> { new() { ProjectIdentifier = "lost" } });

        var collection = new Mock<IGenericDocumentCollection<Project>>();
        collection.Setup(x => x.FindByIdsAsync(It.IsAny<IEnumerable<string>>()))
            .ReturnsAsync(Result.Success<IEnumerable<Project>>(new[] { new Project { Id = new ProjectId("cached") } }));

        var service = new DocumentProjectService(collection.Object, relay.Object, indexer.Object,
            NetworkConfigurationFor(AngorNetwork.Main()), NullLogger<DocumentProjectService>.Instance);

        // Act
        var result = await service.LatestFromNostrAsync();

        // Assert
        result.IsSuccess.Should().BeTrue("cached projects must be returned even when the new ones cannot be resolved");
        result.Value.Select(p => p.Id.Value).Should().BeEquivalentTo("cached");
    }

    // Regression: the Angornet indexer intermittently returns HTTP 500 for a burst of lookups (13 of 30 in one
    // measured load). Each failure used to drop the project from Find Projects for the whole session.
    [Fact]
    public async Task Discovery_WhenIndexerLookupFailsOnce_RetriesAndKeepsTheProject()
    {
        // Arrange
        var relay = new Mock<IRelayService>();
        relay.Setup(x => x.LookupLatestProjects<ProjectInfo>(
                It.IsAny<Action<EventInfo<ProjectInfo>>>(), It.IsAny<Action>(), It.IsAny<int>()))
            .Callback<Action<EventInfo<ProjectInfo>>, Action, int>((next, complete, _) =>
            {
                next(new EventInfo<ProjectInfo>("event-a", new ProjectInfo { ProjectIdentifier = "a", NetworkName = "Angornet" }));
                complete();
            });
        var indexer = new Mock<IAngorIndexerService>();
        indexer.SetupSequence(x => x.GetProjectByIdAsync("a"))
            .ThrowsAsync(new HttpRequestException("500 (Internal Server Error)"))
            .ReturnsAsync(new ProjectIndexerData { ProjectIdentifier = "a", NostrEventId = "event-a" });
        var collection = new Mock<IGenericDocumentCollection<Project>>();
        collection.Setup(x => x.FindByIdsAsync(It.IsAny<IEnumerable<string>>()))
            .ReturnsAsync(Result.Success<IEnumerable<Project>>(new[] { new Project { Id = new ProjectId("a") } }));
        var service = new DocumentProjectService(collection.Object, relay.Object, indexer.Object,
            AngornetConfiguration(), NullLogger<DocumentProjectService>.Instance);

        // Act
        var result = await service.LatestFromNostrAsync();

        // Assert
        result.IsSuccess.Should().BeTrue();
        result.Value.Select(p => p.Id.Value).Should().BeEquivalentTo("a");
        indexer.Verify(x => x.GetProjectByIdAsync("a"), Times.Exactly(2));
    }

    [Fact]
    public async Task Discovery_WhenIndexerLookupKeepsFailing_SkipsTheProjectAfterOneRetry()
    {
        // Arrange
        var relay = new Mock<IRelayService>();
        relay.Setup(x => x.LookupLatestProjects<ProjectInfo>(
                It.IsAny<Action<EventInfo<ProjectInfo>>>(), It.IsAny<Action>(), It.IsAny<int>()))
            .Callback<Action<EventInfo<ProjectInfo>>, Action, int>((next, complete, _) =>
            {
                next(new EventInfo<ProjectInfo>("event-a", new ProjectInfo { ProjectIdentifier = "a", NetworkName = "Angornet" }));
                complete();
            });
        var indexer = new Mock<IAngorIndexerService>();
        indexer.Setup(x => x.GetProjectByIdAsync("a")).ThrowsAsync(new HttpRequestException("500 (Internal Server Error)"));
        var service = new DocumentProjectService(Mock.Of<IGenericDocumentCollection<Project>>(), relay.Object,
            indexer.Object, AngornetConfiguration(), NullLogger<DocumentProjectService>.Instance);

        // Act
        var result = await service.LatestFromNostrAsync();

        // Assert
        result.IsFailure.Should().BeTrue();
        indexer.Verify(x => x.GetProjectByIdAsync("a"), Times.Exactly(2));
    }

    // Regression: validation fetched each project from the indexer, then GetAllAsync fetched every uncached one
    // again (60 requests for a 30-project cold start). The validated data is now reused.
    [Fact]
    public async Task Discovery_WhenProjectIsNotCached_LooksItUpOnTheIndexerOnlyOnce()
    {
        // Arrange
        var relay = new Mock<IRelayService>();
        relay.Setup(x => x.LookupLatestProjects<ProjectInfo>(
                It.IsAny<Action<EventInfo<ProjectInfo>>>(), It.IsAny<Action>(), It.IsAny<int>()))
            .Callback<Action<EventInfo<ProjectInfo>>, Action, int>((next, complete, _) =>
            {
                next(new EventInfo<ProjectInfo>("event-a", new ProjectInfo { ProjectIdentifier = "a", NetworkName = "Angornet" }));
                complete();
            });
        // The uncached path continues into relay lookups for project info; completing with nothing ends the flow.
        relay.Setup(x => x.LookupProjectsInfoByEventIds<ProjectInfo>(
                It.IsAny<Action<ProjectInfo>>(), It.IsAny<Action>(), It.IsAny<string[]>()))
            .Callback<Action<ProjectInfo>, Action, string[]>((_, complete, _) => complete());
        var indexer = new Mock<IAngorIndexerService>();
        indexer.Setup(x => x.GetProjectByIdAsync("a"))
            .ReturnsAsync(new ProjectIndexerData { ProjectIdentifier = "a", NostrEventId = "event-a", FounderKey = "f" });
        var collection = new Mock<IGenericDocumentCollection<Project>>();
        collection.Setup(x => x.FindByIdsAsync(It.IsAny<IEnumerable<string>>()))
            .ReturnsAsync(Result.Success(Enumerable.Empty<Project>())); // nothing cached
        var service = new DocumentProjectService(collection.Object, relay.Object, indexer.Object,
            AngornetConfiguration(), NullLogger<DocumentProjectService>.Instance);

        // Act
        await service.LatestFromNostrAsync();

        // Assert
        indexer.Verify(x => x.GetProjectByIdAsync("a"), Times.Once);
        relay.Verify(x => x.LookupProjectsInfoByEventIds<ProjectInfo>(It.IsAny<Action<ProjectInfo>>(), It.IsAny<Action>(),
            It.Is<string[]>(ids => ids.SequenceEqual(new[] { "event-a" }))), Times.Once);
    }
}

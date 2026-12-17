using System.Reactive.Disposables;
using System.Reactive.Linq;
using Angor.Sdk.Funding.Projects;
using Angor.Sdk.Funding.Projects.Domain;
using Angor.Sdk.Funding.Shared;
using Angor.Data.Documents.Interfaces;
using Angor.Shared.Models;
using Angor.Shared.Services;
using CSharpFunctionalExtensions;
using Microsoft.Extensions.Logging;
using Stage = Angor.Sdk.Funding.Projects.Domain.Stage;

namespace Angor.Sdk.Funding.Services;

public class DocumentProjectService(
  IGenericDocumentCollection<Project> collection,
    IRelayService relayService,
    IAngorIndexerService angorIndexerService,
    ILogger<DocumentProjectService> logger) : IProjectService
{
    /// <summary>How long cached Nostr profile metadata is considered fresh.
    /// Stale entries are served immediately and revalidated in the background
    /// (stale-while-revalidate), so founder profile updates propagate without
    /// re-querying relays on every read.</summary>
    private static readonly TimeSpan MetadataTtl = TimeSpan.FromHours(1);

    /// <summary>Project ids with an in-flight background metadata revalidation.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> RevalidationsInFlight = new();

    public Task<Result<Project>> GetAsync(ProjectId id)
    {
        return TryGetAsync(id).Bind(maybe => maybe.ToResult($"Project with id {id} not found"));
    }

    public Task<Result<Maybe<Project>>> TryGetAsync(ProjectId id)
    {
        return GetAllAsync(id).Map(x => x.TryFirst());
    }

    public async Task<Result<IEnumerable<Project>>> GetAllAsync(params ProjectId[] ids)
    {
        if (ids == null || ids.Length == 0)
            return Result.Failure<IEnumerable<Project>>("ProjectId cannot be null");

        try
        {
            var stringIds = ids.Select(id => id.Value).ToArray();

            var projectResult = await collection.FindByIdsAsync(stringIds);

            List<Project> localLookup;
            if (projectResult.IsFailure)
            {
                logger.LogWarning("Failed to read projects from local cache: {Error}. Treating as empty cache.", projectResult.Error);
                localLookup = [];
            }
            else
            {
                localLookup = projectResult.Value.ToList();
            }

            // Stale-while-revalidate: cached docs are returned immediately below, but any
            // whose profile metadata is older than the TTL get refreshed in the background
            // so banner/avatar/name changes eventually propagate to every reader.
            RevalidateStaleMetadata(localLookup);

            if (ids.Length == localLookup.Count)
                return Result.Success(localLookup.OrderByDescending(p => p.StartingDate).AsEnumerable()); //all ids are in the local database, return them

            var tasks = stringIds
                   .Except(localLookup.Select(p => p.Id.Value)) //ids that are not in the local database
                   .Select(id => Result.Try(() => angorIndexerService.GetProjectByIdAsync(id)));

            var results = await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(10));

            var indexerResults = results //TODO log the failures, we don't need an all or nothing approach here
                 .Where(r => r is { IsSuccess: true, Value: not null })
                 .Select(r => r.Value!)
                 .ToList();

            if (indexerResults.Count == 0)
                return Result.Success(localLookup.OrderByDescending(p => p.StartingDate).AsEnumerable());

            var nostrEventIds = indexerResults.Select(r => r!.NostrEventId).ToArray();
            var projectInfo = await ProjectInfos(nostrEventIds);
            if (projectInfo.IsFailure || !projectInfo.Value.Any())
                return Result.Failure<IEnumerable<Project>>("Project info not found in relay");

            var metadataResult = await ProjectMetadatas(projectInfo.Value.Select(p => p.NostrPubKey).ToArray());
            if (metadataResult.IsFailure || !metadataResult.Value.Any())
                return Result.Failure<IEnumerable<Project>>("Project metadata not found in relay");

            var lookupList = indexerResults.Select(data =>
                     {
                         var info = projectInfo.Value.FirstOrDefault(i => i.FounderKey == data.FounderKey);
                         if (info is null)
                             return null;
                         var metadata = metadataResult.Value.FirstOrDefault(m => m.Npub == info.NostrPubKey)?.NostrMetadata;
                         if (metadata is null)
                             return null;

                         return new Project
                         {
                             Id = new ProjectId(info.ProjectIdentifier),
                             FounderKey = info.FounderKey,
                             ExpiryDate = info.ExpiryDate,
                             FounderRecoveryKey = info.FounderRecoveryKey,
                             NostrPubKey = info.NostrPubKey,
                             PenaltyDuration = TimeSpan.FromDays(info.PenaltyDays),
                             PenaltyThreshold = info.PenaltyThreshold,
                             TargetAmount = info.TargetAmount,
                             Stages = info.Stages.Select((stage, i) => new Stage
                             {
                                 Index = i,
                                 ReleaseDate = stage.ReleaseDate,
                                 // AmountToRelease is 0-100 percentage; RatioOfTotal is 0-1 ratio
                                 RatioOfTotal = stage.AmountToRelease / 100m
                             }),
                             StartingDate = info.StartDate,
                             EndDate = info.EndDate,
                             Banner = TryGetUri(metadata.Banner),
                             InformationUri = TryGetUri(metadata.Website),
                             Picture = TryGetUri(metadata.Picture),
                             Name = metadata.Name,
                             ShortDescription = metadata.About,
                             MetadataFetchedAt = DateTime.UtcNow,

                              // New properties from ProjectInfo
                              Version = info.Version,
                              ProjectType = info.ProjectType,
                              DynamicStagePatterns = info.DynamicStagePatterns ?? new List<DynamicStagePattern>(),
                              NetworkName = info.NetworkName
                         };
                     });

            var response = lookupList.Where(p => p != null).Select(p => p!).OrderByDescending(p => p.StartingDate).ToList();

            if (!response.Any())
                return Result.Failure<IEnumerable<Project>>("No projects found");

            foreach (var project in response)
            {
                var upsertResult = await collection.UpsertAsync(p => p.Id.Value, project);
                if (upsertResult.IsFailure)
                    logger.LogWarning("Failed to cache project {ProjectId}: {Error}", project.Id.Value, upsertResult.Error);
            }

            return Result.Success(response.Concat(localLookup).OrderByDescending(p => p.StartingDate).AsEnumerable());
        }
        catch (Exception ex)
        {
            return Result.Failure<IEnumerable<Project>>(ex.Message);
        }
    }

    /// <summary>
    /// Refresh a project's cached profile metadata from relays in the background.
    /// Skips the refresh when the cached metadata is younger than <see cref="MetadataTtl"/>
    /// unless <paramref name="force"/> is set (e.g. the founder just published a profile
    /// update). Runs for any user landing on a project page, so profile changes
    /// propagate to everyone — not just the founder who made them.
    /// </summary>
    public async Task<Result> RevalidateAsync(ProjectId id, bool force = false)
    {
        var cachedResult = await collection.FindByIdsAsync(new[] { id.Value });
        if (cachedResult.IsFailure)
            return Result.Failure(cachedResult.Error);

        var project = cachedResult.Value.FirstOrDefault();
        if (project == null || string.IsNullOrEmpty(project.NostrPubKey))
            return Result.Success(); // nothing cached — the next read fetches fresh data anyway

        if (!force && DateTime.UtcNow - project.MetadataFetchedAt <= MetadataTtl)
            return Result.Success(); // still fresh — no relay round-trip needed

        if (!RevalidationsInFlight.TryAdd(project.Id.Value, 0))
            return Result.Success(); // a revalidation for this project is already running

        RefreshMetadataInBackground([project]);
        return Result.Success();
    }

    /// <summary>
    /// Background revalidation for cached projects whose profile metadata is older
    /// than <see cref="MetadataTtl"/>. Fetches fresh kind-0 metadata from relays
    /// (using the cached NostrPubKey — no indexer round-trip needed) and upserts the
    /// profile fields. Fire-and-forget; failures only log.
    /// </summary>
    private void RevalidateStaleMetadata(List<Project> cached)
    {
        var now = DateTime.UtcNow;
        var stale = cached
            .Where(p => !string.IsNullOrEmpty(p.NostrPubKey))
            .Where(p => now - p.MetadataFetchedAt > MetadataTtl)
            .Where(p => RevalidationsInFlight.TryAdd(p.Id.Value, 0))
            .ToList();

        if (stale.Count == 0)
            return;

        RefreshMetadataInBackground(stale);
    }

    /// <summary>
    /// Fetch fresh kind-0 metadata from relays for the given cached projects and
    /// upsert the profile fields. Callers must have registered each project in
    /// <see cref="RevalidationsInFlight"/>; entries are released on completion.
    /// </summary>
    private void RefreshMetadataInBackground(List<Project> projects)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                var metadataResult = await ProjectMetadatas(projects.Select(p => p.NostrPubKey).Distinct().ToArray());
                if (metadataResult.IsFailure)
                {
                    logger.LogDebug("Metadata revalidation fetch failed: {Error}", metadataResult.Error);
                    return;
                }

                foreach (var project in projects)
                {
                    var metadata = metadataResult.Value
                        .FirstOrDefault(m => m.Npub == project.NostrPubKey)?.NostrMetadata;
                    if (metadata == null)
                        continue; // no profile event received — keep cached values, retry after TTL

                    project.Name = metadata.Name;
                    project.ShortDescription = metadata.About;
                    project.Picture = TryGetUri(metadata.Picture);
                    project.Banner = TryGetUri(metadata.Banner);
                    project.InformationUri = TryGetUri(metadata.Website);
                    project.MetadataFetchedAt = DateTime.UtcNow;

                    var upsert = await collection.UpsertAsync(p => p.Id.Value, project);
                    if (upsert.IsFailure)
                        logger.LogWarning("Failed to persist revalidated metadata for {ProjectId}: {Error}",
                            project.Id.Value, upsert.Error);
                }
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Background metadata revalidation failed");
            }
            finally
            {
                foreach (var project in projects)
                    RevalidationsInFlight.TryRemove(project.Id.Value, out _);
            }
        });
    }

    public async Task<Result<IEnumerable<Project>>> LatestAsync()
    {
        var top30 = await Result.Try(() => angorIndexerService.GetProjectsAsync(null, 30));

        if (top30.IsFailure)
            return Result.Failure<IEnumerable<Project>>("Failed to retrieve top 30 projects");

        var projectIds = top30.Value.Select(p => new ProjectId(p.ProjectIdentifier)).ToArray();
        return await GetAllAsync(projectIds);
    }

    /// <summary>Events requested from the relays per page while discovering projects.</summary>
    internal const int DiscoveryPageSize = 30;

    /// <summary>
    /// Upper bound on relay events scanned in one discovery run. Relays are shared between
    /// networks and anyone can publish kind-3030 events, so a burst of test-network or spam
    /// events can push the current network's real projects past the first page; we keep paging
    /// back in time until we have enough verified projects or hit this cap.
    /// </summary>
    internal const int DiscoveryMaxEvents = 200;

    public async Task<Result<IEnumerable<Project>>> LatestFromNostrAsync(string? currentNetworkName = null)
    {
        // Query Nostr relays for kind 3030 events, newest first. Each page is filtered to the
        // current network (no indexer call for other-network events) and then verified on-chain.
        // Events the indexer does not know are ignored rather than treated as an error: anyone can
        // publish kind 3030 events, so unverified events must never be able to break discovery.
        var verified = new List<ProjectId>();
        var seen = new HashSet<string>();
        var scanned = 0;
        var indexerCalls = 0;
        var indexerErrors = 0;
        DateTime? until = null;

        while (verified.Count < DiscoveryPageSize && scanned < DiscoveryMaxEvents)
        {
            var pageResult = await QueryLatestNostrProjectEventsAsync(DiscoveryPageSize, until);
            if (pageResult.IsFailure)
            {
                // Relays unreachable on the first page is a hard failure; on later pages we work with what we have.
                if (scanned == 0)
                    return Result.Failure<IEnumerable<Project>>(pageResult.Error);
                break;
            }

            var page = pageResult.Value
                .Where(p => p != null && !string.IsNullOrEmpty(p.Data?.ProjectIdentifier))
                .ToList();
            if (page.Count == 0)
                break;

            scanned += page.Count;

            var candidates = page
                .Where(e => currentNetworkName == null ||
                            ProjectNetworkFilter.IsMatchingNetwork(e.Data.NetworkName, currentNetworkName))
                .Where(e => seen.Add(e.Data.ProjectIdentifier))
                .ToList();

            var validationTasks = candidates.Select(async eventInfo =>
            {
                Interlocked.Increment(ref indexerCalls);
                try
                {
                    var indexerData = await angorIndexerService.GetProjectByIdAsync(eventInfo.Data.ProjectIdentifier);

                    if (indexerData == null || indexerData.NostrEventId != eventInfo.EventId)
                        return null; // Unknown to the indexer, or event id mismatch: ignore

                    return new ProjectId(eventInfo.Data.ProjectIdentifier);
                }
                catch
                {
                    Interlocked.Increment(ref indexerErrors);
                    return null;
                }
            });

            verified.AddRange((await Task.WhenAll(validationTasks)).Where(id => id != null)!);

            var oldest = page.Min(p => p.CreatedAt);
            if (oldest == null || oldest >= until)
                break; // cannot page further without a cursor

            until = oldest.Value.AddSeconds(-1);

            if (verified.Count < DiscoveryPageSize)
                logger.LogInformation(
                    "Discovery: {Verified} verified project(s) for network {Network} after scanning {Scanned} relay events; paging back before {Until:u}",
                    verified.Count, currentNetworkName, scanned, until);
        }

        if (scanned == 0)
            return Result.Failure<IEnumerable<Project>>("No projects found in Nostr relays");

        if (verified.Count == 0)
        {
            if (indexerCalls > 0 && indexerErrors == indexerCalls)
                return Result.Failure<IEnumerable<Project>>(ProjectDiscoveryErrors.IndexerUnavailable);

            logger.LogInformation("Discovery: no verified projects for network {Network} among the {Scanned} newest relay events",
                currentNetworkName, scanned);
            return Result.Success(Enumerable.Empty<Project>());
        }

        return await GetAllAsync(verified.ToArray());
    }

    private async Task<Result<IEnumerable<EventInfo<ProjectInfo>>>> QueryLatestNostrProjectEventsAsync(int limit, DateTime? until = null)
    {
        // A failed relay can complete the first subscription before the others finish connecting.
        // Retry once, silently, after allowing the remaining connections to settle.
        for (int attempt = 0; attempt < 2; attempt++)
        {
            var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var results = new System.Collections.Concurrent.ConcurrentDictionary<string, EventInfo<ProjectInfo>>();
            relayService.LookupLatestProjects<ProjectInfo>(eventInfo =>
            {
                if (!string.IsNullOrEmpty(eventInfo.Data.ProjectIdentifier))
                {
                    results.TryAdd(eventInfo.Data.ProjectIdentifier, eventInfo);
                }
            }, () => completed.TrySetResult(), limit, until);

            await Task.WhenAny(completed.Task, Task.Delay(TimeSpan.FromSeconds(10)));
            if (!results.IsEmpty)
            {
                return Result.Success<IEnumerable<EventInfo<ProjectInfo>>>(results.Values.ToArray());
            }
            // An empty page after EOSE means the relays simply have nothing older; don't treat it as an outage.
            if (until != null && completed.Task.IsCompleted)
            {
                return Result.Success(Enumerable.Empty<EventInfo<ProjectInfo>>());
            }
            if (attempt == 0)
            {
                await Task.Delay(TimeSpan.FromSeconds(2));
            }
        }

        return Result.Failure<IEnumerable<EventInfo<ProjectInfo>>>(ProjectDiscoveryErrors.RelaysUnavailable);
    }

    private Uri? TryGetUri(string uriString)
    {
        return Uri.TryCreate(uriString, UriKind.Absolute, out var uri) ? uri : null;
    }

    private async Task<Result<IEnumerable<ProjectInfo>>> ProjectInfos(IEnumerable<string> eventIds)
    {
        var expectedIds = eventIds.ToHashSet();
        var expectedCount = expectedIds.Count;

        var tcs = new TaskCompletionSource<List<ProjectInfo>>();
        var results = new List<ProjectInfo>();
        var receivedIds = new HashSet<string>();

        void OnNext(ProjectInfo info)
        {
            results.Add(info);

            // Track by ProjectIdentifier to deduplicate across relays
            if (info.ProjectIdentifier != null && receivedIds.Add(info.ProjectIdentifier))
            {
                // Complete early once we have info for all requested events
                if (receivedIds.Count >= expectedCount)
                {
                    tcs.TrySetResult(results);
                }
            }
        }

        void OnCompleted() => tcs.TrySetResult(results);

        relayService.LookupProjectsInfoByEventIds<ProjectInfo>(OnNext, OnCompleted, expectedIds.ToArray());

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        cts.Token.Register(() => tcs.TrySetResult(results));

        var completedResults = await tcs.Task;
        return Result.Success(completedResults.AsEnumerable());
    }

    private Task<Result<IEnumerable<ProjectMetadataWithNpub>>> ProjectMetadatas(IEnumerable<string> npubs)
    {
        var npubSet = npubs.Where(x => x != null).ToHashSet();
        var expectedCount = npubSet.Count;

        var projectMetadatas = Observable.Create<ProjectMetadataWithNpub>(observer =>
        {
            var received = new HashSet<string>();

            relayService.LookupNostrProfileForNPub(
                   (npub, nostrMetadata) =>
                   {
                       // Only emit distinct npubs (relays may send duplicates)
                       if (received.Add(npub))
                       {
                           observer.OnNext(new ProjectMetadataWithNpub(npub, nostrMetadata));

                           // Complete early once we have metadata for all requested npubs
                           if (received.Count >= expectedCount)
                           {
                               observer.OnCompleted();
                           }
                       }
                   },
                    observer.OnCompleted,
                    npubSet.ToArray());

            return Disposable.Empty;
        }).Timeout(TimeSpan.FromSeconds(30));

        return Result.Try(async () => await projectMetadatas.ToList()).Map(list => list.AsEnumerable());
    }

    private class ProjectMetadataWithNpub : ProjectMetadata
    {
        public string Npub { get; }
        public ProjectMetadata NostrMetadata { get; }
        public ProjectMetadataWithNpub(string npub, ProjectMetadata nostrMetadata)
        {
            Npub = npub;
            NostrMetadata = nostrMetadata;
        }
    }
}
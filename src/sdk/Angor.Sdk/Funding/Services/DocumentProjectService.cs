using System.Reactive.Disposables;
using System.Reactive.Linq;
using Angor.Sdk.Funding.Projects.Domain;
using Angor.Sdk.Funding.Projects.Operations;
using Angor.Sdk.Funding.Shared;
using Angor.Data.Documents.Interfaces;
using Angor.Shared;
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
    INetworkConfiguration networkConfiguration,
    ILogger<DocumentProjectService> logger) : IProjectService
{
    /// <summary>Number of projects shown on the Find Projects page.</summary>
    private const int DiscoveryPageSize = 30;

    /// <summary>
    /// How many kind-3030 events to request from relays. Mainnet and Angornet projects share the same relays
    /// and events carry no filterable network tag, so the newest <see cref="DiscoveryPageSize"/> events are
    /// often all from the other network. Fetch a wider window (measured: 200 events in ~0.3-0.6 s) and filter
    /// locally before the per-project indexer validation.
    /// </summary>
    private const int DiscoveryQueryLimit = 200;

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

    public Task<Result<IEnumerable<Project>>> GetAllAsync(params ProjectId[] ids) => GetAllAsync(ids, null);

    /// <summary>
    /// Fetch projects, reusing indexer data the caller already holds. Discovery validates every project against
    /// the indexer before calling this, and uncached projects used to be looked up a second time (60 indexer
    /// requests for a 30-project cold start).
    /// </summary>
    private async Task<Result<IEnumerable<Project>>> GetAllAsync(ProjectId[] ids,
        IReadOnlyDictionary<string, ProjectIndexerData>? prefetched)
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
                   .Select(id => prefetched != null && prefetched.TryGetValue(id, out var known)
                       ? Task.FromResult(Result.Success<ProjectIndexerData?>(known))
                       : Result.Try(() => GetProjectFromIndexerAsync(id)));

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
                return CachedOrFailure(localLookup, indexerResults.Count, "Project info not found in relay");

            var metadataResult = await ProjectMetadatas(projectInfo.Value.Select(p => p.NostrPubKey).ToArray());
            if (metadataResult.IsFailure || !metadataResult.Value.Any())
                return CachedOrFailure(localLookup, indexerResults.Count, "Project metadata not found in relay");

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
                return CachedOrFailure(localLookup, indexerResults.Count, "No projects found");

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
    /// Uncached projects whose relay data is missing must not fail the whole read: 27 of 39 mainnet projects
    /// have no kind-3030 event left on any relay (2026-12-17), and on a warm start that turned a list of 12
    /// perfectly good cached projects into a "Couldn't refresh projects" error (seen on a Pixel 9a).
    /// </summary>
    private Result<IEnumerable<Project>> CachedOrFailure(List<Project> cached, int unresolvedCount, string error)
    {
        if (cached.Count == 0)
            return Result.Failure<IEnumerable<Project>>(error);

        logger.LogWarning("{Error}: {Unresolved} uncached project(s) skipped, returning {Cached} cached project(s)",
            error, unresolvedCount, cached.Count);
        return Result.Success(cached.OrderByDescending(p => p.StartingDate).AsEnumerable());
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

    public async Task<Result<IEnumerable<Project>>> LatestFromNostrAsync()
    {
        // Step 1: Query Nostr relays for the latest kind 3030 events (wide window, see DiscoveryQueryLimit)
        var nostrProjectsResult = await QueryLatestNostrProjectEventsAsync(DiscoveryQueryLimit);
        if (nostrProjectsResult.IsFailure)
            return Result.Failure<IEnumerable<Project>>(nostrProjectsResult.Error);

        var allEvents = nostrProjectsResult.Value.ToList();
        if (!allEvents.Any())
            return Result.Failure<IEnumerable<Project>>("No projects found in Nostr relays");

        // Step 1b: Keep only this network's projects, newest first, one page. Validating other-network
        // projects against this network's indexer always fails and used to drop every mainnet project
        // whenever the newest events on the shared relays were all Angornet.
        var currentNetworkName = networkConfiguration.GetNetwork().Name;
        var nostrProjects = allEvents
            .Where(p => p != null && !string.IsNullOrEmpty(p.Data?.ProjectIdentifier))
            .Where(p => LatestProjects.IsMatchingNetwork(p.Data.NetworkName, currentNetworkName))
            .OrderByDescending(p => p.Data.StartDate)
            .Take(DiscoveryPageSize)
            .ToList();

        if (!nostrProjects.Any())
        {
            logger.LogWarning("Relays returned {Count} project events but none for network {Network}",
                allEvents.Count, currentNetworkName);
            return Result.Failure<IEnumerable<Project>>("No projects found in Nostr relays");
        }

        // Step 2: Validate each project exists on-chain in parallel
        var validationTasks = nostrProjects
            .Select(async eventInfo =>
            {
                try
                {
                    var indexerData = await GetProjectFromIndexerAsync(eventInfo.Data.ProjectIdentifier);

                    if (indexerData == null)
                        return null; // Not on-chain for this network (already logged by the indexer service)

                    if (indexerData.NostrEventId != eventInfo.EventId)
                    {
                        logger.LogDebug("Discovery: skipping {ProjectId}; relay event {RelayEvent} is not the anchored event {Anchored}",
                            eventInfo.Data.ProjectIdentifier, eventInfo.EventId, indexerData.NostrEventId);
                        return null;
                    }

                    return indexerData;
                }
                catch (Exception ex)
                {
                    // Skip projects that fail validation, but say so — silent drops made missing projects undiagnosable.
                    logger.LogWarning(ex, "Discovery: on-chain validation failed for {ProjectId}", eventInfo.Data.ProjectIdentifier);
                    return null;
                }
            });

        var results = await Task.WhenAll(validationTasks);
        var validated = results.Where(d => d != null).Select(d => d!).ToList();
        var validatedProjectIds = validated.Select(d => new ProjectId(d.ProjectIdentifier)).ToList();
        var prefetched = validated.ToDictionary(d => d.ProjectIdentifier);

        // Step 2b: The shared relays hold many duplicate 3030 events per project, so a page of events can
        // contain only a handful of distinct projects (mainnet, 2026-12-17: 3 distinct in 200 events while the
        // indexer listed 39). Top the page up from the indexer's own network-scoped list; the full project
        // data still comes from the relays via GetAllAsync, exactly as for Nostr-discovered projects.
        if (validatedProjectIds.Count < DiscoveryPageSize)
        {
            var known = validatedProjectIds.Select(id => id.Value).ToHashSet();
            var indexerList = await Result.Try(() => angorIndexerService.GetProjectsAsync(null, DiscoveryPageSize));
            if (indexerList.IsSuccess)
            {
                var topUp = (indexerList.Value ?? [])
                    .Where(p => !string.IsNullOrEmpty(p.ProjectIdentifier) && known.Add(p.ProjectIdentifier))
                    .Take(DiscoveryPageSize - validatedProjectIds.Count)
                    .Select(p => new ProjectId(p.ProjectIdentifier))
                    .ToList();
                if (topUp.Count > 0)
                    logger.LogInformation("Discovery: {Nostr} projects from relays, {TopUp} added from indexer list",
                        validatedProjectIds.Count, topUp.Count);
                validatedProjectIds.AddRange(topUp);
            }
            else
            {
                logger.LogWarning("Discovery: indexer project list unavailable: {Error}", indexerList.Error);
            }
        }

        if (!validatedProjectIds.Any())
            return Result.Failure<IEnumerable<Project>>("No valid on-chain projects found from Nostr events");

        // Step 3: Fetch full project data with caching, reusing the indexer data validation already fetched
        return await GetAllAsync(validatedProjectIds.ToArray(), prefetched);
    }

    private async Task<Result<IEnumerable<EventInfo<ProjectInfo>>>> QueryLatestNostrProjectEventsAsync(int limit)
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
            }, () => completed.TrySetResult(), limit);

            await Task.WhenAny(completed.Task, Task.Delay(TimeSpan.FromSeconds(10)));
            if (!results.IsEmpty)
            {
                return Result.Success<IEnumerable<EventInfo<ProjectInfo>>>(results.Values.ToArray());
            }
            if (attempt == 0)
            {
                await Task.Delay(TimeSpan.FromSeconds(2));
            }
        }

        return Result.Failure<IEnumerable<EventInfo<ProjectInfo>>>(
            "Project discovery is unavailable. Please try again shortly.");
    }

    /// <summary>Pause before the single retry of a failed indexer lookup.</summary>
    private static readonly TimeSpan IndexerRetryDelay = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// Indexer lookup with one retry. The Angornet indexer intermittently answers HTTP 500 for a burst of
    /// requests (measured 2026-12-17: 13 of 30 project lookups in one load, all fine 500 ms later); without a
    /// retry each such project silently vanished from Find Projects for that session.
    /// </summary>
    private async Task<ProjectIndexerData?> GetProjectFromIndexerAsync(string projectId)
    {
        try
        {
            return await angorIndexerService.GetProjectByIdAsync(projectId);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            logger.LogInformation("Indexer lookup for {ProjectId} failed ({Reason}); retrying once", projectId, ex.Message);
            await Task.Delay(IndexerRetryDelay);
            return await angorIndexerService.GetProjectByIdAsync(projectId);
        }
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
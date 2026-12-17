using Angor.Shared.Models;
using Nostr.Client.Messages;
using Nostr.Client.Messages.Metadata;
using Nostr.Client.Responses;

namespace Angor.Shared.Services;

public interface IRelayService
{
    void LookupNostrProfileForNPub(Action<string, ProjectMetadata> onResponse, Action onEndOfStream, params string[] npub);
    Task<string> AddProjectAsync(ProjectInfo project, string nsec,Action<NostrOkResponse> action);
    Task<string> CreateNostrProfileAsync(NostrMetadata metadata, string nsec, Action<NostrOkResponse> action);
    Task<string> DeleteProjectAsync(string eventId, string hexPrivateKey);
    void LookupProjectsInfoByEventIds<T>(Action<T> responseDataAction, Action? OnEndOfStreamAction, params string[] nostrEventIds);
    void RequestProjectCreateEventsByPubKey(Action<NostrEvent> onResponseAction, Action? onEoseAction,params string[] nostrPubKeys);

    Task LookupSignaturesDirectMessagesForPubKeyAsync(string nostrPubKey, DateTime? since, int? limit, Action<NostrEvent> onResponseAction);
    
    void LookupDirectMessagesForPubKey(string nostrPubKey, DateTime? since, int? limit,
        Func<NostrEvent, Task> onResponseAction, string[]? sendersPubkey = null, bool keepActive = false,
        Action? onEndOfStreamAction = null);
    
    string SendDirectMessagesForPubKeyAsync(string senderNosterPrivateKey, string nostrPubKey, string encryptedMessage,
        Action<NostrOkResponse> onResponseAction);
    
    void DisconnectSubscription(string subscription);

    string PublishNip65List(string hexPrivateKey, Action<NostrOkResponse> action);
    
    void LookupRelayListForNPubs(Action<string, List<NostrEventTag>> onResponse, Action onEndOfStream, params string[] npubs);
    
    /// <summary>
    /// Requests the latest kind-3030 project events from the relays.
    /// Pass <paramref name="until"/> (the created_at of the oldest event already seen) to page further back in history.
    /// </summary>
    void LookupLatestProjects<T>(Action<EventInfo<T>> onResponseAction, Action? onEndOfStreamAction, int limit, DateTime? until = null);

    /// <summary>Fetches the kind-0 profile metadata for a given hex public key. Returns null if not found.</summary>
    Task<ProjectMetadata?> FetchProfileMetadataAsync(string nostrPubKeyHex);

    /// <summary>Fetches the content of a kind-30078 (ApplicationSpecificData) event with the given d-tag for a given author.</summary>
    Task<string?> FetchAppSpecificDataAsync(string nostrPubKeyHex, string dTag);

    /// <summary>Publishes a kind-30078 (ApplicationSpecificData) event with the given d-tag and content.</summary>
    Task<string> PublishAppSpecificDataAsync(string dTag, string content, string hexPrivateKey, Action<NostrOkResponse> action);
}
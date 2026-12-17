namespace Angor.Shared.Models;

/// <summary>
/// Wrapper class that contains event metadata along with the deserialized content.
/// </summary>
/// <typeparam name="T">The type of the deserialized event content.</typeparam>
public class EventInfo<T>
{
    /// <summary>
    /// The unique identifier of the Nostr event.
    /// </summary>
    public string EventId { get; }

    /// <summary>
    /// The deserialized content of the event.
    /// </summary>
    public T Data { get; }

    /// <summary>
    /// The event's created_at timestamp (UTC), when known. Used as a paging cursor.
    /// </summary>
    public DateTime? CreatedAt { get; }

    public EventInfo(string eventId, T data, DateTime? createdAt = null)
    {
        EventId = eventId;
        Data = data;
        CreatedAt = createdAt;
    }
}

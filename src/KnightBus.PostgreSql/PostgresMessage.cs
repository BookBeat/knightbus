using KnightBus.Messages;

namespace KnightBus.PostgreSql;

public class PostgresMessage<T>
    where T : class, IMessage
{
    public long Id { get; init; }
    public required T Message { get; init; }
    public int ReadCount { get; init; }
    public Dictionary<string, string> Properties { get; init; } = new();
    public DateTimeOffset Time { get; init; }

    /// <summary>
    /// The <c>knightbus.queues</c> row the message was delivered to, shared tables only
    /// </summary>
    internal int QueueId { get; init; }

    /// <summary>
    /// The client that fetched the message, when more than one layout is read
    /// </summary>
    internal IPostgresQueueClient<T>? Origin { get; set; }
}

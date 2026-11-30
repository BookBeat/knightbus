namespace KnightBus.PostgreSql;

/// <summary>
/// The queue or subscription is not registered in <c>knightbus.queues</c>. A receiver registers
/// it when it starts.
/// </summary>
public class PostgresQueueNotFoundException : Exception
{
    public PostgresQueueNotFoundException(string? topic, string name)
        : base(
            topic is null
                ? $"Postgres queue '{name}' does not exist, it is created when a receiver for it starts"
                : $"Postgres subscription '{name}' on topic '{topic}' does not exist, it is created when a receiver for it starts"
        )
    {
        Topic = topic;
        Name = name;
    }

    /// <summary>
    /// The topic of a subscription, null for a queue
    /// </summary>
    public string? Topic { get; }

    public string Name { get; }
}

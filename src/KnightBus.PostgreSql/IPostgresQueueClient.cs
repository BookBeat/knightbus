using KnightBus.Messages;

namespace KnightBus.PostgreSql;

/// <summary>
/// Receives and settles the messages of one queue or subscription
/// </summary>
public interface IPostgresQueueClient<T>
    where T : class, IMessage
{
    IAsyncEnumerable<PostgresMessage<T>> GetMessagesAsync(
        int count,
        TimeSpan visibilityTimeout,
        CancellationToken ct
    );

    Task CompleteAsync(PostgresMessage<T> message);

    Task AbandonByErrorAsync(PostgresMessage<T> message, Exception exception);

    Task SetVisibilityTimeoutAsync(
        PostgresMessage<T> message,
        TimeSpan timeout,
        CancellationToken ct
    );

    Task DeadLetterMessageAsync(PostgresMessage<T> message);

    IAsyncEnumerable<PostgresMessage<T>> PeekDeadLetterMessagesAsync(
        int count,
        CancellationToken ct
    );
}

using System.Runtime.CompilerServices;
using KnightBus.Messages;

namespace KnightBus.PostgreSql;

/// <summary>
/// Reads one queue or subscription from both layouts during
/// <see cref="PostgresStorageLayout.Migrating"/>, and settles each message where it was read from
/// </summary>
public class PostgresMigratingQueueClient<T> : IPostgresQueueClient<T>
    where T : class, IMessage
{
    private readonly IPostgresQueueClient<T> _tablePerQueue;
    private readonly IPostgresQueueClient<T> _sharedTables;
    private int _fetches;

    public PostgresMigratingQueueClient(
        IPostgresQueueClient<T> tablePerQueue,
        IPostgresQueueClient<T> sharedTables
    )
    {
        _tablePerQueue = tablePerQueue;
        _sharedTables = sharedTables;
    }

    public async IAsyncEnumerable<PostgresMessage<T>> GetMessagesAsync(
        int count,
        TimeSpan visibilityTimeout,
        [EnumeratorCancellation] CancellationToken ct
    )
    {
        //Take turns at being read first, so a backlog in one layout cannot starve the other
        var sharedFirst = Interlocked.Increment(ref _fetches) % 2 == 0;
        var first = sharedFirst ? _sharedTables : _tablePerQueue;
        var second = sharedFirst ? _tablePerQueue : _sharedTables;

        var messages = new List<PostgresMessage<T>>();
        Exception? deferred = null;
        foreach (var client in new[] { first, second })
        {
            if (messages.Count >= count)
                break;
            try
            {
                await foreach (
                    var message in client
                        .GetMessagesAsync(count - messages.Count, visibilityTimeout, ct)
                        .ConfigureAwait(false)
                )
                {
                    message.Origin = client;
                    messages.Add(message);
                }
            }
            catch (Exception e) when (deferred is null && e is not OperationCanceledException)
            {
                //Hand out what the other layout returned before reporting a missing queue,
                //those messages are locked and would otherwise wait out their visibility timeout
                deferred = e;
            }
        }

        foreach (var message in messages)
        {
            yield return message;
        }

        if (deferred is not null)
            throw deferred;
    }

    public Task CompleteAsync(PostgresMessage<T> message) =>
        OriginOf(message).CompleteAsync(message);

    public Task AbandonByErrorAsync(PostgresMessage<T> message, Exception exception) =>
        OriginOf(message).AbandonByErrorAsync(message, exception);

    public Task SetVisibilityTimeoutAsync(
        PostgresMessage<T> message,
        TimeSpan timeout,
        CancellationToken ct
    ) => OriginOf(message).SetVisibilityTimeoutAsync(message, timeout, ct);

    public Task DeadLetterMessageAsync(PostgresMessage<T> message) =>
        OriginOf(message).DeadLetterMessageAsync(message);

    public async IAsyncEnumerable<PostgresMessage<T>> PeekDeadLetterMessagesAsync(
        int count,
        [EnumeratorCancellation] CancellationToken ct
    )
    {
        var returned = 0;
        foreach (var client in new[] { _sharedTables, _tablePerQueue })
        {
            await foreach (
                var message in client
                    .PeekDeadLetterMessagesAsync(count - returned, ct)
                    .ConfigureAwait(false)
            )
            {
                message.Origin = client;
                returned++;
                yield return message;
            }

            if (returned >= count)
                yield break;
        }
    }

    private IPostgresQueueClient<T> OriginOf(PostgresMessage<T> message) =>
        message.Origin
        ?? throw new InvalidOperationException(
            $"Message {message.Id} was not read by this {nameof(PostgresMigratingQueueClient<T>)}"
        );
}

using System.Runtime.CompilerServices;
using KnightBus.Core;
using KnightBus.Messages;
using Npgsql;
using NpgsqlTypes;
using static KnightBus.PostgreSql.PostgresSharedTables;

namespace KnightBus.PostgreSql;

/// <summary>
/// Receives and settles the messages of one queue or subscription in
/// <see cref="PostgresStorageLayout.SharedTables"/>
/// </summary>
public class PostgresSharedTablesClient<T> : IPostgresQueueClient<T>
    where T : class, IMessage
{
    //The queue's kind, topic and name are bound to three consecutive parameters starting at first
    private static string QueueIdSql(int first) =>
        $"(SELECT id FROM {QueuesTable} WHERE kind = ${first} AND topic = ${first + 1} AND name = ${first + 2})";

    private readonly NpgsqlDataSource _npgsqlDataSource;
    private readonly IMessageSerializer _serializer;
    private readonly string _kind;
    private readonly string _topic;
    private readonly PostgresQueueName _name;

    protected PostgresSharedTablesClient(
        NpgsqlDataSource npgsqlDataSource,
        IMessageSerializer serializer,
        PostgresQueueName? topic,
        PostgresQueueName name
    )
    {
        _npgsqlDataSource = npgsqlDataSource;
        _serializer = serializer;
        _kind = topic is null ? QueueKind : SubscriptionKind;
        _topic = topic?.Value ?? NoTopic;
        _name = name;
    }

    private bool IsSubscription => _kind == SubscriptionKind;

    public async IAsyncEnumerable<PostgresMessage<T>> GetMessagesAsync(
        int count,
        TimeSpan visibilityTimeout,
        [EnumeratorCancellation] CancellationToken ct
    )
    {
        //Read the whole batch first, the pump hands messages out while it waits for free handlers
        //and must not hold a pooled connection the handlers need to complete them
        var messages = await FetchMessagesAsync(count, visibilityTimeout, ct).ConfigureAwait(false);
        foreach (var message in messages)
        {
            yield return message;
        }
    }

    private async Task<List<PostgresMessage<T>>> FetchMessagesAsync(
        int count,
        TimeSpan visibilityTimeout,
        CancellationToken ct
    )
    {
        await using var connection = await _npgsqlDataSource
            .OpenConnectionAsync(ct)
            .ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
            $"""
            WITH next AS (
                SELECT message_id, queue_id
                FROM {DeliveriesTable}
                WHERE queue_id = {QueueIdSql(3)}
                    AND dead_lettered_at IS NULL
                    AND visibility_timeout <= statement_timestamp()
                ORDER BY visibility_timeout, message_id
                LIMIT ($1)
                FOR UPDATE SKIP LOCKED
            )
            UPDATE {DeliveriesTable} d
            SET
                visibility_timeout = clock_timestamp() + ($2),
                read_count = d.read_count + 1
            FROM next
            JOIN {MessagesTable} m ON m.id = next.message_id
            WHERE d.message_id = next.message_id AND d.queue_id = next.queue_id
            RETURNING
                d.message_id,
                d.queue_id,
                d.read_count,
                m.enqueued_at,
                m.message,
                COALESCE(d.properties, m.properties) AS properties;
            """,
            connection
        );
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = count });
        command.Parameters.Add(new NpgsqlParameter<TimeSpan> { TypedValue = visibilityTimeout });
        AddQueueParameters(command.Parameters, _kind, _topic, _name.Value);
        await command.PrepareAsync(ct).ConfigureAwait(false);

        List<PostgresMessage<T>> messages;
        await using (var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            messages = await PostgresMessageReader
                .ReadAllAsync<T>(reader, _serializer, ct)
                .ConfigureAwait(false);
        }

        if (messages.Count == 0)
        {
            //An unregistered queue reads as empty, so check it exists only when nothing was found
            await using var exists = new NpgsqlCommand(
                $"SELECT EXISTS (SELECT 1 FROM {QueuesTable} WHERE kind = $1 AND topic = $2 AND name = $3)",
                connection
            );
            AddQueueParameters(exists.Parameters, _kind, _topic, _name.Value);
            if (!(bool)(await exists.ExecuteScalarAsync(ct).ConfigureAwait(false))!)
                throw new PostgresQueueNotFoundException(
                    IsSubscription ? _topic : null,
                    _name.Value
                );
        }

        //UPDATE ... RETURNING does not keep the order the rows were picked in
        messages.Sort((a, b) => a.Id.CompareTo(b.Id));
        return messages;
    }

    public async Task CompleteAsync(PostgresMessage<T> message)
    {
        // Everything that removes deliveries locks the message row before the delivery rows, so
        // completing cannot deadlock with a purge or a management receive
        if (!IsSubscription)
        {
            //A sent message has one delivery, which the foreign key deletes with it
            await using var command = _npgsqlDataSource.CreateCommand(
                $"""
                DELETE FROM {MessagesTable} m
                WHERE m.id = ($1)
                    AND EXISTS (
                        SELECT 1 FROM {DeliveriesTable} d
                        WHERE d.message_id = m.id AND d.queue_id = ($2)
                    );
                """
            );
            command.Parameters.Add(new NpgsqlParameter<long> { TypedValue = message.Id });
            command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = message.QueueId });
            await command.ExecuteNonQueryAsync().ConfigureAwait(false);
            return;
        }

        await using var connection = await _npgsqlDataSource
            .OpenConnectionAsync()
            .ConfigureAwait(false);
        // An event is shared by its subscriptions and deleted by whichever completes it last.
        // Locking the message serializes them, and the delete starts with a snapshot taken after
        // the lock, so it sees every delivery deleted before it. A batch runs as one implicit
        // transaction.
        await using var batch = new NpgsqlBatch(connection)
        {
            BatchCommands =
            {
                new NpgsqlBatchCommand($"SELECT 1 FROM {MessagesTable} WHERE id = ($1) FOR UPDATE")
                {
                    Parameters = { new NpgsqlParameter<long> { TypedValue = message.Id } },
                },
                new NpgsqlBatchCommand(
                    $"""
                    WITH completed AS (
                        DELETE FROM {DeliveriesTable}
                        WHERE message_id = ($1) AND queue_id = ($2)
                        RETURNING message_id
                    )
                    DELETE FROM {MessagesTable} m
                    USING completed
                    WHERE m.id = completed.message_id
                        AND NOT EXISTS (
                            SELECT 1 FROM {DeliveriesTable} other
                            WHERE other.message_id = completed.message_id AND other.queue_id <> ($2)
                        );
                    """
                )
                {
                    Parameters =
                    {
                        new NpgsqlParameter<long> { TypedValue = message.Id },
                        new NpgsqlParameter<int> { TypedValue = message.QueueId },
                    },
                },
            },
        };
        await batch.ExecuteNonQueryAsync().ConfigureAwait(false);
    }

    public async Task AbandonByErrorAsync(PostgresMessage<T> message, Exception exception)
    {
        message.Properties["error_message"] = exception.ToString();

        await using var command = _npgsqlDataSource.CreateCommand(
            $"""
            UPDATE {DeliveriesTable}
            SET properties = ($1), visibility_timeout = now()
            WHERE message_id = ($2) AND queue_id = ($3);
            """
        );
        command.Parameters.Add(
            new NpgsqlParameter
            {
                Value = _serializer.Serialize(message.Properties),
                NpgsqlDbType = NpgsqlDbType.Jsonb,
            }
        );
        command.Parameters.Add(new NpgsqlParameter<long> { TypedValue = message.Id });
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = message.QueueId });
        await command.ExecuteNonQueryAsync().ConfigureAwait(false);
    }

    public async Task SetVisibilityTimeoutAsync(
        PostgresMessage<T> message,
        TimeSpan timeout,
        CancellationToken ct
    )
    {
        //read_count changes on every fetch, so only the consumer that fetched the row can extend its lock
        await using var command = _npgsqlDataSource.CreateCommand(
            $"""
            UPDATE {DeliveriesTable}
            SET visibility_timeout = clock_timestamp() + ($1)
            WHERE message_id = ($2)
                AND queue_id = ($3)
                AND read_count = ($4)
                AND dead_lettered_at IS NULL;
            """
        );
        command.Parameters.Add(new NpgsqlParameter<TimeSpan> { TypedValue = timeout });
        command.Parameters.Add(new NpgsqlParameter<long> { TypedValue = message.Id });
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = message.QueueId });
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = message.ReadCount });
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task DeadLetterMessageAsync(PostgresMessage<T> message)
    {
        //The message stays in place, so a dead lettered event keeps its body until every
        //subscription is done with it
        await using var command = _npgsqlDataSource.CreateCommand(
            $"""
            UPDATE {DeliveriesTable}
            SET dead_lettered_at = now()
            WHERE message_id = ($1) AND queue_id = ($2);
            """
        );
        command.Parameters.Add(new NpgsqlParameter<long> { TypedValue = message.Id });
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = message.QueueId });
        await command.ExecuteNonQueryAsync().ConfigureAwait(false);
    }

    public async IAsyncEnumerable<PostgresMessage<T>> PeekDeadLetterMessagesAsync(
        int count,
        [EnumeratorCancellation] CancellationToken ct
    )
    {
        List<PostgresMessage<T>> messages;
        await using (
            var command = _npgsqlDataSource.CreateCommand(
                $"""
                SELECT
                    d.message_id,
                    d.queue_id,
                    d.read_count,
                    m.enqueued_at,
                    m.message,
                    COALESCE(d.properties, m.properties) AS properties
                FROM {DeliveriesTable} d
                JOIN {MessagesTable} m ON m.id = d.message_id
                WHERE d.queue_id = {QueueIdSql(2)}
                    AND d.dead_lettered_at IS NOT NULL
                ORDER BY d.message_id
                LIMIT ($1);
                """
            )
        )
        {
            command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = count });
            AddQueueParameters(command.Parameters, _kind, _topic, _name.Value);
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            messages = await PostgresMessageReader
                .ReadAllAsync<T>(reader, _serializer, ct)
                .ConfigureAwait(false);
        }

        foreach (var message in messages)
        {
            yield return message;
        }
    }
}

public class PostgresSharedQueueClient<T> : PostgresSharedTablesClient<T>
    where T : class, IMessage
{
    public PostgresSharedQueueClient(
        NpgsqlDataSource npgsqlDataSource,
        IMessageSerializer serializer
    )
        : base(
            npgsqlDataSource,
            serializer,
            null,
            PostgresQueueName.Create(AutoMessageMapper.GetQueueName<T>())
        ) { }
}

public class PostgresSharedSubscriptionClient<T> : PostgresSharedTablesClient<T>
    where T : class, IMessage
{
    public PostgresSharedSubscriptionClient(
        NpgsqlDataSource npgsqlDataSource,
        IMessageSerializer serializer,
        IEventSubscription subscription
    )
        : base(
            npgsqlDataSource,
            serializer,
            PostgresQueueName.Create(AutoMessageMapper.GetQueueName<T>()),
            PostgresQueueName.Create(subscription.Name)
        ) { }
}

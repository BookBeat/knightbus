using System.Text;
using KnightBus.Messages;
using Npgsql;
using NpgsqlTypes;
using static KnightBus.PostgreSql.PostgresSharedTables;

namespace KnightBus.PostgreSql.Management;

/// <summary>
/// Management of <see cref="PostgresStorageLayout.SharedTables"/>
/// </summary>
internal class SharedTablesManagement
{
    //Rows removed per statement when emptying a queue
    private const int RemoveChunkSize = 10_000;

    private const string ActiveDeliveries = "d.dead_lettered_at IS NULL";
    private const string VisibleDeliveries =
        "d.dead_lettered_at IS NULL AND d.visibility_timeout <= statement_timestamp()";
    private const string DeadLetteredDeliveries = "d.dead_lettered_at IS NOT NULL";
    private const string AllDeliveries = "TRUE";

    private readonly NpgsqlDataSource _npgsqlDataSource;
    private readonly IMessageSerializer _serializer;

    public SharedTablesManagement(NpgsqlDataSource npgsqlDataSource, IMessageSerializer serializer)
    {
        _npgsqlDataSource = npgsqlDataSource;
        _serializer = serializer;
    }

    public readonly record struct QueueRef(string Kind, string Topic, string Name)
    {
        public static QueueRef Queue(PostgresQueueName name) => new(QueueKind, NoTopic, name.Value);

        public static QueueRef Subscription(PostgresQueueName topic, PostgresQueueName name) =>
            new(SubscriptionKind, topic.Value, name.Value);

        public PostgresQueueNotFoundException NotFound() =>
            new(Kind == SubscriptionKind ? Topic : null, Name);
    }

    private static string QueueIdSql(int first) =>
        $"(SELECT id FROM {QueuesTable} WHERE kind = ${first} AND topic = ${first + 1} AND name = ${first + 2})";

    private static void AddQueueRef(NpgsqlParameterCollection parameters, QueueRef queue)
    {
        parameters.Add(new NpgsqlParameter<string> { TypedValue = queue.Kind });
        parameters.Add(new NpgsqlParameter<string> { TypedValue = queue.Topic });
        parameters.Add(new NpgsqlParameter<string> { TypedValue = queue.Name });
    }

    public async Task<List<PostgresQueueMetadata>> ListAsync(
        string kind,
        string topic,
        string? name,
        CancellationToken ct
    )
    {
        await using var command = _npgsqlDataSource.CreateCommand(
            $"""
            SELECT
                q.name,
                q.created_at,
                (SELECT COUNT(*) FROM {DeliveriesTable} d WHERE d.queue_id = q.id AND {ActiveDeliveries}),
                (SELECT COUNT(*) FROM {DeliveriesTable} d WHERE d.queue_id = q.id AND {DeadLetteredDeliveries})
            FROM {QueuesTable} q
            WHERE q.kind = ($1) AND q.topic = ($2) AND (($3)::text IS NULL OR q.name = ($3))
            ORDER BY q.name;
            """
        );
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = kind });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = topic });
        command.Parameters.Add(
            new NpgsqlParameter
            {
                Value = (object?)name ?? DBNull.Value,
                NpgsqlDbType = NpgsqlDbType.Text,
            }
        );

        var result = new List<PostgresQueueMetadata>();
        try
        {
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                result.Add(
                    new PostgresQueueMetadata
                    {
                        Name = reader.GetString(0),
                        CreatedAt = reader.GetFieldValue<DateTimeOffset>(1),
                        ActiveMessagesCount = (int)reader.GetInt64(2),
                        DeadLetterMessagesCount = (int)reader.GetInt64(3),
                    }
                );
            }
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UndefinedTable)
        {
            //Nothing has been registered yet
        }

        return result;
    }

    public async Task<PostgresQueueMetadata> GetAsync(QueueRef queue, CancellationToken ct)
    {
        var queues = await ListAsync(queue.Kind, queue.Topic, queue.Name, ct).ConfigureAwait(false);
        return queues.SingleOrDefault() ?? throw queue.NotFound();
    }

    public async Task<List<PostgresQueueMetadata>> ListTopicsAsync(CancellationToken ct)
    {
        await using var command = _npgsqlDataSource.CreateCommand(
            $"SELECT DISTINCT topic FROM {QueuesTable} WHERE kind = '{SubscriptionKind}' ORDER BY topic;"
        );
        var result = new List<PostgresQueueMetadata>();
        try
        {
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                result.Add(new PostgresQueueMetadata { Name = reader.GetString(0) });
            }
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UndefinedTable) { }

        return result;
    }

    public async Task<List<PostgresMessage<DictionaryMessage>>> PeekAsync(
        QueueRef queue,
        string filter,
        int count,
        CancellationToken ct
    )
    {
        await using var command = _npgsqlDataSource.CreateCommand(
            $"""
            SELECT
                d.message_id,
                d.read_count,
                m.enqueued_at,
                m.message,
                COALESCE(d.properties, m.properties) AS properties
            FROM {DeliveriesTable} d
            JOIN {MessagesTable} m ON m.id = d.message_id
            WHERE d.queue_id = {QueueIdSql(2)} AND {filter}
            ORDER BY d.message_id
            LIMIT ($1);
            """
        );
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = count });
        AddQueueRef(command.Parameters, queue);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await ReadAsync(reader, ct).ConfigureAwait(false);
    }

    public Task<List<PostgresMessage<DictionaryMessage>>> PeekActiveAsync(
        QueueRef queue,
        int count,
        CancellationToken ct
    ) => PeekAsync(queue, ActiveDeliveries, count, ct);

    public Task<List<PostgresMessage<DictionaryMessage>>> PeekDeadLettersAsync(
        QueueRef queue,
        int count,
        CancellationToken ct
    ) => PeekAsync(queue, DeadLetteredDeliveries, count, ct);

    public async Task<List<PostgresMessage<DictionaryMessage>>> ReceiveAsync(
        QueueRef queue,
        int count,
        CancellationToken ct
    )
    {
        await using var connection = await _npgsqlDataSource
            .OpenConnectionAsync(ct)
            .ConfigureAwait(false);
        await using var transaction = await connection
            .BeginTransactionAsync(ct)
            .ConfigureAwait(false);
        var queueId = await ResolveAsync(connection, queue, false, ct).ConfigureAwait(false);
        var messages = await RemoveAsync(
                connection,
                queueId,
                VisibleDeliveries,
                "d.visibility_timeout, d.message_id",
                count,
                true,
                ct
            )
            .ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return messages;
    }

    public async Task<List<PostgresMessage<DictionaryMessage>>> ReadDeadLettersAsync(
        QueueRef queue,
        int count,
        CancellationToken ct
    )
    {
        await using var connection = await _npgsqlDataSource
            .OpenConnectionAsync(ct)
            .ConfigureAwait(false);
        await using var transaction = await connection
            .BeginTransactionAsync(ct)
            .ConfigureAwait(false);
        var queueId = await ResolveAsync(connection, queue, false, ct).ConfigureAwait(false);
        var messages = await RemoveAsync(
                connection,
                queueId,
                DeadLetteredDeliveries,
                "d.message_id",
                count,
                true,
                ct
            )
            .ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return messages;
    }

    public async Task<long> RequeueDeadLettersAsync(QueueRef queue, int count, CancellationToken ct)
    {
        //The properties set when the message was sent are kept, the error from abandoning is not
        await using var command = _npgsqlDataSource.CreateCommand(
            $"""
            WITH picked AS (
                SELECT d.message_id, d.queue_id
                FROM {DeliveriesTable} d
                WHERE d.queue_id = {QueueIdSql(2)} AND {DeadLetteredDeliveries}
                ORDER BY d.message_id
                LIMIT ($1)
                FOR UPDATE SKIP LOCKED
            )
            UPDATE {DeliveriesTable} d
            SET dead_lettered_at = NULL, read_count = 0, visibility_timeout = now(), properties = NULL
            FROM picked
            WHERE d.message_id = picked.message_id AND d.queue_id = picked.queue_id;
            """
        );
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = count });
        AddQueueRef(command.Parameters, queue);
        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public Task PurgeAsync(QueueRef queue, bool deadLetters, CancellationToken ct) =>
        EmptyAsync(queue, deadLetters ? DeadLetteredDeliveries : ActiveDeliveries, false, ct);

    public Task DeleteAsync(QueueRef queue, CancellationToken ct) =>
        EmptyAsync(queue, AllDeliveries, true, ct);

    private async Task EmptyAsync(
        QueueRef queue,
        string filter,
        bool deleteQueue,
        CancellationToken ct
    )
    {
        await using var connection = await _npgsqlDataSource
            .OpenConnectionAsync(ct)
            .ConfigureAwait(false);
        if (!await PostgresSharedTables.ExistsAsync(connection, ct).ConfigureAwait(false))
            return;

        await using var transaction = await connection
            .BeginTransactionAsync(ct)
            .ConfigureAwait(false);
        //Deleting locks the queue against senders, so nothing is added while it is emptied
        var queueId = await ResolveAsync(connection, queue, deleteQueue, ct).ConfigureAwait(false);
        if (queueId is null)
            return;

        while (
            (
                await RemoveAsync(
                        connection,
                        queueId,
                        filter,
                        "d.message_id",
                        RemoveChunkSize,
                        false,
                        ct
                    )
                    .ConfigureAwait(false)
            ).Count > 0
        ) { }

        if (deleteQueue)
        {
            await using var delete = new NpgsqlCommand(
                $"DELETE FROM {QueuesTable} WHERE id = ($1)",
                connection
            );
            delete.Parameters.Add(new NpgsqlParameter<int> { TypedValue = queueId.Value });
            await delete.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    private static async Task<int?> ResolveAsync(
        NpgsqlConnection connection,
        QueueRef queue,
        bool forDelete,
        CancellationToken ct
    )
    {
        await using var command = new NpgsqlCommand(
            $"SELECT id FROM {QueuesTable} WHERE kind = $1 AND topic = $2 AND name = $3{(forDelete ? " FOR UPDATE" : "")}",
            connection
        );
        AddQueueRef(command.Parameters, queue);
        var id = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        if (id is int queueId)
            return queueId;
        if (forDelete)
            return null;
        throw queue.NotFound();
    }

    /// <summary>
    /// Removes up to <paramref name="count"/> deliveries matching <paramref name="filter"/>, and
    /// the messages no other queue still has a delivery of. Runs in the caller's transaction.
    /// </summary>
    /// <remarks>
    /// The messages are locked before their deliveries are deleted, the same order completing
    /// uses, so the last delivery of an event cannot be removed by two transactions that each
    /// still see the other's delivery.
    /// </remarks>
    private async Task<List<PostgresMessage<DictionaryMessage>>> RemoveAsync(
        NpgsqlConnection connection,
        int? queueId,
        string filter,
        string order,
        int count,
        bool read,
        CancellationToken ct
    )
    {
        //Reading takes what is free, emptying waits for messages being completed
        var skipLocked = read ? " SKIP LOCKED" : "";
        var ids = new List<long>();
        await using (
            var lockMessages = new NpgsqlCommand(
                $"""
                SELECT m.id
                FROM {MessagesTable} m
                WHERE m.id IN (
                    SELECT d.message_id FROM {DeliveriesTable} d
                    WHERE d.queue_id = ($1) AND {filter}
                    ORDER BY {order}
                    LIMIT ($2)
                )
                ORDER BY m.id
                FOR UPDATE{skipLocked};
                """,
                connection
            )
        )
        {
            lockMessages.Parameters.Add(new NpgsqlParameter<int> { TypedValue = queueId!.Value });
            lockMessages.Parameters.Add(new NpgsqlParameter<int> { TypedValue = count });
            await using var reader = await lockMessages
                .ExecuteReaderAsync(ct)
                .ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                ids.Add(reader.GetInt64(0));
            }
        }

        if (ids.Count == 0)
            return [];

        //The filter is checked again, a receiver may have fetched a delivery since it was picked
        await using var remove = new NpgsqlCommand(
            $"""
            WITH removed AS (
                DELETE FROM {DeliveriesTable} d
                WHERE d.queue_id = ($1) AND d.message_id = ANY($2) AND {filter}
                RETURNING d.message_id, d.read_count, d.properties
            ),
            orphans AS (
                DELETE FROM {MessagesTable} m
                USING removed
                WHERE m.id = removed.message_id
                    AND NOT EXISTS (
                        SELECT 1 FROM {DeliveriesTable} other
                        WHERE other.message_id = m.id AND other.queue_id <> ($1)
                    )
            )
            SELECT
                removed.message_id,
                removed.read_count,
                m.enqueued_at,
                {(read ? "m.message" : "NULL::jsonb AS message")},
                COALESCE(removed.properties, m.properties) AS properties
            FROM removed
            JOIN {MessagesTable} m ON m.id = removed.message_id
            ORDER BY removed.message_id;
            """,
            connection
        );
        remove.Parameters.Add(new NpgsqlParameter<int> { TypedValue = queueId.Value });
        remove.Parameters.Add(new NpgsqlParameter<long[]> { TypedValue = ids.ToArray() });
        await using var removedReader = await remove.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (read)
            return await ReadAsync(removedReader, ct).ConfigureAwait(false);

        var removed = new List<PostgresMessage<DictionaryMessage>>();
        while (await removedReader.ReadAsync(ct).ConfigureAwait(false))
        {
            removed.Add(
                new PostgresMessage<DictionaryMessage>
                {
                    Id = removedReader.GetInt64(0),
                    Message = new DictionaryMessage(),
                }
            );
        }

        return removed;
    }

    private async Task<List<PostgresMessage<DictionaryMessage>>> ReadAsync(
        NpgsqlDataReader reader,
        CancellationToken ct
    )
    {
        var messages = new List<PostgresMessage<DictionaryMessage>>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            messages.Add(
                new PostgresMessage<DictionaryMessage>
                {
                    Id = reader.GetInt64(0),
                    ReadCount = reader.GetInt32(1),
                    Time = reader.GetDateTime(2),
                    Message = _serializer.Deserialize<DictionaryMessage>(
                        reader.GetFieldValue<byte[]>(3).AsMemory()
                    ),
                    Properties = reader.IsDBNull(4)
                        ? new Dictionary<string, string>()
                        : _serializer.Deserialize<Dictionary<string, string>>(
                            reader.GetFieldValue<byte[]>(4).AsMemory()
                        ),
                }
            );
        }

        return messages;
    }

    public async Task SendAsync(
        PostgresQueueName queue,
        IEnumerable<string> jsonBodies,
        CancellationToken ct
    )
    {
        var rows = jsonBodies
            .Select(body => (Encoding.UTF8.GetBytes(body), (byte[]?)null))
            .ToList();
        await using var connection = await _npgsqlDataSource
            .OpenConnectionAsync(ct)
            .ConfigureAwait(false);
        if (
            !await PostgresSharedTablesSender
                .TrySendAsync(connection, queue.Value, rows, TimeSpan.Zero, ct)
                .ConfigureAwait(false)
        )
            throw QueueRef.Queue(queue).NotFound();
    }

    /// <summary>
    /// Deletes messages that no queue has a delivery of. Completing and purging never leave any
    /// behind, this cleans up after rows deleted by hand.
    /// </summary>
    public async Task<long> DeleteOrphanedMessagesAsync(CancellationToken ct)
    {
        long deleted = 0;
        while (true)
        {
            await using var command = _npgsqlDataSource.CreateCommand(
                $"""
                DELETE FROM {MessagesTable}
                WHERE id IN (
                    SELECT m.id FROM {MessagesTable} m
                    WHERE NOT EXISTS (SELECT 1 FROM {DeliveriesTable} d WHERE d.message_id = m.id)
                    LIMIT {RemoveChunkSize}
                    FOR UPDATE SKIP LOCKED
                );
                """
            );
            var count = await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            deleted += count;
            if (count < RemoveChunkSize)
                return deleted;
        }
    }
}

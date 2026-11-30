using Npgsql;
using static KnightBus.PostgreSql.PostgresConstants;
using static KnightBus.PostgreSql.PostgresSharedTables;

namespace KnightBus.PostgreSql;

public class PostgresMigrationOptions
{
    /// <summary>
    /// Rows moved per statement, each batch is its own transaction
    /// </summary>
    public int BatchSize { get; set; } = 1000;

    /// <summary>
    /// Drop each table of <see cref="PostgresStorageLayout.TablePerQueue"/> once it is empty, along
    /// with <c>knightbus.metadata</c>, the topic tables and <c>publish_events</c> when nothing is
    /// left in them. Only do this once every service runs
    /// <see cref="PostgresStorageLayout.SharedTables"/>: receivers in
    /// <see cref="PostgresStorageLayout.Migrating"/> recreate the tables, and senders in
    /// <see cref="PostgresStorageLayout.TablePerQueue"/> fail once they are gone.
    /// </summary>
    public bool DropTablePerQueueTables { get; set; }
}

public class PostgresMigrationResult
{
    /// <summary>
    /// Queues found in <c>knightbus.metadata</c>
    /// </summary>
    public List<string> Queues { get; } = new();

    /// <summary>
    /// Subscriptions found in the topic tables, as topic/subscription
    /// </summary>
    public List<string> Subscriptions { get; } = new();

    public long MessagesMoved { get; set; }
    public long DeadLettersMoved { get; set; }

    /// <summary>
    /// Messages left behind because a receiver held them when the migration reached them. Run the
    /// migration again once they are completed or their visibility timeout has passed.
    /// </summary>
    public long MessagesInFlight { get; set; }

    /// <summary>
    /// Subscriptions whose table names were truncated to the same 63 byte identifier as an
    /// earlier subscription, as topic/subscription. They shared one table, so its messages were
    /// moved to the earlier subscription only.
    /// </summary>
    public List<string> CollidingSubscriptions { get; } = new();

    public List<string> DroppedTables { get; } = new();

    /// <summary>
    /// Tables that were to be dropped but still had messages
    /// </summary>
    public List<string> NonEmptyTables { get; } = new();
}

/// <summary>
/// Moves the messages of <see cref="PostgresStorageLayout.TablePerQueue"/> to
/// <see cref="PostgresStorageLayout.SharedTables"/>. Safe to run while receivers are running and to
/// run more than once: rows are moved in batches, messages a receiver holds are left in place,
/// and every queue and subscription found is registered in the shared tables.
/// </summary>
public static class PostgresStorageMigrator
{
    public static async Task<PostgresMigrationResult> MigrateAsync(
        NpgsqlDataSource dataSource,
        PostgresMigrationOptions? options = null,
        CancellationToken ct = default
    )
    {
        options ??= new PostgresMigrationOptions();
        if (options.BatchSize <= 0)
            throw new ArgumentOutOfRangeException(nameof(options), "BatchSize must be positive");

        var result = new PostgresMigrationResult();
        await using var connection = await dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        await EnsureSchemaAsync(connection, ct).ConfigureAwait(false);

        foreach (var queue in await ListQueuesAsync(connection, ct).ConfigureAwait(false))
        {
            result.Queues.Add(queue.Value);
            var queueId = await RegisterAsync(connection, QueueKind, NoTopic, queue.Value, ct)
                .ConfigureAwait(false);
            await MoveAsync(
                    connection,
                    $"{QueuePrefix}_{queue}",
                    $"{DlQueuePrefix}_{queue}",
                    queueId,
                    options,
                    result,
                    ct
                )
                .ConfigureAwait(false);
        }

        var tables = new Dictionary<uint, string>();
        foreach (var topic in await ListTopicsAsync(connection, ct).ConfigureAwait(false))
        {
            foreach (
                var subscription in await ListSubscriptionsAsync(connection, topic, ct)
                    .ConfigureAwait(false)
            )
            {
                var name = $"{topic}/{subscription}";
                result.Subscriptions.Add(name);
                var queueId = await RegisterAsync(
                        connection,
                        SubscriptionKind,
                        topic.Value,
                        subscription.Value,
                        ct
                    )
                    .ConfigureAwait(false);

                var table = $"{SubscriptionPrefix}_{topic}_{subscription}";
                var oid = await GetTableOidAsync(connection, table, ct).ConfigureAwait(false);
                if (oid is not null && !tables.TryAdd(oid.Value, name))
                {
                    result.CollidingSubscriptions.Add(name);
                    continue;
                }

                await MoveAsync(
                        connection,
                        table,
                        $"{DlQueuePrefix}_{topic}_{subscription}",
                        queueId,
                        options,
                        result,
                        ct
                    )
                    .ConfigureAwait(false);
            }
        }

        if (options.DropTablePerQueueTables)
            await DropAsync(connection, result, ct).ConfigureAwait(false);

        return result;
    }

    private static async Task MoveAsync(
        NpgsqlConnection connection,
        string table,
        string deadLetterTable,
        int queueId,
        PostgresMigrationOptions options,
        PostgresMigrationResult result,
        CancellationToken ct
    )
    {
        if (await GetTableOidAsync(connection, table, ct).ConfigureAwait(false) is not null)
        {
            //A message a receiver holds is skipped, it would be handed out again once its
            //visibility timeout passes in the shared tables while the receiver still works on it
            result.MessagesMoved += await MoveBatchesAsync(
                    connection,
                    $"""
                    WITH moved AS (
                        DELETE FROM {SchemaName}.{table} t
                        WHERE t.message_id IN (
                            SELECT message_id FROM {SchemaName}.{table}
                            WHERE visibility_timeout <= clock_timestamp() OR read_count = 0
                            ORDER BY message_id
                            LIMIT ($2)
                            FOR UPDATE SKIP LOCKED
                        )
                        RETURNING t.message_id, t.read_count, t.enqueued_at, t.visibility_timeout, t.message, t.properties
                    ),
                    numbered AS (
                        SELECT nextval(pg_get_serial_sequence('{MessagesTable}', 'id')) AS new_id, moved.*
                        FROM moved
                    ),
                    inserted AS (
                        INSERT INTO {MessagesTable} (id, enqueued_at, message, properties)
                        SELECT new_id, enqueued_at, message, properties FROM numbered
                    )
                    INSERT INTO {DeliveriesTable} (message_id, queue_id, read_count, visibility_timeout)
                    SELECT new_id, ($1), read_count, visibility_timeout FROM numbered;
                    """,
                    queueId,
                    options.BatchSize,
                    ct
                )
                .ConfigureAwait(false);

            await using var remaining = new NpgsqlCommand(
                $"SELECT COUNT(*) FROM {SchemaName}.{table}",
                connection
            );
            result.MessagesInFlight += (long)
                (await remaining.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
        }

        if (
            await GetTableOidAsync(connection, deadLetterTable, ct).ConfigureAwait(false)
            is not null
        )
        {
            result.DeadLettersMoved += await MoveBatchesAsync(
                    connection,
                    $"""
                    WITH moved AS (
                        DELETE FROM {SchemaName}.{deadLetterTable} t
                        WHERE t.message_id IN (
                            SELECT message_id FROM {SchemaName}.{deadLetterTable}
                            ORDER BY message_id
                            LIMIT ($2)
                            FOR UPDATE SKIP LOCKED
                        )
                        RETURNING t.message_id, t.enqueued_at, t.created_at, t.message, t.properties
                    ),
                    numbered AS (
                        SELECT nextval(pg_get_serial_sequence('{MessagesTable}', 'id')) AS new_id, moved.*
                        FROM moved
                    ),
                    inserted AS (
                        INSERT INTO {MessagesTable} (id, enqueued_at, message, properties)
                        SELECT new_id, enqueued_at, message, properties FROM numbered
                    )
                    INSERT INTO {DeliveriesTable} (message_id, queue_id, visibility_timeout, dead_lettered_at)
                    SELECT new_id, ($1), created_at, created_at FROM numbered;
                    """,
                    queueId,
                    options.BatchSize,
                    ct
                )
                .ConfigureAwait(false);
        }
    }

    private static async Task<long> MoveBatchesAsync(
        NpgsqlConnection connection,
        string sql,
        int queueId,
        int batchSize,
        CancellationToken ct
    )
    {
        long moved = 0;
        while (true)
        {
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = queueId });
            command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = batchSize });
            var count = await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            if (count == 0)
                return moved;
            moved += count;
        }
    }

    private static async Task DropAsync(
        NpgsqlConnection connection,
        PostgresMigrationResult result,
        CancellationToken ct
    )
    {
        foreach (var queue in await ListQueuesAsync(connection, ct).ConfigureAwait(false))
        {
            if (
                await DropIfEmptyAsync(
                        connection,
                        [$"{QueuePrefix}_{queue}", $"{DlQueuePrefix}_{queue}"],
                        result,
                        ct
                    )
                    .ConfigureAwait(false)
            )
                await ExecuteAsync(
                        connection,
                        $"DELETE FROM {SchemaName}.metadata WHERE queue_name = ($1)",
                        queue.Value,
                        ct
                    )
                    .ConfigureAwait(false);
        }

        foreach (var topic in await ListTopicsAsync(connection, ct).ConfigureAwait(false))
        {
            foreach (
                var subscription in await ListSubscriptionsAsync(connection, topic, ct)
                    .ConfigureAwait(false)
            )
            {
                if (
                    await DropIfEmptyAsync(
                            connection,
                            [
                                $"{SubscriptionPrefix}_{topic}_{subscription}",
                                $"{DlQueuePrefix}_{topic}_{subscription}",
                            ],
                            result,
                            ct
                        )
                        .ConfigureAwait(false)
                )
                    await ExecuteAsync(
                            connection,
                            $"DELETE FROM {SchemaName}.{TopicPrefix}_{topic} WHERE subscription_name = ($1)",
                            subscription.Value,
                            ct
                        )
                        .ConfigureAwait(false);
            }

            await DropIfEmptyAsync(connection, [$"{TopicPrefix}_{topic}"], result, ct)
                .ConfigureAwait(false);
        }

        await DropIfEmptyAsync(connection, ["metadata"], result, ct).ConfigureAwait(false);

        if ((await ListTopicsAsync(connection, ct).ConfigureAwait(false)).Count == 0)
        {
            await ExecuteAsync(
                    connection,
                    $"""
                    DROP FUNCTION IF EXISTS {SchemaName}.publish_events(text, jsonb[]);
                    DROP FUNCTION IF EXISTS {SchemaName}.publish_events(text, jsonb[], jsonb[]);
                    """,
                    null,
                    ct
                )
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Drops the tables that exist if none of them has a row, under a lock so nothing is written
    /// to them in between
    /// </summary>
    private static async Task<bool> DropIfEmptyAsync(
        NpgsqlConnection connection,
        string[] tables,
        PostgresMigrationResult result,
        CancellationToken ct
    )
    {
        var existing = new List<string>();
        foreach (var table in tables)
        {
            if (await GetTableOidAsync(connection, table, ct).ConfigureAwait(false) is not null)
                existing.Add($"{SchemaName}.{table}");
        }

        if (existing.Count == 0)
            return true;

        await using var transaction = await connection
            .BeginTransactionAsync(ct)
            .ConfigureAwait(false);
        await ExecuteAsync(
                connection,
                $"LOCK TABLE {string.Join(", ", existing)} IN ACCESS EXCLUSIVE MODE",
                null,
                ct
            )
            .ConfigureAwait(false);

        foreach (var table in existing)
        {
            await using var any = new NpgsqlCommand(
                $"SELECT EXISTS (SELECT 1 FROM {table})",
                connection
            );
            if ((bool)(await any.ExecuteScalarAsync(ct).ConfigureAwait(false))!)
            {
                result.NonEmptyTables.Add(table);
                await transaction.RollbackAsync(ct).ConfigureAwait(false);
                return false;
            }
        }

        await ExecuteAsync(connection, $"DROP TABLE {string.Join(", ", existing)}", null, ct)
            .ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        result.DroppedTables.AddRange(existing);
        return true;
    }

    private static async Task<List<PostgresQueueName>> ListQueuesAsync(
        NpgsqlConnection connection,
        CancellationToken ct
    )
    {
        if (await GetTableOidAsync(connection, "metadata", ct).ConfigureAwait(false) is null)
            return [];
        return await ReadNamesAsync(
                connection,
                $"SELECT queue_name FROM {SchemaName}.metadata ORDER BY queue_name",
                ct
            )
            .ConfigureAwait(false);
    }

    private static Task<List<PostgresQueueName>> ListTopicsAsync(
        NpgsqlConnection connection,
        CancellationToken ct
    ) =>
        ReadNamesAsync(
            connection,
            $"""
            SELECT substr(tablename, {TopicPrefix.Length + 2})
            FROM pg_catalog.pg_tables
            WHERE schemaname = '{SchemaName}' AND tablename LIKE '{TopicPrefix}\_%'
            ORDER BY tablename
            """,
            ct
        );

    private static Task<List<PostgresQueueName>> ListSubscriptionsAsync(
        NpgsqlConnection connection,
        PostgresQueueName topic,
        CancellationToken ct
    ) =>
        ReadNamesAsync(
            connection,
            $"SELECT subscription_name FROM {SchemaName}.{TopicPrefix}_{topic} ORDER BY created_at, subscription_name",
            ct
        );

    //Names are read back from the database, so anything KnightBus could not have created is
    //skipped rather than interpolated into SQL
    private static async Task<List<PostgresQueueName>> ReadNamesAsync(
        NpgsqlConnection connection,
        string sql,
        CancellationToken ct
    )
    {
        var names = new List<PostgresQueueName>();
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            if (PostgresQueueName.TryCreate(reader.GetString(0), out var name))
                names.Add(name);
        }

        return names;
    }

    //Resolved the way the table was created: unquoted, so folded to lower case and truncated
    private static async Task<uint?> GetTableOidAsync(
        NpgsqlConnection connection,
        string table,
        CancellationToken ct
    )
    {
        await using var command = new NpgsqlCommand("SELECT to_regclass($1)::oid", connection);
        command.Parameters.Add(
            new NpgsqlParameter<string> { TypedValue = $"{SchemaName}.{table}" }
        );
        var oid = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return oid is uint value ? value : null;
    }

    private static async Task ExecuteAsync(
        NpgsqlConnection connection,
        string sql,
        string? parameter,
        CancellationToken ct
    )
    {
        await using var command = new NpgsqlCommand(sql, connection);
        if (parameter is not null)
            command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = parameter });
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }
}

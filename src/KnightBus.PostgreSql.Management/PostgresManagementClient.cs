using System.Runtime.CompilerServices;
using KnightBus.Messages;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using NpgsqlTypes;
using static KnightBus.PostgreSql.PostgresConstants;

namespace KnightBus.PostgreSql.Management;

public class PostgresManagementClient
{
    private readonly NpgsqlDataSource _npgsqlDataSource;
    private readonly IMessageSerializer _serializer;

    //Set unless the layout is TablePerQueue, while migrating the shared tables are managed
    private readonly SharedTablesManagement? _shared;

    public PostgresManagementClient(
        [FromKeyedServices(NpgsqlDataSourceContainerKey)] NpgsqlDataSource npgsqlDataSource,
        IPostgresConfiguration configuration
    )
    {
        _npgsqlDataSource = npgsqlDataSource;
        _serializer = configuration.MessageSerializer;
        if (configuration.StorageLayout != PostgresStorageLayout.TablePerQueue)
            _shared = new SharedTablesManagement(npgsqlDataSource, _serializer);
    }

    private static SharedTablesManagement.QueueRef Queue(PostgresQueueName name) =>
        SharedTablesManagement.QueueRef.Queue(name);

    private static SharedTablesManagement.QueueRef Subscription(
        PostgresQueueName topic,
        PostgresQueueName name
    ) => SharedTablesManagement.QueueRef.Subscription(topic, name);

    //Runs on enumeration, like the iterators of the table per queue layout
    private static async IAsyncEnumerable<T> Yield<T>(Func<Task<List<T>>> items)
    {
        foreach (var item in await items().ConfigureAwait(false))
        {
            yield return item;
        }
    }

    /// <summary>
    /// Runs VACUUM (ANALYZE) on every table in the knightbus schema, which needs ownership of the
    /// tables. Autovacuum normally keeps up, this is for after large purges or when it is disabled.
    /// </summary>
    public async Task VacuumAsync(CancellationToken ct)
    {
        var tables = new List<string>();
        await using (
            var list = _npgsqlDataSource.CreateCommand(
                $"SELECT format('%I.%I', schemaname, tablename) FROM pg_catalog.pg_tables WHERE schemaname = '{SchemaName}'"
            )
        )
        {
            await using var reader = await list.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                tables.Add(reader.GetString(0));
            }
        }

        if (tables.Count == 0)
            return;

        //VACUUM cannot run in a transaction, so each command is sent on its own
        await using var vacuum = _npgsqlDataSource.CreateCommand(
            $"VACUUM (ANALYZE) {string.Join(", ", tables)}"
        );
        vacuum.CommandTimeout = 0;
        await vacuum.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Deletes messages in the shared tables that no queue or subscription has a delivery of.
    /// Nothing KnightBus does leaves such messages behind, this cleans up after rows deleted by hand.
    /// </summary>
    public Task<long> DeleteOrphanedMessagesAsync(CancellationToken ct) =>
        _shared?.DeleteOrphanedMessagesAsync(ct) ?? Task.FromResult(0L);

    public async Task<List<PostgresQueueMetadata>> ListQueues(CancellationToken ct)
    {
        if (_shared is not null)
            return await _shared
                .ListAsync(PostgresSharedTables.QueueKind, PostgresSharedTables.NoTopic, null, ct)
                .ConfigureAwait(false);

        await using var command = _npgsqlDataSource.CreateCommand(
            @$"
SELECT queue_name, created_at
FROM {SchemaName}.metadata;
"
        );

        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var queueMetas = new List<PostgresQueueMetadata>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            queueMetas.Add(
                new PostgresQueueMetadata
                {
                    Name = reader.GetString(0),
                    CreatedAt = reader.GetFieldValue<DateTimeOffset>(1),
                }
            );
        }

        await using var conn = await _npgsqlDataSource
            .OpenConnectionAsync(ct)
            .ConfigureAwait(false);
        foreach (var queueMetadata in queueMetas)
        {
            await using var batch = new NpgsqlBatch(conn)
            {
                BatchCommands =
                {
                    new NpgsqlBatchCommand(
                        $@"
SELECT COUNT(*) FROM {SchemaName}.{QueuePrefix}_{queueMetadata.Name};"
                    ),
                    new NpgsqlBatchCommand(
                        $@"
SELECT COUNT(*) FROM {SchemaName}.{DlQueuePrefix}_{queueMetadata.Name};"
                    ),
                },
            };

            await batch.PrepareAsync(ct);

            await using var batchReader = await batch.ExecuteReaderAsync(ct).ConfigureAwait(false);
            await batchReader.ReadAsync(ct);
            queueMetadata.ActiveMessagesCount = batchReader.GetInt32(0);
            await batchReader.NextResultAsync(ct);
            await batchReader.ReadAsync(ct);
            queueMetadata.DeadLetterMessagesCount = batchReader.GetInt32(0);
            await batchReader.NextResultAsync(ct);
            await batchReader.ReadAsync(ct);
        }

        return queueMetas;
    }

    public async Task<List<PostgresQueueMetadata>> ListSubscriptions(
        PostgresQueueName topic,
        CancellationToken ct
    )
    {
        if (_shared is not null)
            return await _shared
                .ListAsync(PostgresSharedTables.SubscriptionKind, topic.Value, null, ct)
                .ConfigureAwait(false);

        await using var command = _npgsqlDataSource.CreateCommand(
            @$"
SELECT subscription_name, created_at
FROM {SchemaName}.{TopicPrefix}_{topic};
"
        );

        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var queueMetas = new List<PostgresQueueMetadata>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            queueMetas.Add(
                new PostgresQueueMetadata
                {
                    Name = reader.GetString(0),
                    CreatedAt = reader.GetFieldValue<DateTimeOffset>(1),
                }
            );
        }

        await using var conn = await _npgsqlDataSource
            .OpenConnectionAsync(ct)
            .ConfigureAwait(false);
        foreach (var queueMetadata in queueMetas)
        {
            await using var batch = new NpgsqlBatch(conn)
            {
                BatchCommands =
                {
                    new NpgsqlBatchCommand(
                        $@"
SELECT COUNT(*) FROM {SchemaName}.{SubscriptionPrefix}_{topic}_{queueMetadata.Name};"
                    ),
                    new NpgsqlBatchCommand(
                        $@"
SELECT COUNT(*) FROM {SchemaName}.{DlQueuePrefix}_{topic}_{queueMetadata.Name};"
                    ),
                },
            };

            await batch.PrepareAsync(ct);

            await using var batchReader = await batch.ExecuteReaderAsync(ct).ConfigureAwait(false);
            await batchReader.ReadAsync(ct);
            queueMetadata.ActiveMessagesCount = batchReader.GetInt32(0);
            await batchReader.NextResultAsync(ct);
            await batchReader.ReadAsync(ct);
            queueMetadata.DeadLetterMessagesCount = batchReader.GetInt32(0);
            await batchReader.NextResultAsync(ct);
            await batchReader.ReadAsync(ct);
        }

        return queueMetas;
    }

    public async Task<List<PostgresQueueMetadata>> ListTopics(CancellationToken ct)
    {
        if (_shared is not null)
            return await _shared.ListTopicsAsync(ct).ConfigureAwait(false);

        await using var command = _npgsqlDataSource.CreateCommand(
            @$"
SELECT tablename
FROM pg_catalog.pg_tables
WHERE schemaname = '{SchemaName}' AND tablename LIKE '{TopicPrefix}\_%';

"
        );

        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var queueMetas = new List<PostgresQueueMetadata>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            queueMetas.Add(
                new PostgresQueueMetadata { Name = reader.GetString(0)[(TopicPrefix.Length + 1)..] }
            );
        }
        return queueMetas;
    }

    public async Task<PostgresQueueMetadata> GetQueue(
        PostgresQueueName queueName,
        CancellationToken ct
    )
    {
        if (_shared is not null)
            return await _shared.GetAsync(Queue(queueName), ct).ConfigureAwait(false);

        await using var conn = await _npgsqlDataSource
            .OpenConnectionAsync(ct)
            .ConfigureAwait(false);
        await using var batch = new NpgsqlBatch(conn)
        {
            BatchCommands =
            {
                new NpgsqlBatchCommand(
                    $@"
SELECT COUNT(*) FROM {SchemaName}.{QueuePrefix}_{queueName};"
                ),
                new NpgsqlBatchCommand(
                    $@"
SELECT COUNT(*) FROM {SchemaName}.{DlQueuePrefix}_{queueName};"
                ),
            },
        };

        var metadataCommand = new NpgsqlBatchCommand(
            $@"
SELECT created_at FROM {SchemaName}.metadata
WHERE queue_name = ($1);"
        );

        metadataCommand.Parameters.Add(
            new NpgsqlParameter<string> { TypedValue = queueName.Value }
        );
        batch.BatchCommands.Add(metadataCommand);

        await batch.PrepareAsync(ct);

        await using var reader = await batch.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await GetQueueMetadata(reader, queueName, ct);
    }

    private static async Task<PostgresQueueMetadata> GetQueueMetadata(
        NpgsqlDataReader reader,
        PostgresQueueName queueName,
        CancellationToken ct
    )
    {
        var queueMeta = new PostgresQueueMetadata { Name = queueName.Value };
        await reader.ReadAsync(ct);
        queueMeta.ActiveMessagesCount = reader.GetInt32(0);
        await reader.NextResultAsync(ct);
        await reader.ReadAsync(ct);
        queueMeta.DeadLetterMessagesCount = reader.GetInt32(0);
        await reader.NextResultAsync(ct);
        await reader.ReadAsync(ct);
        queueMeta.CreatedAt = reader.GetFieldValue<DateTimeOffset>(0);
        return queueMeta;
    }

    public async Task<PostgresQueueMetadata> GetSubscription(
        PostgresQueueName topic,
        PostgresQueueName subscription,
        CancellationToken ct
    )
    {
        if (_shared is not null)
            return await _shared
                .GetAsync(Subscription(topic, subscription), ct)
                .ConfigureAwait(false);

        await using var conn = await _npgsqlDataSource
            .OpenConnectionAsync(ct)
            .ConfigureAwait(false);
        await using var batch = new NpgsqlBatch(conn)
        {
            BatchCommands =
            {
                new NpgsqlBatchCommand(
                    $@"
SELECT COUNT(*) FROM {SchemaName}.{SubscriptionPrefix}_{topic}_{subscription};"
                ),
                new NpgsqlBatchCommand(
                    $@"
SELECT COUNT(*) FROM {SchemaName}.{DlQueuePrefix}_{topic}_{subscription};"
                ),
            },
        };

        var metadataCommand = new NpgsqlBatchCommand(
            $@"
SELECT created_at FROM {SchemaName}.{TopicPrefix}_{topic}
WHERE subscription_name = ($1);"
        );

        metadataCommand.Parameters.Add(
            new NpgsqlParameter<string> { TypedValue = subscription.Value }
        );
        batch.BatchCommands.Add(metadataCommand);

        await batch.PrepareAsync(ct);

        await using var reader = await batch.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await GetQueueMetadata(reader, subscription, ct);
    }

    public async IAsyncEnumerable<PostgresMessage<DictionaryMessage>> PeekMessagesAsync(
        PostgresQueueName queueName,
        int count,
        [EnumeratorCancellation] CancellationToken ct
    )
    {
        if (_shared is not null)
        {
            foreach (
                var m in await _shared
                    .PeekActiveAsync(Queue(queueName), count, ct)
                    .ConfigureAwait(false)
            )
            {
                yield return m;
            }
            yield break;
        }

        await using var command = _npgsqlDataSource.CreateCommand(
            @$"
SELECT message_id, enqueued_at, read_count, message, properties
FROM {SchemaName}.{QueuePrefix}_{queueName}
ORDER BY message_id ASC
LIMIT ($1);
"
        );

        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = count });

        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        await foreach (var p in ReadMessages(reader, false, ct))
        {
            yield return p;
        }
    }

    private async IAsyncEnumerable<PostgresMessage<DictionaryMessage>> ReadMessages(
        NpgsqlDataReader reader,
        bool isDeadLetter,
        [EnumeratorCancellation] CancellationToken ct
    )
    {
        var propertiesOrdinal = reader.GetOrdinal("properties");
        var messageIdOrdinal = reader.GetOrdinal("message_id");
        var readCountOrdinal = isDeadLetter ? -1 : reader.GetOrdinal("read_count");
        var messageOrdinal = reader.GetOrdinal("message");
        var enqueuedAtOrdinal = reader.GetOrdinal("enqueued_at");

        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var isPropertiesNull = reader.IsDBNull(propertiesOrdinal);

            var postgresMessage = new PostgresMessage<DictionaryMessage>
            {
                Id = reader.GetInt64(messageIdOrdinal),
                ReadCount = isDeadLetter ? 0 : reader.GetInt32(readCountOrdinal),
                Message = _serializer.Deserialize<DictionaryMessage>(
                    reader.GetFieldValue<byte[]>(messageOrdinal).AsMemory()
                ),
                Properties = isPropertiesNull
                    ? new Dictionary<string, string>()
                    : _serializer.Deserialize<Dictionary<string, string>>(
                        reader.GetFieldValue<byte[]>(propertiesOrdinal).AsMemory()
                    ),
                Time = reader.GetDateTime(enqueuedAtOrdinal),
            };
            yield return postgresMessage;
        }
    }

    public async IAsyncEnumerable<PostgresMessage<DictionaryMessage>> PeekMessagesAsync(
        PostgresQueueName topic,
        PostgresQueueName subscription,
        int count,
        [EnumeratorCancellation] CancellationToken ct
    )
    {
        if (_shared is not null)
        {
            foreach (
                var m in await _shared
                    .PeekActiveAsync(Subscription(topic, subscription), count, ct)
                    .ConfigureAwait(false)
            )
            {
                yield return m;
            }
            yield break;
        }

        await using var command = _npgsqlDataSource.CreateCommand(
            @$"
SELECT message_id, enqueued_at, read_count, message, properties
FROM {SchemaName}.{SubscriptionPrefix}_{topic}_{subscription}
ORDER BY message_id ASC
LIMIT ($1);
"
        );

        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = count });

        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        await foreach (var p in ReadMessages(reader, false, ct))
        {
            yield return p;
        }
    }

    public IAsyncEnumerable<PostgresMessage<DictionaryMessage>> ReceiveMessagesAsync(
        PostgresQueueName queueName,
        int count,
        CancellationToken ct
    )
    {
        if (_shared is not null)
            return Yield(() => _shared.ReceiveAsync(Queue(queueName), count, ct));

        return ExecuteDeleteAsync(ReceiveSql($"{QueuePrefix}_{queueName}"), false, count, ct);
    }

    public IAsyncEnumerable<PostgresMessage<DictionaryMessage>> ReceiveMessagesAsync(
        PostgresQueueName topic,
        PostgresQueueName subscription,
        int count,
        CancellationToken ct
    )
    {
        if (_shared is not null)
            return Yield(() => _shared.ReceiveAsync(Subscription(topic, subscription), count, ct));

        return ExecuteDeleteAsync(
            ReceiveSql($"{SubscriptionPrefix}_{topic}_{subscription}"),
            false,
            count,
            ct
        );
    }

    // table must be built from validated PostgresQueueName values only
    private static string ReceiveSql(string table) =>
        @$"
WITH deleted_rows AS (
    DELETE FROM {SchemaName}.{table}
    WHERE message_id IN (
        SELECT message_id
        FROM {SchemaName}.{table}
        WHERE visibility_timeout <= clock_timestamp()
        ORDER BY message_id ASC
        LIMIT ($1)
        FOR UPDATE SKIP LOCKED
    )
    RETURNING *
)
SELECT message_id, enqueued_at, read_count, message, properties
FROM deleted_rows
ORDER BY message_id ASC;
";

    // table must be built from validated PostgresQueueName values only
    private static string ReadDeadLetterSql(string table) =>
        @$"
WITH deleted_rows AS (
    DELETE FROM {SchemaName}.{table}
    WHERE message_id IN (
        SELECT message_id
        FROM {SchemaName}.{table}
        ORDER BY message_id ASC
        LIMIT ($1)
        FOR UPDATE
    )
    RETURNING *
)
SELECT message_id, enqueued_at, created_at, message, properties
FROM deleted_rows;
";

    private async IAsyncEnumerable<PostgresMessage<DictionaryMessage>> ExecuteDeleteAsync(
        string sql,
        bool isDeadLetter,
        int count,
        [EnumeratorCancellation] CancellationToken ct
    )
    {
        await using var command = _npgsqlDataSource.CreateCommand(sql);
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = count });
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);

        await foreach (var p in ReadMessages(reader, isDeadLetter, ct))
        {
            yield return p;
        }
    }

    public async IAsyncEnumerable<PostgresMessage<DictionaryMessage>> PeekDeadLettersAsync(
        PostgresQueueName queueName,
        int count,
        [EnumeratorCancellation] CancellationToken ct
    )
    {
        if (_shared is not null)
        {
            foreach (
                var m in await _shared
                    .PeekDeadLettersAsync(Queue(queueName), count, ct)
                    .ConfigureAwait(false)
            )
            {
                yield return m;
            }
            yield break;
        }

        await using var command = _npgsqlDataSource.CreateCommand(
            @$"
SELECT message_id, enqueued_at, created_at, message, properties
FROM {SchemaName}.{DlQueuePrefix}_{queueName}
ORDER BY message_id ASC
LIMIT ($1);
"
        );

        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = count });
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);

        await foreach (var p in ReadMessages(reader, true, ct))
        {
            yield return p;
        }
    }

    public async IAsyncEnumerable<PostgresMessage<DictionaryMessage>> PeekDeadLettersAsync(
        PostgresQueueName topic,
        PostgresQueueName subscription,
        int count,
        [EnumeratorCancellation] CancellationToken ct
    )
    {
        if (_shared is not null)
        {
            foreach (
                var m in await _shared
                    .PeekDeadLettersAsync(Subscription(topic, subscription), count, ct)
                    .ConfigureAwait(false)
            )
            {
                yield return m;
            }
            yield break;
        }

        await using var command = _npgsqlDataSource.CreateCommand(
            @$"
SELECT message_id, enqueued_at, created_at, message, properties
FROM {SchemaName}.{DlQueuePrefix}_{topic}_{subscription}
ORDER BY message_id ASC
LIMIT ($1);
"
        );

        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = count });
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);

        await foreach (var p in ReadMessages(reader, true, ct))
        {
            yield return p;
        }
    }

    public IAsyncEnumerable<PostgresMessage<DictionaryMessage>> ReadDeadLettersAsync(
        PostgresQueueName queueName,
        int count,
        CancellationToken ct
    )
    {
        if (_shared is not null)
            return Yield(() => _shared.ReadDeadLettersAsync(Queue(queueName), count, ct));

        return ExecuteDeleteAsync(
            ReadDeadLetterSql($"{DlQueuePrefix}_{queueName}"),
            true,
            count,
            ct
        );
    }

    public IAsyncEnumerable<PostgresMessage<DictionaryMessage>> ReadDeadLettersAsync(
        PostgresQueueName topic,
        PostgresQueueName subscription,
        int count,
        CancellationToken ct
    )
    {
        if (_shared is not null)
            return Yield(() =>
                _shared.ReadDeadLettersAsync(Subscription(topic, subscription), count, ct)
            );

        return ExecuteDeleteAsync(
            ReadDeadLetterSql($"{DlQueuePrefix}_{topic}_{subscription}"),
            true,
            count,
            ct
        );
    }

    public async Task<long> RequeueDeadLettersAsync(
        PostgresQueueName queueName,
        int count,
        CancellationToken ct
    )
    {
        if (_shared is not null)
            return await _shared
                .RequeueDeadLettersAsync(Queue(queueName), count, ct)
                .ConfigureAwait(false);

        await using var command = _npgsqlDataSource.CreateCommand(
            @$"
WITH deleted_rows AS (
    DELETE FROM {SchemaName}.{DlQueuePrefix}_{queueName}
    WHERE message_id IN (
        SELECT message_id
        FROM {SchemaName}.{DlQueuePrefix}_{queueName}  
        ORDER BY message_id ASC
        LIMIT ($1)
        FOR UPDATE
    )
    RETURNING *
), inserted_rows AS (  
    INSERT INTO {SchemaName}.{QueuePrefix}_{queueName} (visibility_timeout, message) 
    SELECT now(), message  
    FROM deleted_rows  
    RETURNING *
)
SELECT COUNT(*) FROM inserted_rows;
"
        );
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = count });
        var result = await command.ExecuteScalarAsync(ct);
        return (long)(result ?? 0);
    }

    public async Task<long> RequeueDeadLettersAsync(
        PostgresQueueName topic,
        PostgresQueueName subscription,
        int count,
        CancellationToken ct
    )
    {
        if (_shared is not null)
            return await _shared
                .RequeueDeadLettersAsync(Subscription(topic, subscription), count, ct)
                .ConfigureAwait(false);

        await using var command = _npgsqlDataSource.CreateCommand(
            @$"
WITH deleted_rows AS (
    DELETE FROM {SchemaName}.{DlQueuePrefix}_{topic}_{subscription}
    WHERE message_id IN (
        SELECT message_id
        FROM {SchemaName}.{DlQueuePrefix}_{topic}_{subscription}  
        ORDER BY message_id ASC
        LIMIT ($1)
        FOR UPDATE
    )
    RETURNING *
), inserted_rows AS (  
    INSERT INTO {SchemaName}.{SubscriptionPrefix}_{topic}_{subscription} (visibility_timeout, message) 
    SELECT now(), message  
    FROM deleted_rows  
    RETURNING *
)
SELECT COUNT(*) FROM inserted_rows;
"
        );
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = count });
        var result = await command.ExecuteScalarAsync(ct);
        return (long)(result ?? 0);
    }

    public async Task DeleteQueue(PostgresQueueName queueName, CancellationToken ct)
    {
        if (_shared is not null)
        {
            await _shared.DeleteAsync(Queue(queueName), ct).ConfigureAwait(false);
            return;
        }

        await using var connection = await _npgsqlDataSource
            .OpenConnectionAsync(ct)
            .ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct);

        await using var truncateQueue = _npgsqlDataSource.CreateCommand(
            @$"
DROP TABLE IF EXISTS {SchemaName}.{QueuePrefix}_{queueName};
"
        );
        await using var truncateDlQueue = _npgsqlDataSource.CreateCommand(
            @$"
DROP TABLE IF EXISTS {SchemaName}.{DlQueuePrefix}_{queueName};
"
        );
        await using var deleteMetadata = _npgsqlDataSource.CreateCommand(
            @$"
DELETE FROM {SchemaName}.metadata
WHERE queue_name = ($1);
"
        );
        deleteMetadata.Parameters.Add(new NpgsqlParameter<string> { TypedValue = queueName.Value });

        await truncateQueue.ExecuteNonQueryAsync(ct);
        await truncateDlQueue.ExecuteNonQueryAsync(ct);
        await deleteMetadata.ExecuteNonQueryAsync(ct);
        await transaction.CommitAsync(ct);
    }

    public async Task DeleteSubscription(
        PostgresQueueName topic,
        PostgresQueueName subscription,
        CancellationToken ct
    )
    {
        if (_shared is not null)
        {
            await _shared.DeleteAsync(Subscription(topic, subscription), ct).ConfigureAwait(false);
            return;
        }

        await using var connection = await _npgsqlDataSource
            .OpenConnectionAsync(ct)
            .ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct);

        await using var truncateQueue = _npgsqlDataSource.CreateCommand(
            @$"
DROP TABLE IF EXISTS {SchemaName}.{SubscriptionPrefix}_{topic}_{subscription};
"
        );
        await using var truncateDlQueue = _npgsqlDataSource.CreateCommand(
            @$"
DROP TABLE IF EXISTS {SchemaName}.{DlQueuePrefix}_{topic}_{subscription};
"
        );
        await using var deleteMetadata = _npgsqlDataSource.CreateCommand(
            @$"
DELETE FROM {SchemaName}.{TopicPrefix}_{topic}
WHERE subscription_name = ($1);
"
        );
        deleteMetadata.Parameters.Add(
            new NpgsqlParameter<string> { TypedValue = subscription.Value }
        );

        await truncateQueue.ExecuteNonQueryAsync(ct);
        await truncateDlQueue.ExecuteNonQueryAsync(ct);
        await deleteMetadata.ExecuteNonQueryAsync(ct);
        await transaction.CommitAsync(ct);
    }

    public async Task PurgeDeadLetterQueue(PostgresQueueName queueName)
    {
        if (_shared is not null)
        {
            await _shared.PurgeAsync(Queue(queueName), true, default).ConfigureAwait(false);
            return;
        }

        await using var command = _npgsqlDataSource.CreateCommand(
            @$"
DELETE FROM {SchemaName}.{DlQueuePrefix}_{queueName};
"
        );
        await command.ExecuteNonQueryAsync().ConfigureAwait(false);
    }

    public async Task PurgeQueue(PostgresQueueName queueName)
    {
        if (_shared is not null)
        {
            await _shared.PurgeAsync(Queue(queueName), false, default).ConfigureAwait(false);
            return;
        }

        await using var command = _npgsqlDataSource.CreateCommand(
            @$"
DELETE FROM {SchemaName}.{QueuePrefix}_{queueName};
"
        );
        await command.ExecuteNonQueryAsync().ConfigureAwait(false);
    }

    public async Task SendMessage(
        PostgresQueueName queueName,
        string jsonBody,
        CancellationToken cancellationToken
    )
    {
        if (_shared is not null)
        {
            await _shared.SendAsync(queueName, [jsonBody], cancellationToken).ConfigureAwait(false);
            return;
        }

        await using var command = _npgsqlDataSource.CreateCommand(
            @$"
INSERT INTO {SchemaName}.{QueuePrefix}_{queueName} (visibility_timeout, message)
VALUES (now(), $1);
"
        );
        command.Parameters.Add(
            new NpgsqlParameter { Value = jsonBody, NpgsqlDbType = NpgsqlDbType.Jsonb }
        );
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task SendMessages(
        PostgresQueueName queueName,
        IEnumerable<string> jsonBodies,
        CancellationToken cancellationToken
    )
    {
        if (_shared is not null)
        {
            await _shared.SendAsync(queueName, jsonBodies, cancellationToken).ConfigureAwait(false);
            return;
        }

        string sql =
            //lang=postgresql
            $"COPY {SchemaName}.{QueuePrefix}_{queueName} (visibility_timeout, message) FROM STDIN (FORMAT binary)";

        await using var connection = await _npgsqlDataSource
            .OpenConnectionAsync(cancellationToken)
            .ConfigureAwait(false);

        await using var importer = await connection
            .BeginBinaryImportAsync(sql, cancellationToken)
            .ConfigureAwait(false);

        var visibilityTimeout = DateTimeOffset.UtcNow;
        foreach (var jsonBody in jsonBodies)
        {
            await importer.StartRowAsync(cancellationToken).ConfigureAwait(false);
            await importer
                .WriteAsync(visibilityTimeout, NpgsqlDbType.TimestampTz, cancellationToken)
                .ConfigureAwait(false);
            await importer
                .WriteAsync(jsonBody, NpgsqlDbType.Jsonb, cancellationToken)
                .ConfigureAwait(false);
        }

        await importer.CompleteAsync(cancellationToken).ConfigureAwait(false);
    }
}

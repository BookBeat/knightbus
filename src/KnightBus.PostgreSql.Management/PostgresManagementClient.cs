using System.Runtime.CompilerServices;
using KnightBus.Messages;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using NpgsqlTypes;
using static KnightBus.PostgreSql.PostgresConstants;

namespace KnightBus.PostgreSql.Management;

public class PostgresManagementClient
{
    // A message written for later delivery has a visibility timeout in the future and has never been
    // read. A message a consumer holds also has one in the future, but has been read.
    private const string IsScheduled = "read_count = 0 AND visibility_timeout > clock_timestamp()";

    private readonly NpgsqlDataSource _npgsqlDataSource;
    private readonly IMessageSerializer _serializer;

    public PostgresManagementClient(
        [FromKeyedServices(NpgsqlDataSourceContainerKey)] NpgsqlDataSource npgsqlDataSource,
        IPostgresConfiguration configuration
    )
    {
        _npgsqlDataSource = npgsqlDataSource;
        _serializer = configuration.MessageSerializer;
    }

    public async Task<List<PostgresQueueMetadata>> ListQueues(CancellationToken ct)
    {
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
                    new NpgsqlBatchCommand(QueueCountsSql(queueMetadata.Name)),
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
            queueMetadata.ScheduledMessagesCount = batchReader.GetInt32(1);
            await batchReader.NextResultAsync(ct);
            await batchReader.ReadAsync(ct);
            queueMetadata.DeadLetterMessagesCount = batchReader.GetInt32(0);
            await batchReader.NextResultAsync(ct);
            await batchReader.ReadAsync(ct);
        }

        return queueMetas;
    }

    // queueName must be a name PostgresQueueName accepted, as every queue KnightBus created was
    private static string QueueCountsSql(string queueName) =>
        $@"
SELECT
    COUNT(*) FILTER (WHERE NOT ({IsScheduled})),
    COUNT(*) FILTER (WHERE {IsScheduled})
FROM {SchemaName}.{QueuePrefix}_{queueName};";

    public async Task<List<PostgresQueueMetadata>> ListSubscriptions(
        PostgresQueueName topic,
        CancellationToken ct
    )
    {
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
        await using var command = _npgsqlDataSource.CreateCommand(
            @$"
SELECT tablename
FROM pg_catalog.pg_tables
WHERE schemaname = '{SchemaName}' AND tablename LIKE '{TopicPrefix}_%';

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
        await using var conn = await _npgsqlDataSource
            .OpenConnectionAsync(ct)
            .ConfigureAwait(false);
        await using var batch = new NpgsqlBatch(conn)
        {
            BatchCommands =
            {
                new NpgsqlBatchCommand(QueueCountsSql(queueName.Value)),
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
        // Subscriptions count only their messages; queues also count the scheduled ones.
        if (reader.FieldCount > 1)
            queueMeta.ScheduledMessagesCount = reader.GetInt32(1);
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
        await using var command = _npgsqlDataSource.CreateCommand(
            @$"
SELECT message_id, enqueued_at, read_count, message, properties
FROM {SchemaName}.{QueuePrefix}_{queueName}
WHERE NOT ({IsScheduled})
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

    public async IAsyncEnumerable<PostgresScheduledMessage> PeekScheduledMessagesAsync(
        PostgresQueueName queueName,
        int count,
        [EnumeratorCancellation] CancellationToken ct
    )
    {
        await using var command = _npgsqlDataSource.CreateCommand(
            @$"
SELECT message_id, enqueued_at, read_count, message, properties, visibility_timeout
FROM {SchemaName}.{QueuePrefix}_{queueName}
WHERE {IsScheduled}
ORDER BY message_id ASC
LIMIT ($1);
"
        );

        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = count });

        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var visibilityTimeoutOrdinal = reader.GetOrdinal("visibility_timeout");
        // ReadMessages yields each message while the reader is still on its row.
        await foreach (var message in ReadMessages(reader, false, ct))
        {
            yield return new PostgresScheduledMessage(
                message,
                reader.GetFieldValue<DateTimeOffset>(visibilityTimeoutOrdinal)
            );
        }
    }

    /// <summary>
    /// Writes one message per body, delivered from <paramref name="scheduledEnqueueTime"/>, and
    /// returns their message ids in body order.
    /// </summary>
    public async Task<IReadOnlyList<long>> ScheduleMessagesAsync(
        PostgresQueueName queueName,
        IEnumerable<string> jsonBodies,
        DateTimeOffset scheduledEnqueueTime,
        CancellationToken ct
    )
    {
        // Ids are generated in insertion order, which follows the bodies, so sorting the ids
        // returns them in body order.
        await using var command = _npgsqlDataSource.CreateCommand(
            @$"
WITH inserted AS (
    INSERT INTO {SchemaName}.{QueuePrefix}_{queueName} (visibility_timeout, message)
    SELECT ($1), body
    FROM unnest(($2)::jsonb[]) WITH ORDINALITY AS bodies(body, position)
    ORDER BY position
    RETURNING message_id
)
SELECT message_id FROM inserted ORDER BY message_id;
"
        );
        // Npgsql writes timestamptz only from UTC values.
        command.Parameters.Add(
            new NpgsqlParameter<DateTimeOffset>
            {
                TypedValue = scheduledEnqueueTime.ToUniversalTime(),
            }
        );
        command.Parameters.Add(
            new NpgsqlParameter
            {
                Value = jsonBodies.ToArray(),
                NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Jsonb,
            }
        );

        var messageIds = new List<long>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            messageIds.Add(reader.GetInt64(0));
        }

        return messageIds;
    }

    /// <summary>
    /// Deletes a scheduled message. Returns false when the queue has no scheduled message with that
    /// id, for example because it has become due.
    /// </summary>
    public async Task<bool> CancelScheduledMessageAsync(
        PostgresQueueName queueName,
        long messageId,
        CancellationToken ct
    )
    {
        await using var command = _npgsqlDataSource.CreateCommand(
            @$"
DELETE FROM {SchemaName}.{QueuePrefix}_{queueName}
WHERE message_id = ($1) AND {IsScheduled};
"
        );
        command.Parameters.Add(new NpgsqlParameter<long> { TypedValue = messageId });
        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) > 0;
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
        return ExecuteDeleteAsync(ReceiveSql($"{QueuePrefix}_{queueName}"), false, count, ct);
    }

    public IAsyncEnumerable<PostgresMessage<DictionaryMessage>> ReceiveMessagesAsync(
        PostgresQueueName topic,
        PostgresQueueName subscription,
        int count,
        CancellationToken ct
    )
    {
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
        await using var command = _npgsqlDataSource.CreateCommand(
            @$"
DELETE FROM {SchemaName}.{DlQueuePrefix}_{queueName};
"
        );
        await command.ExecuteNonQueryAsync().ConfigureAwait(false);
    }

    public async Task PurgeQueue(PostgresQueueName queueName)
    {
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

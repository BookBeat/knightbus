using System.Data;
using KnightBus.Core;
using KnightBus.Core.PreProcessors;
using KnightBus.Messages;
using KnightBus.PostgreSql.Messages;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using NpgsqlTypes;
using static KnightBus.PostgreSql.PostgresConstants;

namespace KnightBus.PostgreSql;

public interface IPostgresBus
{
    Task SendAsync<T>(T message, CancellationToken ct)
        where T : IPostgresCommand;
    Task PublishAsync<T>(T message, CancellationToken ct)
        where T : IPostgresEvent;
    Task SendAsync<T>(IEnumerable<T> messages, CancellationToken ct)
        where T : IPostgresCommand;
    Task PublishAsync<T>(IEnumerable<T> messages, CancellationToken ct)
        where T : IPostgresEvent;
    Task ScheduleAsync<T>(T message, TimeSpan delay, CancellationToken ct)
        where T : IPostgresCommand;
    Task ScheduleAsync<T>(IEnumerable<T> messages, TimeSpan delay, CancellationToken ct)
        where T : IPostgresCommand;
}

public class PostgresBus : IPostgresBus
{
    private readonly NpgsqlDataSource _npgsqlDataSource;
    private readonly IMessageSerializer _serializer;
    private readonly IEnumerable<IMessagePreProcessor> _messagePreProcessors;
    private readonly PostgresStorageLayout _layout;

    public PostgresBus(
        [FromKeyedServices(NpgsqlDataSourceContainerKey)] NpgsqlDataSource npgsqlDataSource,
        IPostgresConfiguration postgresConfiguration,
        IEnumerable<IMessagePreProcessor> messagePreProcessors
    )
    {
        _npgsqlDataSource = npgsqlDataSource;
        _serializer = postgresConfiguration.MessageSerializer;
        _messagePreProcessors = messagePreProcessors;
        _layout = postgresConfiguration.StorageLayout;
    }

    public Task SendAsync<T>(T message, CancellationToken ct)
        where T : IPostgresCommand
    {
        return SendAsync([message], ct);
    }

    public Task PublishAsync<T>(T message, CancellationToken ct)
        where T : IPostgresEvent
    {
        return PublishAsyncInternal([message], ct);
    }

    public Task SendAsync<T>(IEnumerable<T> messages, CancellationToken ct)
        where T : IPostgresCommand
    {
        return SendAsyncInternal(messages, null, ct);
    }

    public Task PublishAsync<T>(IEnumerable<T> messages, CancellationToken ct)
        where T : IPostgresEvent
    {
        return PublishAsyncInternal(messages, ct);
    }

    public Task ScheduleAsync<T>(T message, TimeSpan delay, CancellationToken ct)
        where T : IPostgresCommand
    {
        return ScheduleAsync([message], delay, ct);
    }

    public Task ScheduleAsync<T>(IEnumerable<T> messages, TimeSpan delay, CancellationToken ct)
        where T : IPostgresCommand
    {
        return SendAsyncInternal(messages, delay, ct);
    }

    private async Task SendAsyncInternal<T>(
        IEnumerable<T> messages,
        TimeSpan? delay,
        CancellationToken ct
    )
        where T : IPostgresCommand
    {
        var queueName = AutoMessageMapper.GetQueueName<T>();
        var rows = await SerializeMessagesAsync(messages, ct).ConfigureAwait(false);

        await using var connection = await _npgsqlDataSource
            .OpenConnectionAsync(ct)
            .ConfigureAwait(false);

        switch (_layout)
        {
            case PostgresStorageLayout.SharedTables:
                if (
                    !await PostgresSharedTablesSender
                        .TrySendAsync(connection, queueName, rows, delay ?? TimeSpan.Zero, ct)
                        .ConfigureAwait(false)
                )
                    throw new PostgresQueueNotFoundException(null, queueName);
                return;
            case PostgresStorageLayout.Migrating:
                //A queue whose receivers have not moved yet is only registered in the old layout
                if (
                    await TrySendSharedAsync(connection, queueName, rows, delay, ct)
                        .ConfigureAwait(false)
                )
                    return;
                break;
        }

        if (rows.Count < 50)
        {
            await BatchInsert(connection, queueName, rows, delay, ct).ConfigureAwait(false);
            return;
        }

        await BatchCopy(connection, queueName, rows, delay, ct).ConfigureAwait(false);
    }

    private static async Task<bool> TrySendSharedAsync(
        NpgsqlConnection connection,
        string queueName,
        List<(byte[] Message, byte[]? Properties)> rows,
        TimeSpan? delay,
        CancellationToken ct
    )
    {
        try
        {
            return await PostgresSharedTablesSender
                .TrySendAsync(connection, queueName, rows, delay ?? TimeSpan.Zero, ct)
                .ConfigureAwait(false);
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UndefinedTable)
        {
            //No receiver has created the shared tables yet
            return false;
        }
    }

    private static async Task BatchInsert(
        NpgsqlConnection connection,
        string queueName,
        List<(byte[] Message, byte[]? Properties)> rows,
        TimeSpan? delay,
        CancellationToken ct
    )
    {
        await using var batch = new NpgsqlBatch(connection);
        foreach (var row in rows)
        {
            batch.BatchCommands.Add(
                new NpgsqlBatchCommand(
                    //lang=postgresql
                    $"INSERT INTO {SchemaName}.{QueuePrefix}_{queueName} (visibility_timeout, message, properties) VALUES (now() + $1, $2, $3)"
                )
                {
                    Parameters =
                    {
                        new NpgsqlParameter<TimeSpan> { TypedValue = delay ?? TimeSpan.Zero },
                        new NpgsqlParameter<byte[]>
                        {
                            TypedValue = row.Message,
                            NpgsqlDbType = NpgsqlDbType.Jsonb,
                        },
                        new NpgsqlParameter
                        {
                            Value = (object?)row.Properties ?? DBNull.Value,
                            NpgsqlDbType = NpgsqlDbType.Jsonb,
                        },
                    },
                }
            );
        }

        await batch.PrepareAsync(ct).ConfigureAwait(false);
        await batch.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static async Task BatchCopy(
        NpgsqlConnection connection,
        string queueName,
        List<(byte[] Message, byte[]? Properties)> rows,
        TimeSpan? delay,
        CancellationToken ct
    )
    {
        string sql =
            //lang=postgresql
            $"COPY {SchemaName}.{QueuePrefix}_{queueName} (visibility_timeout, message, properties) FROM STDIN (FORMAT binary)";

        await using var importer = await connection
            .BeginBinaryImportAsync(sql, ct)
            .ConfigureAwait(false);

        var visibilityTimeout = DateTimeOffset.UtcNow.AddSeconds(delay?.TotalSeconds ?? 0);
        foreach (var row in rows)
        {
            await importer.StartRowAsync(ct).ConfigureAwait(false);
            await importer
                .WriteAsync(visibilityTimeout, NpgsqlDbType.TimestampTz, ct)
                .ConfigureAwait(false);
            await importer.WriteAsync(row.Message, NpgsqlDbType.Jsonb, ct).ConfigureAwait(false);
            if (row.Properties is null)
                await importer.WriteNullAsync(ct).ConfigureAwait(false);
            else
                await importer
                    .WriteAsync(row.Properties, NpgsqlDbType.Jsonb, ct)
                    .ConfigureAwait(false);
        }

        await importer.CompleteAsync(ct).ConfigureAwait(false);
    }

    private async Task PublishAsyncInternal<T>(IEnumerable<T> messages, CancellationToken ct)
        where T : IPostgresEvent
    {
        var topicName = AutoMessageMapper.GetQueueName<T>();
        var rows = await SerializeMessagesAsync(messages, ct).ConfigureAwait(false);

        if (_layout != PostgresStorageLayout.TablePerQueue)
        {
            await using var sharedConnection = await _npgsqlDataSource
                .OpenConnectionAsync(ct)
                .ConfigureAwait(false);
            if (_layout == PostgresStorageLayout.SharedTables)
                await PostgresSharedTablesSender
                    .PublishAsync(sharedConnection, null, topicName, rows, ct)
                    .ConfigureAwait(false);
            else
                await PublishMigratingAsync(sharedConnection, topicName, rows, ct)
                    .ConfigureAwait(false);
            return;
        }

        var serialized = new byte[rows.Count][];
        var properties = new byte[]?[rows.Count];
        for (var i = 0; i < rows.Count; i++)
        {
            serialized[i] = rows[i].Message;
            properties[i] = rows[i].Properties;
        }

        await using var connection = await _npgsqlDataSource
            .OpenConnectionAsync(ct)
            .ConfigureAwait(false);

        try
        {
            await ExecutePublish(connection, topicName, serialized, properties, ct)
                .ConfigureAwait(false);
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UndefinedFunction)
        {
            // Databases initialized before 4.0.0 lack the properties overload, and consumers
            // only run initialization when a subscription table is missing
            await QueueInitializer.InitPublishFunction(connection).ConfigureAwait(false);
            await ExecutePublish(connection, topicName, serialized, properties, ct)
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Publishes to the subscriptions registered in the shared tables there, and to the remaining
    /// subscriptions of the old layout in their own tables, in one transaction
    /// </summary>
    private static async Task PublishMigratingAsync(
        NpgsqlConnection connection,
        string topicName,
        List<(byte[] Message, byte[]? Properties)> rows,
        CancellationToken ct
    )
    {
        var topic = PostgresQueueName.Create(topicName);
        await using var transaction = await connection
            .BeginTransactionAsync(ct)
            .ConfigureAwait(false);

        bool sharedExists;
        bool tablePerQueueExists;
        await using (
            var exists = new NpgsqlCommand(
                $"SELECT to_regclass('{PostgresSharedTables.DeliveriesTable}') IS NOT NULL, to_regclass($1) IS NOT NULL",
                connection,
                transaction
            )
        )
        {
            exists.Parameters.Add(
                new NpgsqlParameter<string> { TypedValue = $"{SchemaName}.{TopicPrefix}_{topic}" }
            );
            await using var reader = await exists.ExecuteReaderAsync(ct).ConfigureAwait(false);
            await reader.ReadAsync(ct).ConfigureAwait(false);
            sharedExists = reader.GetBoolean(0);
            tablePerQueueExists = reader.GetBoolean(1);
        }

        if (sharedExists)
            await PostgresSharedTablesSender
                .PublishAsync(connection, transaction, topicName, rows, ct)
                .ConfigureAwait(false);

        if (tablePerQueueExists)
        {
            var subscriptions = new List<PostgresQueueName>();
            await using (
                var select = new NpgsqlCommand(
                    sharedExists
                        ? $"""
                        SELECT subscription_name FROM {SchemaName}.{TopicPrefix}_{topic} t
                        WHERE NOT EXISTS (
                            SELECT 1 FROM {PostgresSharedTables.QueuesTable} q
                            WHERE q.kind = '{PostgresSharedTables.SubscriptionKind}'
                                AND q.topic = ($1)
                                AND q.name = t.subscription_name
                        );
                        """
                        : $"SELECT subscription_name FROM {SchemaName}.{TopicPrefix}_{topic};",
                    connection,
                    transaction
                )
            )
            {
                if (sharedExists)
                    select.Parameters.Add(new NpgsqlParameter<string> { TypedValue = topic.Value });
                await using var reader = await select.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    //Names are read back from the database, so anything KnightBus could not
                    //have created is skipped rather than interpolated into SQL
                    if (PostgresQueueName.TryCreate(reader.GetString(0), out var subscription))
                        subscriptions.Add(subscription);
                }
            }

            var serialized = rows.Select(r => r.Message).ToArray();
            var properties = rows.Select(r => r.Properties).ToArray();
            foreach (var subscription in subscriptions)
            {
                await using var insert = new NpgsqlCommand(
                    $"""
                    INSERT INTO {SchemaName}.{SubscriptionPrefix}_{topic}_{subscription} (visibility_timeout, message, properties)
                    SELECT now(), m, p FROM unnest($1::jsonb[], $2::jsonb[]) AS u(m, p);
                    """,
                    connection,
                    transaction
                );
                insert.Parameters.Add(
                    new NpgsqlParameter
                    {
                        Value = serialized,
                        NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Jsonb,
                    }
                );
                insert.Parameters.Add(
                    new NpgsqlParameter
                    {
                        Value = properties,
                        NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Jsonb,
                    }
                );
                await insert.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    private static async Task ExecutePublish(
        NpgsqlConnection connection,
        string topicName,
        byte[][] serialized,
        byte[]?[] properties,
        CancellationToken ct
    )
    {
        await using var cmd = new NpgsqlCommand(
            $"select {SchemaName}.publish_events($1, $2, $3)",
            connection
        );

        cmd.CommandType = CommandType.Text;
        cmd.Parameters.Add(
            new NpgsqlParameter { Value = topicName, NpgsqlDbType = NpgsqlDbType.Text }
        );
        cmd.Parameters.Add(
            new NpgsqlParameter
            {
                Value = serialized,
                NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Jsonb,
            }
        );
        cmd.Parameters.Add(
            new NpgsqlParameter
            {
                Value = properties,
                NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Jsonb,
            }
        );
        await cmd.PrepareAsync(ct);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    // Pre-processors can perform slow I/O such as attachment uploads, so all rows are
    // serialized before a connection is opened or a COPY transaction is started
    private async Task<List<(byte[] Message, byte[]? Properties)>> SerializeMessagesAsync<T>(
        IEnumerable<T> messages,
        CancellationToken ct
    )
        where T : IMessage
    {
        var rows = new List<(byte[], byte[]?)>();
        foreach (var message in messages)
        {
            rows.Add(
                (
                    _serializer.Serialize(message),
                    await SerializePropertiesAsync(message, ct).ConfigureAwait(false)
                )
            );
        }

        return rows;
    }

    private async Task<byte[]?> SerializePropertiesAsync<T>(T message, CancellationToken ct)
        where T : IMessage
    {
        Dictionary<string, string>? properties = null;
        foreach (var preProcessor in _messagePreProcessors)
        {
            var result = await preProcessor.PreProcess(message, ct).ConfigureAwait(false);
            foreach (var property in result)
            {
                properties ??= new Dictionary<string, string>();
                properties[property.Key] = property.Value.ToString() ?? string.Empty;
            }
        }

        return properties is null ? null : _serializer.Serialize(properties);
    }
}

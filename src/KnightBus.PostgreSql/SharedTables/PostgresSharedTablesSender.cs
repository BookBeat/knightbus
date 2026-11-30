using Npgsql;
using NpgsqlTypes;
using static KnightBus.PostgreSql.PostgresSharedTables;

namespace KnightBus.PostgreSql;

/// <summary>
/// Writes sent and published messages to <see cref="PostgresStorageLayout.SharedTables"/>
/// </summary>
public static class PostgresSharedTablesSender
{
    //Keeps every array parameter well below the 1GB limit on a single value
    private const int ChunkSize = 10_000;

    private const string SendSql = $"""
        WITH q AS (
            SELECT id FROM {QueuesTable} WHERE kind = '{QueueKind}' AND topic = '{NoTopic}' AND name = ($1)
        ),
        inserted AS (
            INSERT INTO {MessagesTable} (message, properties)
            SELECT u.m, u.p
            FROM unnest($2::jsonb[], $3::jsonb[]) WITH ORDINALITY AS u(m, p, i)
            WHERE EXISTS (SELECT 1 FROM q)
            ORDER BY u.i
            RETURNING id
        )
        INSERT INTO {DeliveriesTable} (message_id, queue_id, visibility_timeout)
        SELECT inserted.id, q.id, now() + ($4)
        FROM inserted CROSS JOIN q;
        """;

    //A topic without subscriptions stores nothing
    private const string PublishSql = $"""
        WITH s AS (
            SELECT id FROM {QueuesTable} WHERE kind = '{SubscriptionKind}' AND topic = ($1)
        ),
        inserted AS (
            INSERT INTO {MessagesTable} (message, properties)
            SELECT u.m, u.p
            FROM unnest($2::jsonb[], $3::jsonb[]) WITH ORDINALITY AS u(m, p, i)
            WHERE EXISTS (SELECT 1 FROM s)
            ORDER BY u.i
            RETURNING id
        )
        INSERT INTO {DeliveriesTable} (message_id, queue_id, visibility_timeout)
        SELECT inserted.id, s.id, now()
        FROM inserted CROSS JOIN s;
        """;

    /// <summary>
    /// Sends to a queue, false when the queue is not registered, in which case nothing is stored
    /// </summary>
    public static async Task<bool> TrySendAsync(
        NpgsqlConnection connection,
        string queue,
        IReadOnlyList<(byte[] Message, byte[]? Properties)> rows,
        TimeSpan delay,
        CancellationToken ct
    )
    {
        if (rows.Count == 0)
            return true;

        var transaction =
            rows.Count > ChunkSize
                ? await connection.BeginTransactionAsync(ct).ConfigureAwait(false)
                : null;
        await using (transaction)
        {
            foreach (var chunk in rows.Chunk(ChunkSize))
            {
                await using var command = new NpgsqlCommand(SendSql, connection, transaction);
                command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = queue });
                AddRows(command.Parameters, chunk);
                command.Parameters.Add(new NpgsqlParameter<TimeSpan> { TypedValue = delay });
                var inserted = await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                //The queue is either registered for every chunk or none, it cannot be deleted
                //while this transaction holds a key share lock on it
                if (inserted == 0)
                    return false;
            }

            if (transaction is not null)
                await transaction.CommitAsync(ct).ConfigureAwait(false);
        }

        return true;
    }

    /// <summary>
    /// Publishes to every subscription of the topic registered in the shared tables
    /// </summary>
    public static async Task PublishAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        string topic,
        IReadOnlyList<(byte[] Message, byte[]? Properties)> rows,
        CancellationToken ct
    )
    {
        var ownTransaction =
            transaction is null && rows.Count > ChunkSize
                ? await connection.BeginTransactionAsync(ct).ConfigureAwait(false)
                : null;
        await using (ownTransaction)
        {
            foreach (var chunk in rows.Chunk(ChunkSize))
            {
                await using var command = new NpgsqlCommand(
                    PublishSql,
                    connection,
                    transaction ?? ownTransaction
                );
                command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = topic });
                AddRows(command.Parameters, chunk);
                await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            if (ownTransaction is not null)
                await ownTransaction.CommitAsync(ct).ConfigureAwait(false);
        }
    }

    private static void AddRows(
        NpgsqlParameterCollection parameters,
        (byte[] Message, byte[]? Properties)[] rows
    )
    {
        var messages = new byte[rows.Length][];
        var properties = new byte[]?[rows.Length];
        for (var i = 0; i < rows.Length; i++)
        {
            messages[i] = rows[i].Message;
            properties[i] = rows[i].Properties;
        }

        parameters.Add(
            new NpgsqlParameter
            {
                Value = messages,
                NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Jsonb,
            }
        );
        parameters.Add(
            new NpgsqlParameter
            {
                Value = properties,
                NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Jsonb,
            }
        );
    }
}

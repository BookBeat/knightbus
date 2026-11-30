using KnightBus.Messages;
using Npgsql;

namespace KnightBus.PostgreSql;

internal static class PostgresMessageReader
{
    /// <summary>
    /// Reads every row, the columns message_id, message, properties and enqueued_at are required
    /// and read_count and queue_id are read when present
    /// </summary>
    public static async Task<List<PostgresMessage<T>>> ReadAllAsync<T>(
        NpgsqlDataReader reader,
        IMessageSerializer serializer,
        CancellationToken ct
    )
        where T : class, IMessage
    {
        var messageIdOrdinal = reader.GetOrdinal("message_id");
        var messageOrdinal = reader.GetOrdinal("message");
        var propertiesOrdinal = reader.GetOrdinal("properties");
        var enqueuedAtOrdinal = reader.GetOrdinal("enqueued_at");
        var readCountOrdinal = TryGetOrdinal(reader, "read_count");
        var queueIdOrdinal = TryGetOrdinal(reader, "queue_id");

        var messages = new List<PostgresMessage<T>>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            messages.Add(
                new PostgresMessage<T>
                {
                    Id = reader.GetInt64(messageIdOrdinal),
                    QueueId = queueIdOrdinal < 0 ? 0 : reader.GetInt32(queueIdOrdinal),
                    ReadCount = readCountOrdinal < 0 ? 0 : reader.GetInt32(readCountOrdinal),
                    Message = serializer.Deserialize<T>(
                        reader.GetFieldValue<byte[]>(messageOrdinal).AsMemory()
                    ),
                    Properties = reader.IsDBNull(propertiesOrdinal)
                        ? new Dictionary<string, string>()
                        : serializer.Deserialize<Dictionary<string, string>>(
                            reader.GetFieldValue<byte[]>(propertiesOrdinal).AsMemory()
                        ),
                    Time = reader.GetDateTime(enqueuedAtOrdinal),
                }
            );
        }

        return messages;
    }

    private static int TryGetOrdinal(NpgsqlDataReader reader, string name)
    {
        for (var i = 0; i < reader.FieldCount; i++)
        {
            if (reader.GetName(i) == name)
                return i;
        }

        return -1;
    }
}

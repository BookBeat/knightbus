using System.Text;
using KnightBus.Core.Management;
using KnightBus.Messages;

namespace KnightBus.PostgreSql.Management;

internal static class PostgresQueueMessageExtensions
{
    public static async Task<IReadOnlyList<QueueMessage>> ToQueueMessages(
        this IAsyncEnumerable<PostgresMessage<DictionaryMessage>> messages,
        IMessageSerializer serializer
    )
    {
        var result = new List<QueueMessage>();
        await foreach (var m in messages.ConfigureAwait(false))
        {
            result.Add(ToQueueMessage(m, serializer, null, null));
        }

        return result;
    }

    /// <summary>The message id doubles as the sequence number that cancels the message.</summary>
    public static async Task<IReadOnlyList<QueueMessage>> ToQueueMessages(
        this IAsyncEnumerable<PostgresScheduledMessage> messages,
        IMessageSerializer serializer
    )
    {
        var result = new List<QueueMessage>();
        await foreach (var s in messages.ConfigureAwait(false))
        {
            result.Add(ToQueueMessage(s.Message, serializer, s.ScheduledEnqueueTime, s.Message.Id));
        }

        return result;
    }

    private static QueueMessage ToQueueMessage(
        PostgresMessage<DictionaryMessage> m,
        IMessageSerializer serializer,
        DateTimeOffset? scheduledTime,
        long? sequenceNumber
    )
    {
        m.Properties.TryGetValue("error_message", out var error);
        return new QueueMessage(
            Encoding.UTF8.GetString(serializer.Serialize(m.Message)),
            error ?? string.Empty,
            m.Time,
            scheduledTime,
            m.ReadCount,
            m.Id.ToString(),
            m.Properties,
            sequenceNumber
        );
    }
}

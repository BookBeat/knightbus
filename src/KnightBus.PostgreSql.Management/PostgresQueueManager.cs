using KnightBus.Core.Management;
using KnightBus.Messages;

namespace KnightBus.PostgreSql.Management;

public class PostgresQueueManager : IQueueManager, IQueueMessageSender
{
    private readonly PostgresManagementClient _managementClient;
    private readonly IMessageSerializer _messageSerializer;

    public PostgresQueueManager(
        PostgresManagementClient managementClient,
        IPostgresConfiguration configuration
    )
    {
        _managementClient = managementClient;
        _messageSerializer = configuration.MessageSerializer;
    }

    public async Task<IEnumerable<QueueProperties>> List(CancellationToken ct)
    {
        var queues = await _managementClient.ListQueues(ct);
        return queues.Select(q => new QueueProperties(q.Name, this, true)
        {
            ActiveMessageCount = q.ActiveMessagesCount,
            DeadLetterMessageCount = q.DeadLetterMessagesCount,
            ScheduledMessageCount = q.ScheduledMessagesCount,
        });
    }

    public async Task<QueueProperties> Get(string path, CancellationToken ct)
    {
        var queue = await _managementClient.GetQueue(PostgresQueueName.Create(path), ct);
        return new QueueProperties(queue.Name, this, true)
        {
            ActiveMessageCount = queue.ActiveMessagesCount,
            DeadLetterMessageCount = queue.DeadLetterMessagesCount,
            ScheduledMessageCount = queue.ScheduledMessagesCount,
            CreatedAt = queue.CreatedAt,
        };
    }

    public Task Delete(string path, CancellationToken ct)
    {
        return _managementClient.DeleteQueue(PostgresQueueName.Create(path), ct);
    }

    public async Task<IReadOnlyList<QueueMessage>> Peek(
        string name,
        int count,
        CancellationToken ct
    )
    {
        var messages = _managementClient.PeekMessagesAsync(
            PostgresQueueName.Create(name),
            count,
            ct
        );

        return await messages.ToQueueMessages(_messageSerializer).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<QueueMessage>> Receive(
        string path,
        int count,
        CancellationToken ct
    )
    {
        var messages = _managementClient.ReceiveMessagesAsync(
            PostgresQueueName.Create(path),
            count,
            ct
        );

        return await messages.ToQueueMessages(_messageSerializer).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<QueueMessage>> PeekScheduled(
        string name,
        int count,
        CancellationToken ct
    )
    {
        var messages = _managementClient.PeekScheduledMessagesAsync(
            PostgresQueueName.Create(name),
            count,
            ct
        );

        return await messages.ToQueueMessages(_messageSerializer).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<QueueMessage>> PeekDeadLetter(
        string path,
        int count,
        CancellationToken ct
    )
    {
        var deadLetters = _managementClient.PeekDeadLettersAsync(
            PostgresQueueName.Create(path),
            count,
            ct
        );

        return await deadLetters.ToQueueMessages(_messageSerializer).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<QueueMessage>> ReadDeadLetter(
        string path,
        int count,
        CancellationToken ct
    )
    {
        var deadLetters = _managementClient.ReadDeadLettersAsync(
            PostgresQueueName.Create(path),
            count,
            ct
        );

        return await deadLetters.ToQueueMessages(_messageSerializer).ConfigureAwait(false);
    }

    public async Task<int> MoveDeadLetters(string path, int count, CancellationToken ct)
    {
        var result = await _managementClient.RequeueDeadLettersAsync(
            PostgresQueueName.Create(path),
            count,
            ct
        );
        return (int)result;
    }

    public async Task SendMessage(string path, string jsonBody, CancellationToken cancellationToken)
    {
        await _managementClient.SendMessage(
            PostgresQueueName.Create(path),
            jsonBody,
            cancellationToken
        );
    }

    public async Task SendMessages(
        string path,
        IEnumerable<string> jsonBodies,
        CancellationToken cancellationToken
    )
    {
        await _managementClient.SendMessages(
            PostgresQueueName.Create(path),
            jsonBodies,
            cancellationToken
        );
    }

    public Task<IReadOnlyList<long>> ScheduleMessages(
        string path,
        IEnumerable<string> jsonBodies,
        DateTimeOffset scheduledEnqueueTime,
        CancellationToken cancellationToken
    )
    {
        return _managementClient.ScheduleMessagesAsync(
            PostgresQueueName.Create(path),
            jsonBodies,
            scheduledEnqueueTime,
            cancellationToken
        );
    }

    public async Task CancelScheduledMessage(
        string path,
        long sequenceNumber,
        CancellationToken cancellationToken
    )
    {
        var cancelled = await _managementClient
            .CancelScheduledMessageAsync(
                PostgresQueueName.Create(path),
                sequenceNumber,
                cancellationToken
            )
            .ConfigureAwait(false);

        if (!cancelled)
        {
            throw new InvalidOperationException(
                $"Queue '{path}' has no scheduled message {sequenceNumber}. It may be due already or cancelled."
            );
        }
    }

    public QueueType QueueType => QueueType.Queue;
}

using KnightBus.Core;
using KnightBus.Messages;

namespace KnightBus.PostgreSql;

public class PostgresMessageStateHandler<T> : IMessageStateHandler<T>, IMessageLockHandler<T>
    where T : class, IMessage
{
    private readonly IPostgresQueueClient<T> _queueClient;
    private readonly PostgresMessage<T> _message;

    public PostgresMessageStateHandler(
        PostgresBaseClient<T> queueClient,
        PostgresMessage<T> message,
        int deadLetterDeliveryLimit,
        IDependencyInjection messageScope
    )
        : this((IPostgresQueueClient<T>)queueClient, message, deadLetterDeliveryLimit, messageScope)
    { }

    public PostgresMessageStateHandler(
        IPostgresQueueClient<T> queueClient,
        PostgresMessage<T> message,
        int deadLetterDeliveryLimit,
        IDependencyInjection messageScope
    )
    {
        _queueClient = queueClient;
        _message = message;
        DeadLetterDeliveryLimit = deadLetterDeliveryLimit;
        MessageScope = messageScope;
    }

    public int DeliveryCount => _message.ReadCount;
    public int DeadLetterDeliveryLimit { get; }
    public IDictionary<string, string> MessageProperties => _message.Properties;

    public Task CompleteAsync()
    {
        return _queueClient.CompleteAsync(_message);
    }

    public Task AbandonByErrorAsync(Exception e)
    {
        return _queueClient.AbandonByErrorAsync(_message, e);
    }

    public Task DeadLetterAsync(int deadLetterLimit)
    {
        return _queueClient.DeadLetterMessageAsync(_message);
    }

    public T GetMessage()
    {
        return _message.Message;
    }

    public Task ReplyAsync<TReply>(TReply reply)
    {
        throw new NotImplementedException();
    }

    public IDependencyInjection MessageScope { get; set; }

    public Task SetLockDuration(TimeSpan timeout, CancellationToken cancellationToken)
    {
        return _queueClient.SetVisibilityTimeoutAsync(_message, timeout, cancellationToken);
    }
}

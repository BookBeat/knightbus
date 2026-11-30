using KnightBus.Core;
using KnightBus.Messages;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace KnightBus.PostgreSql;

public class PostgresMessagePump<T> : GenericMessagePump<PostgresMessage<T>, IMessage>
    where T : class, IMessage
{
    private readonly IEventSubscription? _subscription;
    private readonly IPostgresQueueClient<T> _queueClient;
    private readonly NpgsqlDataSource _npgsqlDataSource;
    private readonly IPostgresConfiguration _postgresConfiguration;

    public PostgresMessagePump(
        IProcessingSettings settings,
        IEventSubscription? subscription,
        PostgresBaseClient<T> queueClient,
        NpgsqlDataSource npgsqlDataSource,
        IPostgresConfiguration postgresConfiguration,
        ILogger log
    )
        : this(
            settings,
            subscription,
            (IPostgresQueueClient<T>)queueClient,
            npgsqlDataSource,
            postgresConfiguration,
            log
        ) { }

    public PostgresMessagePump(
        IProcessingSettings settings,
        IEventSubscription? subscription,
        IPostgresQueueClient<T> queueClient,
        NpgsqlDataSource npgsqlDataSource,
        IPostgresConfiguration postgresConfiguration,
        ILogger log
    )
        : base(settings, log)
    {
        _subscription = subscription;
        _queueClient = queueClient;
        _npgsqlDataSource = npgsqlDataSource;
        _postgresConfiguration = postgresConfiguration;
    }

    protected override IAsyncEnumerable<PostgresMessage<T>> GetMessagesAsync<TMessage>(
        int count,
        TimeSpan? lockDuration
    )
    {
        return _queueClient.GetMessagesAsync(
            count,
            lockDuration ?? TimeSpan.Zero,
            CancellationToken.None
        );
    }

    protected override async Task CreateChannel(Type messageType)
    {
        var name = PostgresQueueName.Create(AutoMessageMapper.GetQueueName(messageType));
        var subscription = _subscription is null
            ? (PostgresQueueName?)null
            : PostgresQueueName.Create(_subscription.Name);
        var layout = _postgresConfiguration.StorageLayout;

        //While migrating, the old layout is kept for senders that have not moved yet
        if (layout != PostgresStorageLayout.SharedTables)
        {
            if (subscription is null)
                await QueueInitializer.InitQueue(name, _npgsqlDataSource).ConfigureAwait(false);
            else
                await QueueInitializer
                    .InitSubscription(name, subscription.Value, _npgsqlDataSource)
                    .ConfigureAwait(false);
        }

        if (layout != PostgresStorageLayout.TablePerQueue)
        {
            if (subscription is null)
                await PostgresSharedTables.InitQueue(name, _npgsqlDataSource).ConfigureAwait(false);
            else
                await PostgresSharedTables
                    .InitSubscription(name, subscription.Value, _npgsqlDataSource)
                    .ConfigureAwait(false);
        }
    }

    protected override bool ShouldCreateChannel(Exception e)
    {
        return e
            is PostgresException { SqlState: PostgresErrorCodes.UndefinedTable }
                or PostgresQueueNotFoundException;
    }

    protected override Task CleanupResources()
    {
        //The NpgsqlDataSource is a DI-owned singleton shared with other receivers, senders and
        //the saga store, so it must not be disposed when a single pump stops
        return Task.CompletedTask;
    }

    protected override TimeSpan PollingDelay => _postgresConfiguration.PollingDelay;
    protected override int MaxFetch => int.MaxValue;
}

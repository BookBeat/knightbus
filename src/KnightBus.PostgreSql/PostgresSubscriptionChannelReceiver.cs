using KnightBus.Core;
using KnightBus.Messages;
using KnightBus.PostgreSql.Messages;
using Npgsql;

namespace KnightBus.PostgreSql;

public class PostgresSubscriptionChannelReceiver<T> : IChannelReceiver
    where T : class, IPostgresEvent
{
    private IPostgresQueueClient<T> _queueClient = null!;
    private readonly NpgsqlDataSource _npgsqlDataSource;
    private readonly IMessageProcessor _processor;
    private readonly IEventSubscription _subscription;
    private readonly IHostConfiguration _hostConfiguration;
    private readonly IMessageSerializer _serializer;
    private readonly IPostgresConfiguration _postgresConfiguration;

    public PostgresSubscriptionChannelReceiver(
        NpgsqlDataSource npgsqlDataSource,
        IMessageProcessor processor,
        IEventSubscription subscription,
        IProcessingSettings settings,
        IHostConfiguration hostConfiguration,
        IMessageSerializer serializer,
        IPostgresConfiguration postgresConfiguration
    )
    {
        _npgsqlDataSource = npgsqlDataSource;
        _processor = processor;
        _subscription = subscription ?? throw new ArgumentNullException(nameof(subscription));
        Settings = settings;
        _hostConfiguration = hostConfiguration;
        _serializer = serializer;
        _postgresConfiguration = postgresConfiguration;
    }

    public async Task StartAsync(
        CancellationToken stopFetching,
        CancellationToken cancellationToken
    )
    {
        _queueClient = PostgresQueueClientFactory.Create<T>(
            _postgresConfiguration.StorageLayout,
            _npgsqlDataSource,
            _serializer,
            _subscription
        );
        var pump = new PostgresMessagePump<T>(
            Settings,
            _subscription,
            _queueClient,
            _npgsqlDataSource,
            _postgresConfiguration,
            _hostConfiguration.Log
        );
        await pump.StartAsync<T>(ProcessMessageAsync, stopFetching, cancellationToken);
    }

    private async Task ProcessMessageAsync(
        PostgresMessage<T> postgresMessage,
        CancellationToken cancellationToken
    )
    {
        var stateHandler = new PostgresMessageStateHandler<T>(
            _queueClient,
            postgresMessage,
            Settings.DeadLetterDeliveryLimit,
            _hostConfiguration.DependencyInjection
        );

        await _processor.ProcessAsync(stateHandler, cancellationToken).ConfigureAwait(false);
    }

    public IProcessingSettings Settings { get; set; }
}

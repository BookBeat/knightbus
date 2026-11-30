using KnightBus.Core;
using KnightBus.Messages;
using KnightBus.PostgreSql.Messages;
using Npgsql;

namespace KnightBus.PostgreSql;

public class PostgresChannelReceiver<T> : IChannelReceiver
    where T : class, IPostgresCommand
{
    private IPostgresQueueClient<T> _queueClient = null!;
    private readonly NpgsqlDataSource _npgsqlDataSource;
    private readonly IMessageProcessor _processor;
    private readonly IHostConfiguration _hostConfiguration;
    private readonly IMessageSerializer _serializer;
    private readonly IPostgresConfiguration _postgresConfiguration;

    public PostgresChannelReceiver(
        NpgsqlDataSource npgsqlDataSource,
        IMessageProcessor processor,
        IProcessingSettings settings,
        IHostConfiguration hostConfiguration,
        IMessageSerializer serializer,
        IPostgresConfiguration postgresConfiguration
    )
    {
        _npgsqlDataSource = npgsqlDataSource;
        _processor = processor;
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
            null
        );
        var pump = new PostgresMessagePump<T>(
            Settings,
            null,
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

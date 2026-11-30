using KnightBus.Core;
using KnightBus.Messages;
using Npgsql;

namespace KnightBus.PostgreSql;

internal static class PostgresQueueClientFactory
{
    public static IPostgresQueueClient<T> Create<T>(
        PostgresStorageLayout layout,
        NpgsqlDataSource dataSource,
        IMessageSerializer serializer,
        IEventSubscription? subscription
    )
        where T : class, IMessage
    {
        IPostgresQueueClient<T> TablePerQueue() =>
            subscription is null
                ? new PostgresQueueClient<T>(dataSource, serializer)
                : new PostgresSubscriptionClient<T>(dataSource, serializer, subscription);

        IPostgresQueueClient<T> SharedTables() =>
            subscription is null
                ? new PostgresSharedQueueClient<T>(dataSource, serializer)
                : new PostgresSharedSubscriptionClient<T>(dataSource, serializer, subscription);

        return layout switch
        {
            PostgresStorageLayout.TablePerQueue => TablePerQueue(),
            PostgresStorageLayout.SharedTables => SharedTables(),
            PostgresStorageLayout.Migrating => new PostgresMigratingQueueClient<T>(
                TablePerQueue(),
                SharedTables()
            ),
            _ => throw new ArgumentOutOfRangeException(nameof(layout), layout, null),
        };
    }
}

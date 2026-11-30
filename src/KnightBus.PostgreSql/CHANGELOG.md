# KnightBus.PostgreSql Changelog

# 6.1.0
(minor): `PostgresQueueMetadata` gains `ScheduledMessagesCount`, which the management client fills for
queues.

# 6.0.0
(major): Requires `KnightBus.Core` 19.0.0. The receivers implement `IChannelReceiver.StartAsync(stopFetching,
cancellationToken)` and drain: once fetching stops, the messages being handled finish before they are
cancelled.

# 5.0.0
(major): The `PostgresMessageStateHandler` constructor drops its unused `npgsqlDataSource` and
`serializer` parameters. `GetMessagesAsync` now reads the fetched batch before yielding it, so the pump
no longer holds a pooled connection while prefetched messages wait for a free handler. On a small
pool, handlers could not get a connection to complete their messages until the pool timed out.

# 4.4.0
(minor): `PostgresQueueName` rejects empty names and gains `TryCreate`.

# 4.3.0
(minor): `Npgsql` and `Npgsql.DependencyInjection` move to 9.0.5 on `net9.0` and 10.0.3 on `net10.0`,
raising the floor consumers resolve against. No API change.

# 4.2.0
(minor): Implement `IMessageLockHandler<T>` on `PostgresMessageStateHandler` so `ExtendMessageLockDurationMiddleware` can renew message locks. The fetch lock is passed as a `TimeSpan`, so fractional durations no longer truncate to whole seconds.

# 4.1.0
(minor): Nullable reference types are enabled repository-wide, so this package no longer sets
`<Nullable>` itself. `PostgresConfiguration.ConnectionString` is now `string?` rather than
`string = null!`, because `ITransportConfiguration` declares it nullable for the managed-identity
transports and a get/set property's nullability is invariant. `UsePostgres` now throws
`InvalidOperationException` when no connection string was configured, rather than passing null into
`AddNpgsqlDataSource`, and `PostgresSubscriptionChannelReceiver` throws `ArgumentNullException`
for a null subscription.

# 2.3.0
(minor): Allow passing a `Action<NpgsqlDataSourceBuilder>` to `UsePostgres` for custom configuration, for example Azure Managed Identity.

## 1.1.4
(patch): Make `PostgresContants.NpgsqlDataSourceContainerKey` public

## 1.1.3
(patch): Register the `NpgsqlDataSource` using a keyed singleton to avoid multiple registrations for default
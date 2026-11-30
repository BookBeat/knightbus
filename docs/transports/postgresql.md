# PostgreSQL

Commands, events and deferred delivery on top of a database you probably already run. No extra broker
to operate, and queue writes can participate in the same PostgreSQL instance as your application
data.

```bash
dotnet add package KnightBus.PostgreSql
dotnet add package KnightBus.PostgreSql.Messages
```

## Registration

=== "Connection string"

    ```csharp
    services
        .UsePostgres(config =>
        {
            config.ConnectionString = connectionString;
            config.PollingDelay = TimeSpan.FromMilliseconds(250);
        })
        .RegisterProcessors()
        .UseTransport<PostgresTransport>();
    ```

=== "Azure managed identity"

    Add `KnightBus.PostgreSql.Extensions.Azure`:

    ```csharp
    services
        .UsePostgresWithAzureManagedIdentity(config =>
        {
            config.ConnectionString = connectionString;
            config.TokenCredential = new ManagedIdentityCredential();
        })
        .RegisterProcessors()
        .UseTransport<PostgresTransport>();
    ```

    Tokens are refreshed every 55 minutes by default, retrying every 10 seconds on failure. Any
    password in the connection string is stripped, since Npgsql rejects having both.

## Messages

| Interface | Kind |
| --- | --- |
| `IPostgresCommand` | Command |
| `IPostgresEvent` | Event |

!!! warning "Queue names may only contain letters, digits and underscores"
    A name containing `-` — the usual KnightBus convention — throws `ArgumentException`. Use
    underscores instead:

    ```csharp
    public class OrderPlacedMapping : IMessageMapping<OrderPlaced>
    {
        public string QueueName => "order_placed";   // not "order-placed"
    }
    ```

    The exception message mentions only `-`, but the rule rejects every character that is not a
    letter, digit or underscore. It surfaces at host startup, when the listener for that queue
    starts. This is the most common first-run failure on this transport.

## Client

```csharp
var bus = scope.ServiceProvider.GetRequiredService<IPostgresBus>();

await bus.SendAsync(new OrderPlaced { OrderId = "1" }, cancellationToken);
await bus.PublishAsync(new OrderPlaced { OrderId = "2" }, cancellationToken);
await bus.ScheduleAsync(new SendReminder(), TimeSpan.FromHours(1), cancellationToken);
```

Batch overloads exist for send, publish and schedule. Every method **requires** an explicit
`CancellationToken` — this is the only client without defaults.

Batches of 50 or more messages are inserted with a binary `COPY`, smaller ones with a batched
`INSERT`, so sending in chunks of a few hundred is considerably faster than one at a time.

## Polling and latency

This is a polling transport. `PollingDelay` (default **5 seconds**) is how long a listener waits after
finding an empty queue, so it also sets your worst-case idle latency. Lower it for
latency-sensitive work:

```csharp
config.PollingDelay = TimeSpan.FromMilliseconds(250);
```

The trade-off is database load: every listener polls on this interval, so many queues with a short
delay means a steady query load even when idle.

## Storage layout

`StorageLayout` picks how queues are stored. The default, `TablePerQueue`, is the original layout and
is described under [database objects](#database-objects). `SharedTables` stores every queue in three
tables and is recommended for new installations:

```csharp
services.UsePostgres(config =>
{
    config.ConnectionString = connectionString;
    config.StorageLayout = PostgresStorageLayout.SharedTables;
});
```

| Table | Holds |
| --- | --- |
| `knightbus.queues` | One row per queue and subscription, keyed on kind, topic and name |
| `knightbus.messages` | Body and sent properties, once per sent or published message |
| `knightbus.deliveries` | One row per message and queue or subscription it is delivered to: visibility timeout, read count, dead letter time and error properties |

What it changes compared with `TablePerQueue`:

* **No name collisions.** Names are data rather than table names, so they are not cut off at
  PostgreSQL's 63 byte identifier limit. In `TablePerQueue`, two subscriptions whose
  `s_{topic}_{subscription}` names share their first 63 bytes silently share one table, so each
  receives only some of the events and the events are inserted twice.
* **Events are stored once.** Publishing inserts one message and a narrow delivery row per
  subscription. The message is deleted when the last subscription completes it.
* **Vacuum keeps up.** The hot tables are created with autovacuum settings that vacuum after a fixed
  1 000 dead rows rather than a share of the table. With a table per queue, every queue is its own
  table with the default thresholds, and there are too many of them to tune. A delivery row holds
  no body, so the updates every fetch makes stay small.
* **No function, no DDL for publishers.** Publishing is a plain insert; `publish_events` is not used.
* **Polling scales with what is ready.** A fetch reads only deliveries that are visible, so a backlog
  of scheduled messages costs nothing to poll past.
* **Dead letters keep their delivery count**, and requeued dead letters keep the properties they were
  sent with (the error from abandoning is dropped).
* Publishing to a topic without subscriptions stores nothing, as with Service Bus. Sending to a queue
  no receiver has created throws `PostgresQueueNotFoundException`.

Delivery is ordered by visibility time, then by message id, rather than by message id alone, so an
abandoned or scheduled message queues behind those that became visible before it.

The shared tables are created by the first receiver that needs them, which requires the right to
create tables in the `knightbus` schema. Afterwards, receivers and senders only need to read and
write them.

### Migrating from a table per queue

Both layouts live side by side in the `knightbus` schema, so services can move over one at a time
while the system keeps running:

1. **Deploy every service with `StorageLayout = PostgresStorageLayout.Migrating`**, in any order.
   A receiver in this mode registers its queue or subscription in both layouts and reads from both.
   A sender writes to the shared tables when the queue or subscription it sends to is registered
   there, and to its own table otherwise, so a receiver that still runs `TablePerQueue` keeps
   getting its messages.
2. **Move what is left.** Once every service runs `Migrating`, run the migrator, from a one-off job or
   at startup. It registers every queue and subscription it finds in the shared tables, then moves
   their messages and dead letters across in batches:

    ```csharp
    var result = await PostgresStorageMigrator.MigrateAsync(dataSource);
    ```

    It can run while receivers are running and can run more than once. A message a receiver holds is
    left where it is and counted in `MessagesInFlight`. `CollidingSubscriptions` lists subscriptions
    that shared a table because of truncated names; their messages were moved to the first of them.
3. **Deploy every service with `StorageLayout = PostgresStorageLayout.SharedTables`.**
4. **Drop the old tables** by running the migrator once more with `DropTablePerQueueTables`. It moves
   anything still left, then drops each table that is empty, along with `knightbus.metadata`, the
   topic tables and `publish_events` when nothing is left in them:

    ```csharp
    await PostgresStorageMigrator.MigrateAsync(
        dataSource,
        new PostgresMigrationOptions { DropTablePerQueueTables = true }
    );
    ```

!!! warning "Do not drop the old tables before every service runs `SharedTables`"
    A receiver still running `Migrating` recreates them, and a sender still running `TablePerQueue`
    fails once they are gone.

With a maintenance window the steps collapse: stop the services, run the migrator, and start them
again with `SharedTables`.

While migrating, management reads and changes the shared tables only. Messages still in the old
layout appear there once the migrator has moved them.

Rolling a receiver back from `Migrating` to `TablePerQueue` leaves it registered in the shared tables,
where `Migrating` senders keep delivering. Delete its registration with the management client
(configured with `SharedTables`) when rolling back.

## Database objects

With the default `TablePerQueue` layout, everything lives in the `knightbus` schema, created on demand
along with the tables:

| Object | Purpose |
| --- | --- |
| `knightbus.q_{queue}` | Queue |
| `knightbus.dlq_{queue}` | Queue dead letters |
| `knightbus.t_{topic}` | Topic — holds the list of subscription names |
| `knightbus.s_{topic}_{subscription}` | One queue per subscription |
| `knightbus.dlq_{topic}_{subscription}` | Subscription dead letters |
| `knightbus.metadata` | Registry of created queues |
| `knightbus.sagas` | Saga state, if the saga store is enabled |
| `knightbus.publish_events(...)` | Function that fans an event out to every subscription |

Publishing an event calls the `publish_events` function, which inserts the message into each
subscription's table. So an event with three subscriptions is stored three times, and each subscriber
consumes independently.

The function exists in two overloads: a three-argument one that also carries
[pre-processor](../concepts/messages.md#pre-processing-messages-on-send) properties, and a legacy
two-argument one kept for publishers on `KnightBus.PostgreSql` versions before 4.0.0. Both are
created whenever a listener initializes a subscription, and a 4.0.0 publisher that finds the
three-argument overload missing — a database initialized by an older version — creates it and
retries the publish.

!!! warning "Publishers may need DDL rights when upgrading to 4.0.0"
    Listeners only run initialization when a subscription table is missing, so on an existing
    database it is the publisher that creates the new overload on its first publish. That requires
    its database role to be allowed to create functions in the `knightbus` schema. If the role has
    no DDL rights, create the overload during the upgrade instead —
    `QueueInitializer.InitPublishFunction` emits it.

The connection is registered as a keyed `NpgsqlDataSource` under the key `knightbus-postgres`, so it
does not collide with your application's own data source registration.

## Sagas

```csharp
services.UsePostgresSagaStore();
```

State goes in `knightbus.sagas`, created on demand. The store is independent of the transport — it
holds [saga](../features/sagas.md) state for messages arriving on any transport, and needs
`UsePostgres(...)` for the connection rather than `UseTransport<PostgresTransport>()`. Conversely,
sagas whose messages travel over PostgreSQL can use any other store.

!!! warning "No concurrent-write detection"
    This store overwrites unconditionally — it does not check `ConcurrencyStamp`, so simultaneous
    updates to the same saga silently lose one another. Serialize the saga with
    `MaxConcurrentCalls => 1` or use the Blob or Redis store. See
    [saga concurrency](../features/sagas.md#concurrency).

## Long-running work

The transport can extend a message lock while your handler runs. Implement `IExtendMessageLockTimeout`
on your processing settings and register `ExtendMessageLockDurationMiddleware` — see
[extending the lock](../concepts/processors.md#long-running-work-extending-the-lock) for the settings
and the registration.

Each renewal pushes the row's `visibility_timeout` forward by `ExtensionDuration`. Every fetch
increments `read_count`, and a renewal whose `read_count` no longer matches is a no-op, so a consumer
cannot extend a lock another consumer has since taken. A renewal after the lock has lapsed still
succeeds as long as nobody else has fetched the row.

## Limitations

One behaviour specific to this transport is worth knowing before you choose it:

!!! warning "`ICustomMessageSerializer` is ignored when sending"
    The serializer is captured when the client is constructed, so a per-message override on the
    mapping applies on receive but not on send — an asymmetry that would corrupt round-trips. Set the
    serializer on the transport configuration instead.

## Management

```csharp
services.UsePostgresManagement(connectionString);
```

There is also `UsePostgresManagementWithAzureManagedIdentity` in
`KnightBus.PostgreSql.Management.Extensions.Azure`.

`PeekScheduled` and `CancelScheduledMessage` throw `NotSupportedException`. With `TablePerQueue`, dead
letter rows carry no delivery count, so `DeliveryCount` always reads `0` for them; the failure reason
is available as the `error_message` property.

The management client follows the configured `StorageLayout`, so configure it the same way as the
services. `PostgresManagementClient` also has:

* `VacuumAsync` runs `VACUUM (ANALYZE)` on every table in the `knightbus` schema. Autovacuum normally
  keeps up; this is for after a large purge, and needs ownership of the tables.
* `DeleteOrphanedMessagesAsync` deletes messages in the shared tables that no queue has a delivery of.
  KnightBus never leaves any behind; this cleans up after rows deleted by hand.

## Serialization

**PostgreSQL is the only transport defaulting to `System.Text.Json`** rather than Newtonsoft. If you
move a message contract to or from this transport, check that its serialized shape survives the
change — see [serialization](../concepts/serialization.md#defaults-differ-per-transport).

## Example

[`KnightBus.Samples.PostgreSql`](https://github.com/BookBeat/knightbus/tree/master/samples/KnightBus.Samples.PostgreSql)
covers commands, events with two subscriptions, a poison message, a saga and a custom shutdown grace
period.

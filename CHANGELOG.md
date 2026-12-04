# CHANGELOG

# 2026-12-04

### Turning subscription forwarding off puts the subscription back
Forwarding could be turned on but not off. `SubscriptionForwarding` wrote `ForwardTo` onto a
subscription and nothing ever cleared it, so a subscription that stopped forwarding — by removing
`IServiceBusForwardingSubscription`, by setting `ForwardToQueue` to false, or by turning the host
setting off — kept forwarding in Service Bus while the host went back to reading the subscription
directly. Service Bus refuses a receiver on a subscription that forwards, so the receiver could
never attach, and the documented per-subscription override only worked in one direction.

A host that does not forward a subscription now clears `ForwardTo` before reading it, and logs a
warning naming the queue it used to forward to, because messages left on that queue are no longer
read by anyone. Clearing it needs manage rights; a host without them reads the subscription as it
did before.

### A receive error that cannot succeed stops the receiver
`ServiceBusProcessor` raises a failing receive again and again for as long as it runs, and the host
logged every one of them, so a receiver that could never attach produced errors at several hundred
a second for as long as nobody noticed. An error on the receive path that trying again cannot
resolve — an `InvalidOperationException`, such as a receiver on a forwarding subscription or on a
session enabled entity — now stops that receiver and is reported once as critical. Transport
problems arrive as `ServiceBusException` and keep retrying as before.

### KnightBus.Azure.ServiceBus 25.2.0
* A subscription the host does not forward has its `ForwardTo` cleared before the receiver attaches
* A non-retryable error on the receive path stops the receiver and logs once at critical level
  instead of failing in a loop

# 2026-11-30

### Schedule messages through the management API
`IQueueMessageSender` could cancel a scheduled message but not schedule one, so a tool built on the
management API had to reach for the transport's own client to send a message for later delivery.
`ScheduleMessages` schedules raw JSON messages for a given time and returns their sequence numbers,
which `CancelScheduledMessage` takes. Service Bus and PostgreSQL queues support it.

PostgreSQL queues also gain `PeekScheduled`, `CancelScheduledMessage` and a scheduled count. A
scheduled message there is one written for later delivery that no consumer has read yet, which
includes messages sent with `PostgresBus.ScheduleAsync`. `Peek` and the active count leave those
messages out, as they do on Service Bus; until now both included them.

### KnightBus.Core.Management 19.2.0
* Added `ScheduleMessages` to `IQueueMessageSender`. The interface member has a default
  implementation that throws `NotSupportedException`, so existing senders keep compiling
### KnightBus.Azure.ServiceBus.Management 5.2.0
* `ServiceBusQueueManager` implements `ScheduleMessages`, sending each body as `application/json` like
  `SendMessages`
### KnightBus.PostgreSql.Management 6.1.0
* `PostgresQueueManager` implements `ScheduleMessages`, `PeekScheduled` and `CancelScheduledMessage`
  for queues, and reports `ScheduledMessageCount`. The message id is the sequence number.
  `CancelScheduledMessage` throws `InvalidOperationException` when the message is no longer scheduled
* `Peek` and `ActiveMessageCount` on a queue no longer include scheduled messages
* Added `ScheduleMessagesAsync`, `PeekScheduledMessagesAsync` and `CancelScheduledMessageAsync` to
  `PostgresManagementClient`
### KnightBus.PostgreSql.Management.Extensions.Azure 5.1.0
* Bump version to pick up `KnightBus.PostgreSql.Management` 6.1.0
### KnightBus.PostgreSql 6.1.0
* Added `ScheduledMessagesCount` to `PostgresQueueMetadata`

# 2026-11-16

### Forward subscriptions to queues on Azure Service Bus
Requeueing a subscription's dead letters sent them back to the topic, so every other subscription
received them again. A subscription can now forward its messages to a queue of its own, which the
subscriber reads instead. Dead letters then land on that queue and requeueing them reaches only that
subscriber. Forwarding is off by default, because turning it on changes where a subscriber reads
from; see
[Forwarding subscriptions to queues](https://bookbeat.github.io/knightbus/transports/azure-service-bus/#forwarding-subscriptions-to-queues).

### KnightBus.Azure.ServiceBus 25.1.0
* Added `SubscriptionForwarding` to `ServiceBusConfiguration` and `IServiceBusConfiguration`. The
  interface member has a default implementation that returns forwarding turned off
* A forwarded subscription creates its queue `{topic}.{subscription}`, points an existing
  subscription at it and reads from the queue
* Added `GetReceiverClient(string queueName, ServiceBusProcessorOptions options)` to `IClientFactory`.
  Its default implementation throws `NotSupportedException`, so a custom factory only has to
  implement it to use forwarding
### KnightBus.Azure.ServiceBus.Messages 6.2.0
* Added `IServiceBusForwardingSubscription` to turn forwarding on or off for one subscription and,
  optionally, name its queue
### KnightBus.Core.Management 19.1.0
* Added `ForwardTo` to `SubscriptionQueueProperties`
### KnightBus.Azure.ServiceBus.Management 5.1.0
* Subscriptions report the queue they forward to in `SubscriptionQueueProperties.ForwardTo`
* `MoveDeadLetters` on a subscription that forwards to a queue sends the dead letters to that queue
  instead of the topic. It also disposes the sender and receiver it creates

# 2026-10-30

### New Relic transactions carry their queue, topic and subscription
`NewRelicMessageMiddleware` named each transaction after the message type but recorded nothing about
where the message came from, so New Relic could not report throughput per queue. Each transaction
now carries the queue a command came from, or the topic and subscription an event came from. Only
infrastructure names are recorded, and a type without a mapping is left untagged rather than failing.

### KnightBus.NewRelic 13.3.0
* Added the custom transaction attributes `knightbus.queue` for commands and `knightbus.topic` and
  `knightbus.subscription` for events

# 2026-10-28

### Receive active messages through IQueueManager
`IQueueManager` could peek active messages but only receive dead letters. `Receive(path, count, ct)`
reads up to `count` active messages and removes them from the queue, the counterpart of
`ReadDeadLetter`. Scheduled messages are not returned.

### KnightBus.Core.Management 19.0.0
* **Breaking:** added `Receive` to `IQueueManager`
### KnightBus.Azure.ServiceBus.Management 5.0.0
* Implements `Receive` for queues and subscriptions. The subscription manager disposes the receiver
  it creates for `ReadDeadLetter` and `Receive`, which it previously left open. `ReadDeadLetter` and
  `Receive` wait at most 5 seconds per batch instead of the SDK default of one minute, so draining an
  empty or nearly empty queue returns sooner
### KnightBus.Azure.Storage.Management 5.0.0
* Implements `Receive`
### KnightBus.Redis.Management 4.0.0
* Implements `Receive`
### KnightBus.PostgreSql.Management 6.0.0
* Implements `Receive` for queues and subscriptions. Messages currently locked by a consumer are
  skipped
* Added `ReceiveMessagesAsync` to `PostgresManagementClient`
### KnightBus.PostgreSql.Management.Extensions.Azure 5.0.0
* Bump version to pick up `KnightBus.PostgreSql.Management` 6.0.0
### KnightBus.Azure.Storage 19.1.0
* Added `ReceiveAsync<T>` to `StorageQueueClient`, which receives a message and deletes it
### KnightBus.Redis 19.0.0
* **Breaking:** added `ReceiveMessagesAsync<T>` to `IRedisManagementClient`

Topic managers throw `NotImplementedException` from `Receive`, like their other message operations.

# 2026-10-19

### Singleton placement, hand-over drain and configurable lock timing
Every singleton lock was an independent race, so the instance that started first took all of them and
kept them. Placement spreads the locks over the live instances, keeps heavy processors apart, and
hands locks over when instances join or leave. A hand-over lets the running message finish before
the lock moves. Placement is on by default with the blob lock manager; see
[Spreading singleton locks over hosts](https://bookbeat.github.io/knightbus/features/singleton-placement/).

**Breaking:** `IChannelReceiver.StartAsync` takes two tokens, `StartAsync(stopFetching,
cancellationToken)`. Cancelling `stopFetching` stops the receiver from taking new messages while the
ones it is handling carry on; cancelling `cancellationToken` stops it and cancels them. A custom
transport implements the new signature, and one that cannot stop fetching on its own treats
`stopFetching` like `cancellationToken`. `GenericMessagePump.StartAsync` and `PumpAsync` take the
same two tokens. A transport package built against `KnightBus.Core` 18 does not load with 19, so
these are released together:

- `KnightBus.Core` 19.0.0: the two-token `IChannelReceiver`; `SingletonOptions` and
  `services.ConfigureSingletons(...)` for the poll interval, lock duration and renewal interval of
  singleton processors (defaults unchanged: 1 minute, 1 minute and 19 seconds); `ISingletonWeight`;
  and for stores that keep track of the hosts `ISingletonMembership`, `SingletonMember` and
  `ISingletonLockInspector`. A message the pump was still fetching when it stopped is handed to the
  pipeline with a cancelled token, which gives it back to the queue, instead of staying invisible
  until its lock runs out. On shutdown a handler can therefore be called with a token that is
  already cancelled. `SingletonTimerScope` logs `Releasing lock` at Debug instead of Information,
  since the owner of the lock logs what the release means.
- `KnightBus.Host` 19.0.0: spreads the singleton locks over the members of the registered
  `ISingletonMembership`, joining before the receivers start and leaving first on shutdown. A
  hand-over stops fetching and waits for the running message, for up to the processor's
  `MessageLockTimeout`, before cancelling it. Instances waiting for a lock add up to 20% random extra
  wait (`PollJitter`), so instances that started together no longer poll in lock-step; set it to 0
  for the exact old timing. Schedule locks are not affected. A singleton lock is named after its
  message type, plus the subscription for an event, instead of the receiver type. The receiver type
  embedded the message assembly's version, which changes with every build of an application that
  versions its assemblies per build, so two builds held separate locks for the same processor and
  both processed during a rolling deploy. Upgrading changes every lock id once: that deploy still
  overlaps, and the lock blobs with the old names are left behind and can be deleted. The singleton
  log lines name the lock and say what happened to it: `Acquired lock`, `Released lock`,
  `Lost lock`, `Handing lock … over`, and `Waiting for lock` when the host that should hold a lock
  finds it held elsewhere. A host that becomes the preferred holder of a lock while it waits looks
  for it every 5 seconds from then on, instead of at the end of its poll interval, so it takes the
  lock within 5 seconds of its release once it has noticed, within 20 seconds, that the holder
  left.
- `KnightBus.Azure.Storage` 19.0.0: `UseBlobStorageLockManager` also registers the blob membership,
  which changes which instance runs a singleton processor after an upgrade. Remove the
  `ISingletonMembership` registration to keep the old behaviour. Lock blobs record `LockId`, `HostId`
  and `AcquiredAtUtc` in their metadata, `LockId` replacing the unused `FunctionInstance`. A
  `SingletonOptions.LockDuration` outside the 15 to 60 seconds a blob lease allows now fails the host
  start instead of every attempt to take a lock. The queue receiver drains.
- `KnightBus.Azure.ServiceBus` 25.0.0: the queue and topic receivers drain, see its changelog.
- `KnightBus.Redis` 18.0.0 and `KnightBus.PostgreSql` 6.0.0: the receivers drain.
- `KnightBus.Nats` 8.0.0: the new signature; the receiver stops on either token, as before.

### KnightBus.PostgreSql 5.0.0
* **Breaking:** the `PostgresMessageStateHandler` constructor no longer takes the unused
  `npgsqlDataSource` and `serializer` parameters
* The message pump no longer holds a pooled connection while prefetched messages wait for a free
  handler. The fetched batch is read in full and the connection returned before messages are handed
  out, so handlers no longer compete with the fetch for the pool to complete their messages.

# 2026-10-13

### Service Bus integration tests on the emulator
`KnightBus.Azure.ServiceBus` gets an integration suite, `KnightBus.Azure.ServiceBus.Tests.Integration`,
that runs on the Service Bus emulator through Testcontainers, so the transport can be tested
without an Azure namespace. It covers sending, publishing, scheduling, settlement through the shared
message state handler suite, the queue and subscription managers, and a host that processes and
dead-letters messages. Creating missing entities is not covered: the administration client shares the
data-plane connection string and cannot reach the emulator's management port. No package versions
change; `KnightBus.Azure.ServiceBus` only gains an `InternalsVisibleTo` for the suite.

# 2026-10-08

### Singleton lock holder stops when the lease can no longer be renewed
`KnightBus.Azure.Storage` 18.3.1. `BlobLockHandle` kept reporting a renewal as a transient failure
for as long as the storage service returned 5xx errors, so a holder whose lease had already expired
kept processing while another instance could take the lock. Once the lease period has passed since
the last successful renewal the handle now throws, which cancels the singleton scope and releases the
receiver.

# 2026-10-06

### Test suites moved to AwesomeAssertions
Every test project now uses `AwesomeAssertions` 9.6.0, the Apache-2.0 fork of FluentAssertions, in
place of `FluentAssertions` 7.x. This removes the `[7.2.0,8.0.0)` pin that guarded against the
FluentAssertions v8 licence change. The test projects are all `IsPackable=false`, so no published
package changes.

# 2026-09-14
Fixed SQL injection through topic names in the PostgreSQL management transport. Topic names reached
string-concatenated table identifiers without passing the `PostgresQueueName` allow-list, so a caller
that controls the topic name (for example a management API exposing it as a route segment) could
break out of the identifier and run arbitrary SQL.

### KnightBus.PostgreSql 4.4.0
* `PostgresQueueName` now rejects empty names and gained `TryCreate`
### KnightBus.PostgreSql.Management 5.0.0
* **Breaking:** the `topic` parameters on `PostgresManagementClient` and the `PostgresSubscriptionManager`
  constructor take `PostgresQueueName` instead of `string`, so the type system enforces validation
* `PostgresTopicManager.Get` validates the topic name and throws `ArgumentException` for invalid names
* `PostgresTopicManager.List` skips tables whose names KnightBus could not have created
### KnightBus.PostgreSql.Management.Extensions.Azure 4.0.0
* Bump version to pick up the fix

# 2026-08-28

### KnightBus.Schedule 15.3.1
* Fixed: when multiple processors implemented `IProcessSchedule<T>` for the same schedule, every trigger executed only the last-registered processor (once per registration) and the others never ran. Each scheduled job now resolves the specific processor it was created for

# 2026-08-27

### KnightBus.PostgreSql 4.2.0
* `PostgresMessageStateHandler` implements `IMessageLockHandler<T>`, so `ExtendMessageLockDurationMiddleware` renews message locks on this transport and `IExtendMessageLockTimeout` settings are now supported here. A renewal pushes `visibility_timeout` forward and only applies while the consumer still holds the row; once another consumer has fetched it, the renewal is a no-op
* The fetch lock is passed to the queue client as a `TimeSpan` instead of whole seconds, so a fractional `MessageLockTimeout` or `ExtensionDuration` no longer truncates — a value under one second used to become a zero-second lock. `PostgresBaseClient.GetMessagesAsync` gained a `TimeSpan` overload; the `int` one remains

### Dependency sweep
Every centrally managed dependency moved to its current release. No API changed; what changed for
consumers is the minimum version each package resolves against, so the twelve packages holding a
direct reference to something that moved get a minor bump: `KnightBus.Core` 18.4.0, `KnightBus.Host`
18.3.0, `KnightBus.Azure.ServiceBus` 24.2.0, `KnightBus.Azure.Storage` 18.3.0, `KnightBus.Redis`
17.2.0, `KnightBus.SqlServer` 17.2.0, `KnightBus.PostgreSql` 4.3.0, `KnightBus.PostgreSql.Management`
4.2.0, `KnightBus.PostgreSql.Extensions.Azure` 2.1.0, `KnightBus.Schedule` 15.3.0,
`KnightBus.NewRelic` 13.2.0 and `KnightBus.OpenTelemetry` 1.0.0-alpha4.

`KnightBus.PostgreSql` goes to 4.3.0 rather than 4.2.0: the lock-extension release above already
published 4.2.0 with the previous Npgsql floor, and CI pushes with `--skip-duplicate`, so reusing
that version would drop the new floor silently.

The remaining fourteen packages are unchanged and not republished. `KnightBus.ApplicationInsights`,
`KnightBus.Nats` and `KnightBus.Newtonsoft` were already on the current version of everything they
reference; the `.Messages` and `.Management` satellites have no package references of their own, and
the floors their published nuspecs already declare still resolve against the new versions.

* Runtime packages, pinned per target framework: `Microsoft.Extensions.*` and `System.Text.Json` to
  9.0.19 on `net9.0` and 10.0.11 on `net10.0`; `Npgsql` and `Npgsql.DependencyInjection` to 9.0.5 and
  10.0.3
* `Azure.Identity` 1.21.0, `Azure.Storage.Blobs` 12.29.2, `Azure.Storage.Queues` 12.27.1,
  `Azure.Messaging.ServiceBus` 7.20.2, `Quartz` 3.19.1, `NewRelic.Agent.Api` 10.54.0 and the
  OpenTelemetry family 1.18.0
* **Held back deliberately.** `StackExchange.Redis` stays on 2.x (2.13.17): 3.x mirrors the 2.13.17
  API, but it defaults to RESP3 and would raise the floor in `KnightBus.Redis`, forcing every
  consumer off 2.x — that belongs in its own major release. `Microsoft.Data.SqlClient` stays on the
  6.1 LTS line (6.1.6) rather than 7.0.2, which is short-term support. `FluentAssertions` keeps its
  `[7.2.0,8.0.0)` range, the guard against the v8 licence change
* `PostgresAzureConfiguration.TokenCredential` now defaults to
  `new ManagedIdentityCredential(ManagedIdentityId.SystemAssigned)`; Azure.Identity 1.21.0 obsoleted
  the constructor the old default resolved to. Same system-assigned identity, spelled explicitly
* Twelve security advisories against transitive test dependencies are gone — `MessagePack` 2.5.192
  (two high, nine moderate) reached the build through `Microsoft.NET.Test.Sdk`, now 18.9.0, and
  `SSH.NET` 2024.2.0 (one high) through Testcontainers, now 4.14.0. Both were confined to the test
  suites and the Aspire sample, all of which are `IsPackable=false`, so no published package ever
  carried them

### Nullable reference types enabled across all packages
All public APIs now carry nullability annotations; the signatures themselves are unchanged. Released
as a minor bump for the seventeen packages whose compiled surface changed: `KnightBus.Core` 18.3.0,
`KnightBus.Core.Management` 18.3.0, `KnightBus.Messages` 7.3.0, `KnightBus.Host` 18.2.0,
`KnightBus.Azure.ServiceBus` 24.1.0, `KnightBus.Azure.ServiceBus.Management` 4.2.0,
`KnightBus.Azure.Storage` 18.2.0, `KnightBus.Azure.Storage.Management` 4.2.0, `KnightBus.Redis`
17.1.0, `KnightBus.Redis.Management` 3.2.0, `KnightBus.PostgreSql` 4.1.0, `KnightBus.Nats` 7.1.0,
`KnightBus.SqlServer` 17.1.0, `KnightBus.Schedule` 15.2.0, `KnightBus.Newtonsoft` 5.2.0,
`KnightBus.ApplicationInsights` 14.1.0 and `KnightBus.NewRelic` 13.1.0.

The other nine packages are byte-for-byte unchanged and are not republished. The four PostgreSql
satellites, `KnightBus.Nats.Messages` and `KnightBus.OpenTelemetry` were already annotated, so
inheriting the setting from `Directory.Build.props` compiles them identically;
`KnightBus.Azure.ServiceBus.Messages`, `KnightBus.Azure.Storage.Messages` and
`KnightBus.Redis.Messages` hold only marker interfaces, which have nothing to annotate.
* Consumers with nullable enabled that implement the extension points get new warnings until they
  match the annotations: `ICommandWithAttachment.Attachment` is now `IMessageAttachment?` (CS8767)
  and `ISingletonLockManager.TryLockAsync` now returns `Task<ISingletonLockHandle?>` (CS8613) —
  the null contracts were always there, the types now say so
* Fixed in `KnightBus.Azure.Storage`: `BlobSagaStore.Create` returned saga data without a
  `ConcurrencyStamp` when it had to create the blob container first (the first saga in a fresh
  storage account), which silently disabled optimistic concurrency for that saga instance until
  its next update
* Misconfiguration now fails fast instead of deep inside a client library: a missing
  `ConnectionString` throws `InvalidOperationException` when the Redis/Postgres client is built,
  and the channel factories throw `InvalidOperationException` if a receiver cannot be constructed

# 2026-08-25

### KnightBus.Redis 17.0.0
**Breaking:** the Redis attachment provider is removed. Redis holds its whole dataset in memory, which is the wrong place for a payload large enough to need an attachment.
* Removed `UseRedisAttachments()`, `RedisAttachmentProvider` and `RedisQueueConventions.GetAttachmentMetadataKey`/`GetAttachmentBinaryKey`. Switch to `UseBlobStorageAttachments()` from `KnightBus.Azure.Storage`; the Redis transport itself is unchanged, only where the attachment bytes land differs
* Drain the queues before upgrading. An in-flight message whose attachment id points at `{queue}:msg:{id}:attachment:*` will not resolve once the host reads from Blob Storage. Leftover keys can be removed with `SCAN` over `*:attachment:metadata` and `*:attachment:binary`

### Repository restructure
No package changed for consumers. The published package ids and versions are identical to what
`master` produced before this change, and the packaged file lists are byte-for-byte the same; only
where the sources live has moved. Two assemblies differ in metadata only: `KnightBus.Core` and
`KnightBus.Schedule` each dropped an `InternalsVisibleTo` naming a test project that does not exist.
* Projects moved from the merged-multi-repo layout (`knightbus/` plus eleven `knightbus-*` folders)
  into `src/`, `tests/` and `samples/`. `KnightBus.slnx` keeps the grouping in solution folders
* The sample applications were renamed `KnightBus.Examples.*` to `KnightBus.Samples.*`. They are not
  published packages
* Package versions are now managed centrally in `Directory.Packages.props`. Two dependencies that
  had drifted were unified: `Azure.Identity` to 1.17.1 in `KnightBus.PostgreSql.Extensions.Azure`,
  and `Microsoft.Extensions.Hosting` to 10.0.0 in the ServiceBus producer sample. The
  `Azure.Identity` bump pulls newer transitive dependencies into the two Azure extension packages —
  `Microsoft.IdentityModel.Abstractions` 6.35.0 to 8.14.0, `Microsoft.Identity.Client` 4.76.0 to
  4.78.0, `Azure.Core` 1.49.0 to 1.50.0, `System.ClientModel` 1.7.0 to 1.8.0. None of these appear
  in a nuspec, so what consumers resolve is unchanged
* Settings shared by the test projects moved to `tests/Directory.Build.props` and
  `tests/Directory.Build.targets`
* Fixed: the pre-release workflow decided what to publish by diffing `<Version>` lines, which
  treats a moved project file as a version bump on every package. It now matches projects by file
  name and compares the declared versions against the branch point
* Fixed: `KnightBus.OpenTelemetry` was the one package whose `<Version>` omitted
  `$(VersionSuffix)`, so a pre-release run silently dropped the suffix and would have pushed the
  real `1.0.0-alpha3` to NuGet. Pre-release builds are now `1.0.0-alpha3-alpha-<sha>`. The released
  version is unchanged
* Added `CONTRIBUTING.md`, `SECURITY.md`, `CODE_OF_CONDUCT.md`, issue and pull request templates,
  and a dependabot configuration. The pre-commit hook moved to `.githooks/`, installed with
  `git config core.hooksPath .githooks`
* The brand icon is spelled `knightbus-64.png` rather than `knighbus-64.png`, matching the logo
  files beside it. It is the `PackageIcon` for every package and the documentation favicon; nothing
  was broken before, every reference pointed at the misspelled name consistently

### KnightBus.PostgreSql 4.0.0
* PostgresBus now runs message pre-processors on send, schedule and publish, storing the returned properties in the `properties` column. Attachments and outgoing distributed tracing now work on this transport
* `publish_events` gained a three-argument overload carrying properties; the two-argument overload is kept for older publishers. A publisher that finds the new overload missing creates it and retries, which requires DDL rights on the knightbus schema — roles without them can create it up front via `QueueInitializer.InitPublishFunction`
* Breaking: the PostgresBus constructor takes `IEnumerable<IMessagePreProcessor>`. No change needed when resolving `IPostgresBus` through DI
* Fixed: ScheduleAsync with a fractional-second delay no longer fails under comma-decimal cultures for batches under 50 messages; the delay is now a typed interval parameter

### KnightBus.Redis 16.0.0
* Breaking: sagas are stored as Redis hashes with `data` and `stamp` fields instead of strings, under the same `sagas:{partitionKey}:{id}` key. 16.x fails with `WRONGTYPE` on every 15.x saga key, so delete `sagas:*` (with `SCAN`, not `KEYS`) before upgrading; draining alone is not enough, because a 15.x saga that was updated and never completed has no expiry. Do not roll back to 15.x with 16.x sagas in place — 15.x silently drops start messages for them and overwrites them on update
* `RedisSagaStore` detects concurrent writes: `Create` and `GetSaga` return a `ConcurrencyStamp`, and `Update`/`Complete` throw `SagaDataConflictException` when the stamp no longer matches. A null or empty stamp still writes or deletes unconditionally
* Updating a saga no longer clears its TTL; the expiry set by `Create` is kept until the saga completes or expires
* `Create`, `Update` and `Complete` run as single atomic Lua scripts and `Delete` is a single `DEL`, removing the read-then-delete race. The server must allow `EVAL`, `EVALSHA` and `SCRIPT LOAD`
* Saga methods validate the partition key, id and TTL and honour an already-cancelled `CancellationToken` before talking to Redis
* Added `RedisQueueConventions.GetSagaKey`

# 2026-08-24

### KnightBus.Azure.Storage 18.1.0
* Attachment compression and decompression now stream instead of buffering the whole attachment in memory; compressed results up to 4 MB are still buffered and sent as a single request
* Compressed attachments keep their uncompressed `Length` via blob metadata; their `Stream` is now read-forward only (`CanSeek` is `false`). `Length` is `0` for attachments from non-seekable sources and for compressed attachments stored by older versions
* The attachment container is created up front on the first upload per container per provider, instead of on a failed upload; a container deleted afterwards is recreated and the upload retried once

# 2025-12-19

### KnightBus.Core.Management 18.1.0
* Added CancelScheduledMessage to IQueueMessageSender
### KnightBus.Azure.ServiceBus.Management 3.1.0
### KnightBus.Azure.Storage.Management 3.1.0
### KnightBus.PostgeSql.Management 3.1.0
### KnightBus.PostgeSql.Management.Extensions 2.1.0
### KnightBus.Redis.Management 2.1.0
* Bump version and implement CancelScheduledMessage where applicable

# 2025-12-19
Added better support for scheduled messages, including ability to peek scheduled messages and cancel them by sequence number.

**Note:** Only ServiceBus supports cancelling scheduled messages

### KnightBus.Core.Management 18.0.0
* Added PeekScheduled method to IQueueManager
* Added optional property SequenceNumber to QueueMessage
### KnightBus.Azure.ServiceBus 23.0.0
* ScheduleAsync methods now returns corresponding sequence number(s)
* Added CancelScheduledAsync method to cancel scheduled messages by sequence number(s)
### KnightBus.Azure.ServiceBus.Management 3.0.0
### KnightBus.Azure.Storage.Management 3.0.0
### KnightBus.PostgeSql.Management 3.0.0
### KnightBus.PostgeSql.Management.Extensions 2.0.0
### KnightBus.Redis.Management 2.0.0
* Bump version and implement PeekScheduled where applicable

# 2025-04-08
Add support for metadata on message attachments

### KnightBus.Core 17.1.0
### KnightBus.Messages 7.1.0
### KnightBus.Redis 14.1.0
### KnightBus.Azure.Storage 17.1.0

## 2025-03-28
Upgraded to .net 9. All packages now target net9.0

### Deleted packages
The following packages was never used and has been removed:
* KnightBus.MessagePack
* KnightBus.ProtoBufNet

## 2024-01-03
* Added pre processors of messages before they are sent
* Converter Attachments to using a pre processor
* Added support for distributed tracing using a pre processor
* Updated external dependencies
### KnightBus.Azure.ServiceBus 20.0.0
### KnightBus.Azure.Storage 15.0.0
### KnightBus.Nats 4.0.0
### KnightBus.Redis 11.0.0
### KnightBus.Core 15.1.0
### KnightBus.NewRelic 10.0.0

## 2023-04-24

### KnightBus.Azure.ServiceBus 18.1.0
### KnightBus.Azure.Storage 13.1.0
### KnightBus.Azure.Redis 9.1.0
### KnightBus.MessagePack 3.1.0
### KnightBus.Newtonsoft 3.1.0
### KnightBus.ProtoBufNet 4.1.0
### KnightBus.Schedule 11.1.0
### KnightBus.SqlServer 13.1.0
* Bump packages

## 2022-12-05

### KnightBus.Core 14.0.0
* Removed ConsoleWriter

### KnightBus.Host 14.0.1
* Use ILogger instead of ConsoleWriter

### KnightBus.Schedule 11.0.0
* Use ILogger instead of ConsoleWriter
* Changed ctor for SchedulingPlugin

## 2022-11-08

### KnightBus.*

#### Multiple major breaking changes
* Replaced all DI with Microsoft.Abstractions
* Replaced all Logging with Microsoft.Abstractions
* Removed packages:
  * KnightBus.Serilog
  * KnightBus.SimpleInjector
  * KnightBus.Microsoft.DependencyInjection

## 2021-12-21

### KnightBus.SqlServer 9.0.0

* Change target framework from net5.0 -> net6.0

### KnightBus.SimpleInjector 11.0.0

* Change target framework from net5.0 -> net6.0

### KnightBus.Serilog 9.0.0

* Change target framework from net5.0 -> net6.0

### KnightBus.Schedule 8.0.0

* Change target framework from net5.0 -> net6.0

### KnightBus.ProtobufNet 3.0.0

* Change target framework from net5.0 -> net6.0

### KnightBus.Netwonsoft 2.0.0

* Change target framework from net5.0 -> net6.0

### KnightBus.NewRelic 5.0.0

* Change target framework from net5.0 -> net6.0

### KnightBus.Microsoft.DependencyInjection 11.0.0

* Change target framework from net5.0 -> net6.0

### KnightBus.Messages 5.0.0

* Change target framework from net5.0 -> net6.0

### KnightBus.MessagePack 2.0.0

* Change target framework from net5.0 -> net6.0

### KnightBus.Host 12.0.0

* Change target framework from net5.0 -> net6.0

### KnightBus.Core 11.0.0

* Change target framework from net5.0 -> net6.0

### KnightBus.ApplicationInsights 8.0.0

* Change target framework from net5.0 -> net6.0

### KnightBus.Redis.Messages 4.0.0

* Change target framework from net5.0 -> net6.0

### KnightBus.Redis 7.0.0

* Change target framework from net5.0 -> net6.0

### KnightBus.Azure.Storage.Messages 4.0.0

* Change target framework from net5.0 -> net6.0

### KnightBus.Azure.Storage 11.0.0

* Change target framework from net5.0 -> net6.0

### KnightBus.Azure.ServiceBus.Messages 4.0.0

* Change target framework from net5.0 -> net6.0

### KnightBus.Azure.ServiceBus 14.0.0

* Change target framework from net5.0 -> net6.0

### 

## 2021-05-05

### KnightBus.Azure.ServiceBus 13.3.0

* Add batch `ScheduleAsync<T>(IEnumerable<T>, TimeSpan, CancellationToken)`

## 2021-05-04

### KnightBus.Azure.ServiceBus 13.2.0

* Add batch `PublishEventsAsync<T>(IEnumerable<T>, CancellationToken)`

## 2021-05-03

### KnightBus.Azure.ServiceBus 13.1.0

* Use Service Bus internal framework for making sure batches of messages do not exceed maximum batch size

### KnightBus.Azure.ServiceBus 13.0.0

* Change IList<T> -> IEnumerable<T> for SendAsync

## 2021-04-06

### KnightBus.Core 9.0.0

 * Switch to Microsoft json serialization and remove Newtonsoft
 * Change interface for serialization to support binary
 * Add support for protobuf-net
 * Add support for marking messages with serialization format.

### KnightBus.ProtobufNet 1.0.0

 * Initial release

## 2021-03-25

### KnightBus.Azure.ServiceBus 10.0.0

 * Updated to the new Azure.Messaging.ServiceBus package
 * Removed internal retry mechanism for ServiceBus
 * Removed custom code for handling graceful shutdown since it's now build into the SDK

### KnightBus.Azure.Storage 8.0.0

 * Removed support for TableStorage
 * Updated to the new Azure.Storage.Blobs and Azure.Storage.Queues packages

## 2020-11-09

### KnightBus.Core 8.3.2

* (bugfix) Register mappings from assembly before adding assembly to list of mapped assemblies. This solves a race condition where we would try to get a message mapping before it was mapped through the assembly.
* (bugfix) Remove loop of types that had duplicate entries of IMessageMapping. This was due to an old auto-refactoring by Resharper.

## 2020-11-06

### KnightBus.SqlServer 6.0.0

* (breaking) Dropped support for .NET461 as `<TargetFramework>`

### KnightBus.Azure.ServiceBus 7.0.0

* (breaking) Dropped support for .NET461 as `<TargetFramework>`

### KnightBus.Host 9.0.0

* (breaking) Dropped support for .NET461 as `<TargetFramework>`

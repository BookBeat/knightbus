using AwesomeAssertions;
using KnightBus.Core;
using KnightBus.Messages;
using KnightBus.PostgreSql.Management;
using KnightBus.PostgreSql.Messages;
using NUnit.Framework;

namespace KnightBus.PostgreSql.Tests.Integration.SharedTables;

[TestFixture]
public class MigrationTests
{
    private static readonly PostgresQueueName Queue = PostgresQueueName.Create(
        AutoMessageMapper.GetQueueName<MigrationCommand>()
    );
    private static readonly PostgresQueueName Topic = PostgresQueueName.Create(
        AutoMessageMapper.GetQueueName<MigrationEvent>()
    );
    private static readonly MigrationEventSubscription Moved = new("moved");
    private static readonly MigrationEventSubscription NotMoved = new("not_moved");
    private static readonly MigrationEventSubscription CollidingA = new(
        "colliding_" + new string('x', 60) + "_a"
    );
    private static readonly MigrationEventSubscription CollidingB = new(
        "colliding_" + new string('x', 60) + "_b"
    );

    private static readonly PostgresConfiguration TablePerQueue = Shared.Configuration(
        PostgresStorageLayout.TablePerQueue
    );

    [SetUp]
    [TearDown]
    public async Task CleanUp()
    {
        //The old layout may not exist yet, or have been dropped by the migrator
        await PostgresSetup
            .DataSource.CreateCommand(
                $"""
                DROP TABLE IF EXISTS knightbus.q_{Queue}, knightbus.dlq_{Queue};
                DO $$ BEGIN
                    IF to_regclass('knightbus.metadata') IS NOT NULL THEN
                        DELETE FROM knightbus.metadata WHERE queue_name = '{Queue}';
                    END IF;
                END $$;
                """
            )
            .ExecuteNonQueryAsync();
        foreach (var subscription in new[] { Moved, NotMoved, CollidingA })
        {
            await PostgresSetup
                .DataSource.CreateCommand(
                    $"DROP TABLE IF EXISTS knightbus.s_{Topic}_{subscription.Name}, knightbus.dlq_{Topic}_{subscription.Name}"
                )
                .ExecuteNonQueryAsync();
        }
        await PostgresSetup
            .DataSource.CreateCommand($"DROP TABLE IF EXISTS knightbus.t_{Topic}")
            .ExecuteNonQueryAsync();

        var shared = Shared.ManagementClient();
        await shared.DeleteQueue(Queue, default);
        foreach (var subscription in await shared.ListSubscriptions(Topic, default))
        {
            await shared.DeleteSubscription(
                Topic,
                PostgresQueueName.Create(subscription.Name),
                default
            );
        }
    }

    private static PostgresBus Bus(PostgresStorageLayout layout) => Shared.Bus(layout);

    private static IPostgresQueueClient<MigrationCommand> MigratingQueueClient() =>
        new PostgresMigratingQueueClient<MigrationCommand>(
            new PostgresQueueClient<MigrationCommand>(
                PostgresSetup.DataSource,
                new MicrosoftJsonSerializer()
            ),
            new PostgresSharedQueueClient<MigrationCommand>(
                PostgresSetup.DataSource,
                new MicrosoftJsonSerializer()
            )
        );

    private static async Task<long> Count(string table)
    {
        await using var command = PostgresSetup.DataSource.CreateCommand(
            $"SELECT COUNT(*) FROM knightbus.{table}"
        );
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private static async Task<bool> TableExists(string table)
    {
        await using var command = PostgresSetup.DataSource.CreateCommand(
            "SELECT to_regclass($1) IS NOT NULL"
        );
        command.Parameters.AddWithValue($"knightbus.{table}");
        return (bool)(await command.ExecuteScalarAsync())!;
    }

    [Test]
    public async Task A_migrating_receiver_should_read_both_layouts()
    {
        await QueueInitializer.InitQueue(Queue, PostgresSetup.DataSource);
        await Bus(PostgresStorageLayout.TablePerQueue)
            .SendAsync(new MigrationCommand("old sender"), default);
        await PostgresSharedTables.InitQueue(Queue, PostgresSetup.DataSource);
        await Bus(PostgresStorageLayout.Migrating)
            .SendAsync(new MigrationCommand("migrating sender"), default);

        var client = MigratingQueueClient();
        var messages = await client
            .GetMessagesAsync(10, TimeSpan.FromSeconds(10), default)
            .ToListAsync();
        foreach (var message in messages)
            await client.CompleteAsync(message);

        messages
            .Select(m => m.Message.Value)
            .Should()
            .BeEquivalentTo("old sender", "migrating sender");
        (await Count($"q_{Queue}")).Should().Be(0);
        (await Shared.ManagementClient().GetQueue(Queue, default))
            .ActiveMessagesCount.Should()
            .Be(0);
    }

    [Test]
    public async Task A_migrating_sender_should_use_the_old_layout_until_the_receiver_has_moved()
    {
        await QueueInitializer.InitQueue(Queue, PostgresSetup.DataSource);

        await Bus(PostgresStorageLayout.Migrating)
            .SendAsync(new MigrationCommand("before"), default);
        await PostgresSharedTables.InitQueue(Queue, PostgresSetup.DataSource);
        await Bus(PostgresStorageLayout.Migrating)
            .SendAsync(new MigrationCommand("after"), default);

        (await Count($"q_{Queue}")).Should().Be(1);
        (await Shared.ManagementClient().GetQueue(Queue, default))
            .ActiveMessagesCount.Should()
            .Be(1);
    }

    [Test]
    public async Task A_migrating_publisher_should_deliver_each_subscription_in_the_layout_it_reads()
    {
        await QueueInitializer.InitSubscription(Topic, Name(Moved), PostgresSetup.DataSource);
        await QueueInitializer.InitSubscription(Topic, Name(NotMoved), PostgresSetup.DataSource);
        await PostgresSharedTables.InitSubscription(Topic, Name(Moved), PostgresSetup.DataSource);

        await Bus(PostgresStorageLayout.Migrating)
            .PublishAsync(new MigrationEvent("hello"), default);

        (await Count($"s_{Topic}_{Moved.Name}")).Should().Be(0);
        (await Count($"s_{Topic}_{NotMoved.Name}")).Should().Be(1);
        (await Shared.ManagementClient().GetSubscription(Topic, Name(Moved), default))
            .ActiveMessagesCount.Should()
            .Be(1);
    }

    [Test]
    public async Task A_receiver_should_create_both_layouts_while_migrating()
    {
        var pump = new TestPump(
            Shared.Configuration(PostgresStorageLayout.Migrating),
            MigratingQueueClient()
        );

        await pump.Create(typeof(MigrationCommand));

        (await TableExists($"q_{Queue}")).Should().BeTrue();
        (await Shared.ManagementClient().GetQueue(Queue, default)).Name.Should().Be(Queue.Value);
    }

    [Test]
    public async Task The_migrator_should_move_messages_and_dead_letters_and_leave_those_in_flight()
    {
        //arrange: a queue with a ready, a scheduled, an in-flight and a dead lettered message
        await QueueInitializer.InitQueue(Queue, PostgresSetup.DataSource);
        var oldBus = Bus(PostgresStorageLayout.TablePerQueue);
        var oldClient = new PostgresQueueClient<MigrationCommand>(
            PostgresSetup.DataSource,
            new MicrosoftJsonSerializer()
        );
        await oldBus.SendAsync(new MigrationCommand("dead"), default);
        await oldClient.DeadLetterMessageAsync(
            await oldClient.GetMessagesAsync(1, TimeSpan.FromSeconds(30), default).SingleAsync()
        );
        await oldBus.SendAsync(new MigrationCommand("in flight"), default);
        var inFlight = await oldClient
            .GetMessagesAsync(1, TimeSpan.FromMinutes(5), default)
            .SingleAsync();
        await oldBus.SendAsync(new MigrationCommand("ready"), default);
        await oldBus.ScheduleAsync(
            new MigrationCommand("scheduled"),
            TimeSpan.FromHours(1),
            default
        );

        //and subscriptions, two of which share a table because their names were truncated
        await QueueInitializer.InitSubscription(Topic, Name(Moved), PostgresSetup.DataSource);
        var collidingA = CollidingA;
        var collidingB = CollidingB;
        await QueueInitializer.InitSubscription(Topic, Name(collidingA), PostgresSetup.DataSource);
        await QueueInitializer.InitSubscription(Topic, Name(collidingB), PostgresSetup.DataSource);
        await oldBus.PublishAsync(new MigrationEvent("event"), default);

        //act
        var result = await PostgresStorageMigrator.MigrateAsync(
            PostgresSetup.DataSource,
            new PostgresMigrationOptions { BatchSize = 1 }
        );

        //assert
        //ready and scheduled, the event for one subscription, and two copies of it in the table
        //the colliding subscriptions share, since the event was inserted once for each of them
        result.MessagesMoved.Should().Be(2 + 1 + 2);
        result.DeadLettersMoved.Should().Be(1);
        result.MessagesInFlight.Should().Be(1);
        result.CollidingSubscriptions.Should().Equal($"{Topic}/{collidingB.Name}");

        var management = Shared.ManagementClient();
        var queue = await management.GetQueue(Queue, default);
        queue.ActiveMessagesCount.Should().Be(2);
        queue.DeadLetterMessagesCount.Should().Be(1);
        var newClient = new PostgresSharedQueueClient<MigrationCommand>(
            PostgresSetup.DataSource,
            new MicrosoftJsonSerializer()
        );
        (await newClient.GetMessagesAsync(10, TimeSpan.FromSeconds(10), default).SingleAsync())
            .Message.Value.Should()
            .Be("ready");
        (await newClient.PeekDeadLetterMessagesAsync(10, default).SingleAsync())
            .Message.Value.Should()
            .Be("dead");
        (await management.GetSubscription(Topic, Name(Moved), default))
            .ActiveMessagesCount.Should()
            .Be(1);

        //act: the receiver finishes, every service has moved, and the old tables are dropped
        await oldClient.CompleteAsync(inFlight);
        var dropped = await PostgresStorageMigrator.MigrateAsync(
            PostgresSetup.DataSource,
            new PostgresMigrationOptions { DropTablePerQueueTables = true }
        );

        dropped.MessagesInFlight.Should().Be(0);
        dropped.NonEmptyTables.Should().BeEmpty();
        (await TableExists($"q_{Queue}")).Should().BeFalse();
        (await TableExists($"dlq_{Queue}")).Should().BeFalse();
        (await TableExists($"t_{Topic}")).Should().BeFalse();
        (await TableExists($"s_{Topic}_{Moved.Name}")).Should().BeFalse();
        //metadata itself is dropped once no queue is left in it
        if (await TableExists("metadata"))
            (
                await new PostgresManagementClient(
                    PostgresSetup.DataSource,
                    TablePerQueue
                ).ListQueues(default)
            )
                .Select(q => q.Name)
                .Should()
                .NotContain(Queue.Value);
    }

    [Test]
    public async Task The_migrator_should_not_drop_tables_that_still_have_messages()
    {
        await QueueInitializer.InitQueue(Queue, PostgresSetup.DataSource);
        var oldClient = new PostgresQueueClient<MigrationCommand>(
            PostgresSetup.DataSource,
            new MicrosoftJsonSerializer()
        );
        await Bus(PostgresStorageLayout.TablePerQueue)
            .SendAsync(new MigrationCommand("busy"), default);
        await oldClient.GetMessagesAsync(1, TimeSpan.FromMinutes(5), default).SingleAsync();

        var result = await PostgresStorageMigrator.MigrateAsync(
            PostgresSetup.DataSource,
            new PostgresMigrationOptions { DropTablePerQueueTables = true }
        );

        result.NonEmptyTables.Should().Contain($"knightbus.q_{Queue}");
        (await TableExists($"q_{Queue}")).Should().BeTrue();
    }

    private static PostgresQueueName Name(IEventSubscription subscription) =>
        PostgresQueueName.Create(subscription.Name);

    private class TestPump(
        IPostgresConfiguration configuration,
        IPostgresQueueClient<MigrationCommand> client
    )
        : PostgresMessagePump<MigrationCommand>(
            new KnightBus.Tests.Shared.TestMessageSettings(),
            null,
            client,
            PostgresSetup.DataSource,
            configuration,
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance
        )
    {
        public Task Create(Type messageType) => CreateChannel(messageType);
    }
}

public record MigrationCommand(string Value) : IPostgresCommand;

public class MigrationCommandMapping : IMessageMapping<MigrationCommand>
{
    public string QueueName => "migration_queue";
}

public record MigrationEvent(string Value) : IPostgresEvent;

public class MigrationEventMapping : IMessageMapping<MigrationEvent>
{
    public string QueueName => "migration_topic";
}

public class MigrationEventSubscription(string name) : IEventSubscription<MigrationEvent>
{
    public string Name { get; } = name;
}

using AwesomeAssertions;
using KnightBus.Core;
using KnightBus.Messages;
using KnightBus.PostgreSql.Messages;
using NUnit.Framework;

namespace KnightBus.PostgreSql.Tests.Integration.SharedTables;

[TestFixture]
public class SharedTablesBusTests
{
    private static readonly PostgresQueueName Queue = PostgresQueueName.Create(
        AutoMessageMapper.GetQueueName<SharedCommand>()
    );
    private static readonly PostgresQueueName Topic = PostgresQueueName.Create(
        AutoMessageMapper.GetQueueName<SharedEvent>()
    );

    // Identical for their first 63 bytes, so the table per queue layout truncates
    // s_{topic}_{subscription} for both of them to the same table
    private static readonly SharedEventSubscription First = new(
        "a_very_long_subscription_name_that_does_not_fit_in_an_identifier_first"
    );
    private static readonly SharedEventSubscription Second = new(
        "a_very_long_subscription_name_that_does_not_fit_in_an_identifier_second"
    );

    private PostgresBus _bus = null!;

    [SetUp]
    public async Task SetUp()
    {
        _bus = Shared.Bus();
        await CleanUp();
        await PostgresSharedTables.InitQueue(Queue, PostgresSetup.DataSource);
        await PostgresSharedTables.InitSubscription(Topic, Name(First), PostgresSetup.DataSource);
        await PostgresSharedTables.InitSubscription(Topic, Name(Second), PostgresSetup.DataSource);
    }

    [OneTimeTearDown]
    public async Task CleanUp()
    {
        var management = Shared.ManagementClient();
        await management.DeleteQueue(Queue, default);
        foreach (var subscription in await management.ListSubscriptions(Topic, default))
        {
            await management.DeleteSubscription(
                Topic,
                PostgresQueueName.Create(subscription.Name),
                default
            );
        }
    }

    private static PostgresQueueName Name(IEventSubscription subscription) =>
        PostgresQueueName.Create(subscription.Name);

    private static PostgresSharedQueueClient<SharedCommand> QueueClient() =>
        new(PostgresSetup.DataSource, new MicrosoftJsonSerializer());

    private static PostgresSharedSubscriptionClient<SharedEvent> SubscriptionClient(
        IEventSubscription subscription
    ) => new(PostgresSetup.DataSource, new MicrosoftJsonSerializer(), subscription);

    private static async Task<long> MessageRows()
    {
        await using var command = PostgresSetup.DataSource.CreateCommand(
            $"""
            SELECT COUNT(*) FROM {PostgresSharedTables.MessagesTable} m
            WHERE NOT EXISTS (
                SELECT 1 FROM {PostgresSharedTables.DeliveriesTable} d
                JOIN {PostgresSharedTables.QueuesTable} q ON q.id = d.queue_id
                WHERE d.message_id = m.id AND q.name NOT IN ($1, $2, $3)
            )
            """
        );
        command.Parameters.AddWithValue(Queue.Value);
        command.Parameters.AddWithValue(First.Name);
        command.Parameters.AddWithValue(Second.Name);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private static async Task<long> OrphanedMessages()
    {
        await using var command = PostgresSetup.DataSource.CreateCommand(
            $"""
            SELECT COUNT(*) FROM {PostgresSharedTables.MessagesTable} m
            WHERE NOT EXISTS (SELECT 1 FROM {PostgresSharedTables.DeliveriesTable} d WHERE d.message_id = m.id)
            """
        );
        return (long)(await command.ExecuteScalarAsync())!;
    }

    [Test]
    public async Task Should_send_and_receive_in_order_with_properties()
    {
        var bus = new PostgresBus(
            PostgresSetup.DataSource,
            Shared.Configuration(),
            [new TestPreProcessor()]
        );
        await bus.SendAsync<SharedCommand>([new("first"), new("skip this"), new("third")], default);

        var messages = await QueueClient()
            .GetMessagesAsync(10, TimeSpan.FromSeconds(10), default)
            .ToListAsync();

        messages.Select(m => m.Message.Value).Should().Equal("first", "skip this", "third");
        messages.Should().OnlyContain(m => m.ReadCount == 1);
        messages[0].Properties["trace_id"].Should().Be("first");
        messages[1].Properties.Should().BeEmpty();
    }

    [Test]
    public async Task Should_send_large_batches_in_one_transaction()
    {
        //More than one chunk of 10 000
        await _bus.SendAsync(
            Enumerable.Range(0, 25_000).Select(i => new SharedCommand($"{i}")),
            default
        );

        var queue = await Shared.ManagementClient().GetQueue(Queue, default);
        queue.ActiveMessagesCount.Should().Be(25_000);
    }

    [Test]
    public async Task Should_schedule()
    {
        await _bus.ScheduleAsync(new SharedCommand("later"), TimeSpan.FromSeconds(2), default);

        (await QueueClient().GetMessagesAsync(1, TimeSpan.FromSeconds(10), default).ToListAsync())
            .Should()
            .BeEmpty();
        await Task.Delay(TimeSpan.FromSeconds(2.5));
        (await QueueClient().GetMessagesAsync(1, TimeSpan.FromSeconds(10), default).ToListAsync())
            .Single()
            .Message.Value.Should()
            .Be("later");
    }

    [Test]
    public async Task Should_throw_when_sending_to_a_queue_that_does_not_exist()
    {
        await Shared.ManagementClient().DeleteQueue(Queue, default);

        await _bus.Awaiting(b => b.SendAsync(new SharedCommand("nowhere"), default))
            .Should()
            .ThrowAsync<PostgresQueueNotFoundException>();
        (await OrphanedMessages()).Should().Be(0);
    }

    [Test]
    public async Task Receiving_from_a_queue_that_does_not_exist_should_ask_for_it_to_be_created()
    {
        await Shared.ManagementClient().DeleteQueue(Queue, default);

        await QueueClient()
            .Awaiting(c => c.GetMessagesAsync(1, TimeSpan.Zero, default).ToListAsync().AsTask())
            .Should()
            .ThrowAsync<PostgresQueueNotFoundException>();
    }

    [Test]
    public async Task Should_deliver_to_subscriptions_whose_names_collide_when_truncated()
    {
        await _bus.PublishAsync(new SharedEvent("both"), default);

        var first = await SubscriptionClient(First)
            .GetMessagesAsync(10, TimeSpan.FromSeconds(10), default)
            .ToListAsync();
        var second = await SubscriptionClient(Second)
            .GetMessagesAsync(10, TimeSpan.FromSeconds(10), default)
            .ToListAsync();

        first.Single().Message.Value.Should().Be("both");
        second.Single().Message.Value.Should().Be("both");
        //Stored once and delivered twice
        first.Single().Id.Should().Be(second.Single().Id);
    }

    [Test]
    public async Task Should_keep_an_event_until_every_subscription_has_completed_it()
    {
        await _bus.PublishAsync(new SharedEvent("shared"), default);
        var firstClient = SubscriptionClient(First);
        var secondClient = SubscriptionClient(Second);
        var first = await firstClient
            .GetMessagesAsync(1, TimeSpan.FromSeconds(10), default)
            .SingleAsync();
        var second = await secondClient
            .GetMessagesAsync(1, TimeSpan.FromSeconds(10), default)
            .SingleAsync();

        await firstClient.CompleteAsync(first);
        (await MessageRows()).Should().Be(1);

        await secondClient.CompleteAsync(second);
        (await MessageRows()).Should().Be(0);
    }

    [Test]
    public async Task Should_not_leave_events_behind_when_subscriptions_complete_concurrently()
    {
        var subscriptions = Enumerable
            .Range(0, 8)
            .Select(i => new SharedEventSubscription($"concurrent_{i}"))
            .ToList();
        foreach (var subscription in subscriptions)
            await PostgresSharedTables.InitSubscription(
                Topic,
                Name(subscription),
                PostgresSetup.DataSource
            );

        await _bus.PublishAsync(
            Enumerable.Range(0, 50).Select(i => new SharedEvent($"{i}")),
            default
        );

        //A pool of its own, closed afterwards, so the burst does not leave the shared test pool
        //holding every connection the server allows
        await using var dataSource = new Npgsql.NpgsqlDataSourceBuilder(
            PostgresSetup.ConnectionString + ";Maximum Pool Size=20"
        ).Build();
        await Task.WhenAll(
            subscriptions
                .Concat([First, Second])
                .Select(async subscription =>
                {
                    var client = new PostgresSharedSubscriptionClient<SharedEvent>(
                        dataSource,
                        new MicrosoftJsonSerializer(),
                        subscription
                    );
                    var messages = await client
                        .GetMessagesAsync(50, TimeSpan.FromSeconds(30), default)
                        .ToListAsync();
                    messages.Should().HaveCount(50);
                    await Task.WhenAll(
                        messages.Select(m => Task.Run(() => client.CompleteAsync(m)))
                    );
                })
        );

        (await OrphanedMessages()).Should().Be(0);
        (await MessageRows()).Should().Be(0);
    }

    [Test]
    public async Task Should_keep_errors_and_dead_letters_per_subscription()
    {
        await _bus.PublishAsync(new SharedEvent("failing"), default);
        var firstClient = SubscriptionClient(First);
        var first = await firstClient
            .GetMessagesAsync(1, TimeSpan.FromSeconds(10), default)
            .SingleAsync();

        await firstClient.AbandonByErrorAsync(first, new Exception("boom"));
        var retried = await firstClient
            .GetMessagesAsync(1, TimeSpan.FromSeconds(10), default)
            .SingleAsync();
        await firstClient.DeadLetterMessageAsync(retried);

        retried.ReadCount.Should().Be(2);
        retried.Properties["error_message"].Should().Contain("boom");
        var deadLetter = await firstClient.PeekDeadLetterMessagesAsync(10, default).SingleAsync();
        deadLetter.Message.Value.Should().Be("failing");
        var second = await SubscriptionClient(Second)
            .GetMessagesAsync(1, TimeSpan.FromSeconds(10), default)
            .SingleAsync();
        second.Properties.Should().NotContainKey("error_message");
        second.ReadCount.Should().Be(1);

        //The dead letter keeps the event after the other subscription completes it
        await SubscriptionClient(Second).CompleteAsync(second);
        (await MessageRows()).Should().Be(1);

        var read = await Shared
            .ManagementClient()
            .ReadDeadLettersAsync(Topic, Name(First), 10, default)
            .ToListAsync();
        read.Single().Message["Value"].ToString().Should().Be("failing");
        (await MessageRows()).Should().Be(0);
    }

    [Test]
    public async Task Should_requeue_dead_letters_with_their_sent_properties()
    {
        var bus = new PostgresBus(
            PostgresSetup.DataSource,
            Shared.Configuration(),
            [new TestPreProcessor()]
        );
        await bus.SendAsync(new SharedCommand("again"), default);
        var client = QueueClient();
        var message = await client
            .GetMessagesAsync(1, TimeSpan.FromSeconds(10), default)
            .SingleAsync();
        await client.AbandonByErrorAsync(message, new Exception("boom"));
        message = await client.GetMessagesAsync(1, TimeSpan.FromSeconds(10), default).SingleAsync();
        await client.DeadLetterMessageAsync(message);

        (await Shared.ManagementClient().RequeueDeadLettersAsync(Queue, 10, default))
            .Should()
            .Be(1);

        var requeued = await client
            .GetMessagesAsync(1, TimeSpan.FromSeconds(10), default)
            .SingleAsync();
        requeued.ReadCount.Should().Be(1);
        requeued.Properties.Should().ContainKey("trace_id").And.NotContainKey("error_message");
    }

    [Test]
    public async Task Should_requeue_a_dead_letter_to_its_own_subscription_only()
    {
        var third = new SharedEventSubscription("third");
        await PostgresSharedTables.InitSubscription(Topic, Name(third), PostgresSetup.DataSource);
        await _bus.PublishAsync(new SharedEvent("once"), default);
        var firstClient = SubscriptionClient(First);
        var secondClient = SubscriptionClient(Second);
        var thirdClient = SubscriptionClient(third);
        //First dead letters it, second completes it and third dead letters it too
        await firstClient.DeadLetterMessageAsync(
            await firstClient.GetMessagesAsync(1, TimeSpan.FromSeconds(10), default).SingleAsync()
        );
        await secondClient.CompleteAsync(
            await secondClient.GetMessagesAsync(1, TimeSpan.FromSeconds(10), default).SingleAsync()
        );
        await thirdClient.DeadLetterMessageAsync(
            await thirdClient.GetMessagesAsync(1, TimeSpan.FromSeconds(10), default).SingleAsync()
        );

        var moved = await new Management.PostgresSubscriptionManager(
            Topic,
            Shared.ManagementClient(),
            Shared.Configuration()
        ).MoveDeadLetters(First.Name, 10, default);

        moved.Should().Be(1);
        (await firstClient.GetMessagesAsync(10, TimeSpan.FromSeconds(10), default).SingleAsync())
            .Message.Value.Should()
            .Be("once");
        (await secondClient.GetMessagesAsync(10, TimeSpan.FromSeconds(10), default).ToListAsync())
            .Should()
            .BeEmpty();
        (await thirdClient.GetMessagesAsync(10, TimeSpan.FromSeconds(10), default).ToListAsync())
            .Should()
            .BeEmpty();
        (await thirdClient.PeekDeadLetterMessagesAsync(10, default).ToListAsync())
            .Should()
            .ContainSingle();
        var management = Shared.ManagementClient();
        (await management.GetSubscription(Topic, Name(Second), default))
            .ActiveMessagesCount.Should()
            .Be(0);
        (await management.GetSubscription(Topic, Name(third), default))
            .DeadLetterMessagesCount.Should()
            .Be(1);
    }

    [Test]
    public async Task Should_store_nothing_when_publishing_to_a_topic_without_subscriptions()
    {
        await CleanUp();

        await _bus.PublishAsync(new SharedEvent("unheard"), default);

        (await OrphanedMessages()).Should().Be(0);
    }

    [Test]
    public async Task Should_delete_a_subscription_without_touching_the_others()
    {
        await _bus.PublishAsync(new SharedEvent("kept"), default);

        await Shared.ManagementClient().DeleteSubscription(Topic, Name(First), default);

        (await Shared.ManagementClient().ListSubscriptions(Topic, default))
            .Select(s => s.Name)
            .Should()
            .Equal(Second.Name);
        (
            await SubscriptionClient(Second)
                .GetMessagesAsync(1, TimeSpan.FromSeconds(10), default)
                .SingleAsync()
        )
            .Message.Value.Should()
            .Be("kept");
        (await MessageRows()).Should().Be(1);
    }

    [Test]
    public async Task Maintenance_should_vacuum_and_delete_orphaned_messages()
    {
        await using (
            var orphan = PostgresSetup.DataSource.CreateCommand(
                $"INSERT INTO {PostgresSharedTables.MessagesTable} (message) VALUES ('{{}}')"
            )
        )
            await orphan.ExecuteNonQueryAsync();
        var management = Shared.ManagementClient();

        (await management.DeleteOrphanedMessagesAsync(default)).Should().Be(1);
        await management.Awaiting(m => m.VacuumAsync(default)).Should().NotThrowAsync();
        (await OrphanedMessages()).Should().Be(0);
    }

    [Test]
    public async Task Should_list_topics_and_queues_with_their_counts()
    {
        await _bus.SendAsync<SharedCommand>([new("a"), new("b")], default);
        var client = QueueClient();
        await client.DeadLetterMessageAsync(
            await client.GetMessagesAsync(1, TimeSpan.FromSeconds(10), default).SingleAsync()
        );

        var management = Shared.ManagementClient();
        (await management.ListTopics(default)).Select(t => t.Name).Should().Contain(Topic.Value);
        var queue = (await management.ListQueues(default)).Single(q => q.Name == Queue.Value);
        queue.ActiveMessagesCount.Should().Be(1);
        queue.DeadLetterMessagesCount.Should().Be(1);
    }
}

public record SharedCommand(string Value) : IPostgresCommand;

public class SharedCommandMapping : IMessageMapping<SharedCommand>
{
    public string QueueName => "shared_tables_queue";
}

public record SharedEvent(string Value) : IPostgresEvent;

public class SharedEventMapping : IMessageMapping<SharedEvent>
{
    public string QueueName => "shared_tables_topic";
}

public class SharedEventSubscription(string name) : IEventSubscription<SharedEvent>
{
    public string Name { get; } = name;
}

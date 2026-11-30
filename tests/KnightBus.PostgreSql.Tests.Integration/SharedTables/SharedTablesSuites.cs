using AwesomeAssertions;
using KnightBus.Core;
using KnightBus.Core.Management;
using KnightBus.PostgreSql.Management;
using KnightBus.Shared.Tests.Integration;
using NUnit.Framework;

namespace KnightBus.PostgreSql.Tests.Integration.SharedTables;

/// <summary>
/// The suites every layout has to pass, run against <see cref="PostgresStorageLayout.SharedTables"/>
/// </summary>
internal static class Shared
{
    public static PostgresConfiguration Configuration(
        PostgresStorageLayout layout = PostgresStorageLayout.SharedTables
    ) => new() { MessageSerializer = new MicrosoftJsonSerializer(), StorageLayout = layout };

    public static PostgresManagementClient ManagementClient() =>
        new(PostgresSetup.DataSource, Configuration());

    public static PostgresBus Bus(
        PostgresStorageLayout layout = PostgresStorageLayout.SharedTables
    ) => new(PostgresSetup.DataSource, Configuration(layout), []);

    public static readonly PostgresQueueName Queue = PostgresQueueName.Create(
        AutoMessageMapper.GetQueueName<PostgresTestCommand>()
    );

    public static readonly PostgresQueueName Topic = PostgresQueueName.Create(
        AutoMessageMapper.GetQueueName<PostgresTestEvent>()
    );

    public static readonly PostgresQueueName Subscription = PostgresQueueName.Create(
        new PostgresTestEventSubscription().Name
    );
}

[TestFixture]
public class SharedTablesChannelReceiverTests : ChannelReceiverTests
{
    public override async Task Setup()
    {
        await DeleteQueue();
        await PostgresSharedTables.InitQueue(Shared.Queue, PostgresSetup.DataSource);
    }

    [OneTimeTearDown]
    public Task DeleteQueue() => Shared.ManagementClient().DeleteQueue(Shared.Queue, default);

    protected override Task SendMessage(string message) =>
        Shared.Bus().SendAsync(new PostgresTestCommand(message), default);

    protected override IChannelReceiver CreateReceiver(IMessageProcessor processor) =>
        new PostgresChannelReceiver<PostgresTestCommand>(
            PostgresSetup.DataSource,
            processor,
            Settings,
            HostConfiguration,
            new MicrosoftJsonSerializer(),
            Shared.Configuration()
        );
}

[TestFixture]
public class SharedTablesSubscriptionChannelReceiverTests : ChannelReceiverTests
{
    public override async Task Setup()
    {
        await DeleteSubscription();
        await PostgresSharedTables.InitSubscription(
            Shared.Topic,
            Shared.Subscription,
            PostgresSetup.DataSource
        );
    }

    [OneTimeTearDown]
    public Task DeleteSubscription() =>
        Shared.ManagementClient().DeleteSubscription(Shared.Topic, Shared.Subscription, default);

    protected override Task SendMessage(string message) =>
        Shared.Bus().PublishAsync(new PostgresTestEvent(message), default);

    protected override IChannelReceiver CreateReceiver(IMessageProcessor processor) =>
        new PostgresSubscriptionChannelReceiver<PostgresTestEvent>(
            PostgresSetup.DataSource,
            processor,
            new PostgresTestEventSubscription(),
            Settings,
            HostConfiguration,
            new MicrosoftJsonSerializer(),
            Shared.Configuration()
        );
}

[TestFixture]
public class SharedTablesQueueManagerTests : QueueManagerTests<PostgresTestCommand>
{
    private PostgresSharedQueueClient<PostgresTestCommand> _client = null!;

    public override async Task Setup()
    {
        _client = new PostgresSharedQueueClient<PostgresTestCommand>(
            PostgresSetup.DataSource,
            new MicrosoftJsonSerializer()
        );
        QueueManager = new PostgresQueueManager(Shared.ManagementClient(), Shared.Configuration());
        QueueType = QueueType.Queue;
        await PostgresSharedTables.EnsureSchemaAsync(PostgresSetup.DataSource);
        await CleanUp();
    }

    [OneTimeTearDown]
    public Task CleanUp() => DeleteAll(QueueManager);

    internal static async Task DeleteAll(IQueueManager manager)
    {
        foreach (var queue in await manager.List(default))
        {
            await manager.Delete(queue.Name, default);
        }
    }

    public override async Task<string> CreateQueue()
    {
        var name = Guid.NewGuid().ToString("N");
        await PostgresSharedTables.InitQueue(
            PostgresQueueName.Create(name),
            PostgresSetup.DataSource
        );
        return name;
    }

    public override async Task<string> SendMessage(string message)
    {
        await PostgresSharedTables.InitQueue(Shared.Queue, PostgresSetup.DataSource);
        await Shared.Bus().SendAsync(new PostgresTestCommand(message), default);
        return Shared.Queue.Value;
    }

    public override async Task<IMessageStateHandler<PostgresTestCommand>> GetMessageStateHandler(
        string queueName
    )
    {
        var message = await _client
            .GetMessagesAsync(1, TimeSpan.FromSeconds(10), default)
            .FirstAsync();
        return new PostgresMessageStateHandler<PostgresTestCommand>(_client, message, 5, null!);
    }
}

[TestFixture]
public class SharedTablesSubscriptionManagerTests : QueueManagerTests<PostgresTestEvent>
{
    private PostgresSharedSubscriptionClient<PostgresTestEvent> _client = null!;

    public override async Task Setup()
    {
        _client = new PostgresSharedSubscriptionClient<PostgresTestEvent>(
            PostgresSetup.DataSource,
            new MicrosoftJsonSerializer(),
            new PostgresTestEventSubscription()
        );
        QueueManager = new PostgresSubscriptionManager(
            Shared.Topic,
            Shared.ManagementClient(),
            Shared.Configuration()
        );
        QueueType = QueueType.Subscription;
        await PostgresSharedTables.EnsureSchemaAsync(PostgresSetup.DataSource);
        await CleanUp();
    }

    [OneTimeTearDown]
    public Task CleanUp() => SharedTablesQueueManagerTests.DeleteAll(QueueManager);

    public override async Task<string> CreateQueue()
    {
        var name = Guid.NewGuid().ToString("N");
        await PostgresSharedTables.InitSubscription(
            Shared.Topic,
            PostgresQueueName.Create(name),
            PostgresSetup.DataSource
        );
        return name;
    }

    public override async Task<string> SendMessage(string message)
    {
        await PostgresSharedTables.InitSubscription(
            Shared.Topic,
            Shared.Subscription,
            PostgresSetup.DataSource
        );
        await Shared.Bus().PublishAsync(new PostgresTestEvent(message), default);
        return Shared.Subscription.Value;
    }

    public override async Task<IMessageStateHandler<PostgresTestEvent>> GetMessageStateHandler(
        string queueName
    )
    {
        var message = await _client
            .GetMessagesAsync(1, TimeSpan.FromSeconds(10), default)
            .FirstAsync();
        return new PostgresMessageStateHandler<PostgresTestEvent>(_client, message, 5, null!);
    }
}

public class SharedTablesMessageStateHandlerTests : MessageStateHandlerTests<PostgresTestCommand>
{
    private PostgresSharedQueueClient<PostgresTestCommand> _client = null!;

    public override async Task Setup()
    {
        _client = new PostgresSharedQueueClient<PostgresTestCommand>(
            PostgresSetup.DataSource,
            new MicrosoftJsonSerializer()
        );
        await PostgresSharedTables.InitQueue(Shared.Queue, PostgresSetup.DataSource);
    }

    [TearDown]
    public Task CleanUp() => Shared.ManagementClient().DeleteQueue(Shared.Queue, default);

    protected override async Task<List<PostgresTestCommand>> GetMessages(int count) =>
        (await _client.GetMessagesAsync(count, TimeSpan.Zero, default).ToListAsync())
            .Select(m => m.Message)
            .ToList();

    protected override async Task<List<PostgresTestCommand>> GetDeadLetterMessages(int count) =>
        (await _client.PeekDeadLetterMessagesAsync(count, default).ToListAsync())
            .Select(m => m.Message)
            .ToList();

    protected override async Task SendMessage(string message)
    {
        await PostgresSharedTables.InitQueue(Shared.Queue, PostgresSetup.DataSource);
        await Shared.Bus().SendAsync(new PostgresTestCommand(message), default);
    }

    protected override async Task<
        IMessageStateHandler<PostgresTestCommand>
    > GetMessageStateHandler() => await GetMessageStateHandler(TimeSpan.FromSeconds(5));

    [Test]
    public async Task Should_extend_the_lock_and_keep_the_message_invisible()
    {
        await SendMessage("Testing Lock Extension");
        var stateHandler = await GetMessageStateHandler(TimeSpan.Zero);

        await stateHandler.SetLockDuration(TimeSpan.FromSeconds(30), default);

        (await GetMessages(1)).Should().BeEmpty();
    }

    [Test]
    public async Task Should_not_extend_a_lock_that_another_consumer_has_taken_over()
    {
        await SendMessage("Testing Stale Lock Extension");
        var firstConsumer = await GetMessageStateHandler(TimeSpan.Zero);
        await GetMessageStateHandler(TimeSpan.Zero);

        await firstConsumer.SetLockDuration(TimeSpan.FromSeconds(30), default);

        (await GetMessages(1)).Should().HaveCount(1);
    }

    [Test]
    public async Task Should_ignore_a_lock_extension_after_the_message_was_completed()
    {
        await SendMessage("Testing Extension After Complete");
        var stateHandler = await GetMessageStateHandler(TimeSpan.Zero);
        await stateHandler.CompleteAsync();

        await stateHandler
            .Awaiting(h => h.SetLockDuration(TimeSpan.FromSeconds(30), default))
            .Should()
            .NotThrowAsync();

        (await GetMessages(1)).Should().BeEmpty();
        (await GetDeadLetterMessages(1)).Should().BeEmpty();
    }

    private async Task<PostgresMessageStateHandler<PostgresTestCommand>> GetMessageStateHandler(
        TimeSpan visibilityTimeout
    )
    {
        var message = await _client.GetMessagesAsync(1, visibilityTimeout, default).FirstAsync();
        return new PostgresMessageStateHandler<PostgresTestCommand>(_client, message, 5, null!);
    }
}

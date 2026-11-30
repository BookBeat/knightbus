using AwesomeAssertions;
using KnightBus.Core;
using KnightBus.Core.DefaultMiddlewares;
using KnightBus.Core.DependencyInjection;
using KnightBus.Host;
using KnightBus.Messages;
using KnightBus.PostgreSql.Messages;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NUnit.Framework;

namespace KnightBus.PostgreSql.Tests.Integration.SharedTables;

[TestFixture]
public class SharedTablesHostTests
{
    private static readonly PostgresQueueName Queue = PostgresQueueName.Create(
        AutoMessageMapper.GetQueueName<HostCommand>()
    );
    private static readonly PostgresQueueName Topic = PostgresQueueName.Create(
        AutoMessageMapper.GetQueueName<HostEvent>()
    );

    [SetUp]
    [TearDown]
    public async Task CleanUp()
    {
        HostProcessor.Reset();
        var management = Shared.ManagementClient();
        await management.DeleteQueue(Queue, default);
        foreach (var subscription in await management.ListSubscriptions(Topic, default))
            await management.DeleteSubscription(
                Topic,
                PostgresQueueName.Create(subscription.Name),
                default
            );
    }

    [Test]
    public async Task Receivers_should_register_themselves_and_process_commands_and_events()
    {
        //arrange: the handler outlives three fetch locks, so only renewal keeps the row hidden
        using var host = new HostBuilder()
            .ConfigureServices(services =>
                services
                    .UsePostgres(configuration =>
                    {
                        configuration.ConnectionString = PostgresSetup.ConnectionString;
                        configuration.PollingDelay = TimeSpan.FromMilliseconds(100);
                        configuration.StorageLayout = PostgresStorageLayout.SharedTables;
                    })
                    .AddMiddleware<ExtendMessageLockDurationMiddleware>()
                    .RegisterProcessor<HostProcessor>()
                    .UseTransport<PostgresTransport>()
            )
            .UseKnightBus()
            .Build();
        await host.StartAsync();

        var management = Shared.ManagementClient();
        await WaitFor(async () =>
            (await management.ListQueues(default)).Any(q => q.Name == Queue.Value)
            && (await management.ListSubscriptions(Topic, default)).Count == 2
        );

        //act
        using (var scope = host.Services.CreateScope())
        {
            var bus = scope.ServiceProvider.GetRequiredService<IPostgresBus>();
            await bus.SendAsync(new HostCommand(), default);
            await bus.PublishAsync(new HostEvent(), default);
        }
        await HostProcessor.AllDone.Task.WaitAsync(TimeSpan.FromSeconds(20));
        await Task.Delay(TimeSpan.FromMilliseconds(1500));
        await host.StopAsync();

        //assert
        HostProcessor.Commands.Should().Be(1);
        HostProcessor.Events.Should().Be(2);
        (await management.GetQueue(Queue, default)).ActiveMessagesCount.Should().Be(0);
        foreach (var subscription in await management.ListSubscriptions(Topic, default))
        {
            subscription.ActiveMessagesCount.Should().Be(0);
            subscription.DeadLetterMessagesCount.Should().Be(0);
        }
    }

    private static async Task WaitFor(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (!await condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                var management = Shared.ManagementClient();
                var queues = string.Join(
                    ",",
                    (await management.ListQueues(default)).Select(q => q.Name)
                );
                var subscriptions = string.Join(
                    ",",
                    (await management.ListSubscriptions(Topic, default)).Select(q => q.Name)
                );
                Assert.Fail(
                    $"Timed out waiting for the receivers to register, queues: {queues} subscriptions: {subscriptions}"
                );
            }
            await Task.Delay(100);
        }
    }
}

public class HostCommand : IPostgresCommand;

public class HostCommandMapping : IMessageMapping<HostCommand>
{
    public string QueueName => "shared_tables_host_queue";
}

public class HostEvent : IPostgresEvent;

public class HostEventMapping : IMessageMapping<HostEvent>
{
    public string QueueName => "shared_tables_host_topic";
}

public class HostEventSubscriptionOne : IEventSubscription<HostEvent>
{
    public string Name => "one";
}

public class HostEventSubscriptionTwo : IEventSubscription<HostEvent>
{
    public string Name => "two";
}

public class HostSettings : IProcessingSettings, IExtendMessageLockTimeout
{
    public int MaxConcurrentCalls => 4;
    public int PrefetchCount => 0;
    public TimeSpan MessageLockTimeout => TimeSpan.FromSeconds(30);
    public int DeadLetterDeliveryLimit => 5;
    public TimeSpan ExtensionDuration => TimeSpan.FromSeconds(1);
    public TimeSpan ExtensionInterval => TimeSpan.FromMilliseconds(300);
}

public class HostProcessor
    : IProcessCommand<HostCommand, HostSettings>,
        IProcessEvent<HostEvent, HostEventSubscriptionOne, HostSettings>,
        IProcessEvent<HostEvent, HostEventSubscriptionTwo, HostSettings>
{
    private static int _commands;
    private static int _events;

    public static int Commands => _commands;
    public static int Events => _events;
    public static TaskCompletionSource AllDone { get; private set; } = new();

    public static void Reset()
    {
        _commands = 0;
        _events = 0;
        AllDone = new TaskCompletionSource();
    }

    public async Task ProcessAsync(HostCommand message, CancellationToken cancellationToken)
    {
        await Task.Delay(TimeSpan.FromSeconds(3), cancellationToken);
        Interlocked.Increment(ref _commands);
        Done();
    }

    public async Task ProcessAsync(HostEvent message, CancellationToken cancellationToken)
    {
        await Task.Delay(TimeSpan.FromSeconds(3), cancellationToken);
        Interlocked.Increment(ref _events);
        Done();
    }

    private static void Done()
    {
        if (_commands >= 1 && _events >= 2)
            AllDone.TrySetResult();
    }
}

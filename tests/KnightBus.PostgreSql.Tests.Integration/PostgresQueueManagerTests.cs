using AwesomeAssertions;
using KnightBus.Core;
using KnightBus.Core.Management;
using KnightBus.PostgreSql.Management;
using KnightBus.Shared.Tests.Integration;
using NUnit.Framework;

namespace KnightBus.PostgreSql.Tests.Integration;

[TestFixture]
public class PostgresQueueManagerTests : QueueManagerTests<PostgresTestCommand>
{
    private PostgresBus _bus = null!;
    private PostgresQueueClient<PostgresTestCommand> _postgresQueueClient = null!;
    private PostgresManagementClient _postgresManagementClient = null!;

    public override async Task Setup()
    {
        _postgresManagementClient = new PostgresManagementClient(
            PostgresSetup.DataSource,
            new PostgresConfiguration { MessageSerializer = new MicrosoftJsonSerializer() }
        );
        _postgresQueueClient = new PostgresQueueClient<PostgresTestCommand>(
            PostgresSetup.DataSource,
            new MicrosoftJsonSerializer()
        );
        QueueManager = new PostgresQueueManager(
            _postgresManagementClient,
            new PostgresConfiguration { MessageSerializer = new MicrosoftJsonSerializer() }
        );
        QueueType = QueueType.Queue;
        _bus = new PostgresBus(
            PostgresSetup.DataSource,
            new PostgresConfiguration { MessageSerializer = new MicrosoftJsonSerializer() },
            []
        );

        await QueueInitializer.InitQueue(
            PostgresQueueName.Create(AutoMessageMapper.GetQueueName<PostgresTestCommand>()),
            PostgresSetup.DataSource
        );

        await CleanUpTestData();
    }

    [OneTimeTearDown]
    public async Task CleanUpAfterTests() => await CleanUpTestData();

    public override async Task<string> CreateQueue()
    {
        var queueName = Guid.NewGuid().ToString("N");
        await QueueInitializer.InitQueue(
            PostgresQueueName.Create(queueName),
            PostgresSetup.DataSource
        );
        return queueName;
    }

    public override async Task<string> SendMessage(string message)
    {
        await QueueInitializer.InitQueue(
            PostgresQueueName.Create(AutoMessageMapper.GetQueueName<PostgresTestCommand>()),
            PostgresSetup.DataSource
        );
        await _bus.SendAsync(new PostgresTestCommand(message), default);
        return AutoMessageMapper.GetQueueName<PostgresTestCommand>();
    }

    public override async Task<IMessageStateHandler<PostgresTestCommand>> GetMessageStateHandler(
        string queueName
    )
    {
        var messages = _postgresQueueClient.GetMessagesAsync(1, 10, default);
        var result = new List<PostgresMessage<PostgresTestCommand>>();
        await foreach (var m in messages)
        {
            result.Add(m);
        }

        return new PostgresMessageStateHandler<PostgresTestCommand>(
            _postgresQueueClient,
            result.First(),
            5,
            null!
        );
    }

    private PostgresQueueManager PostgresQueueManager => (PostgresQueueManager)QueueManager;

    [Test]
    public async Task Should_schedule_messages_out_of_peek_and_the_active_count()
    {
        //arrange
        var queue = await CreateQueue();
        var deliverAt = DateTimeOffset.UtcNow.AddMinutes(5).ToOffset(TimeSpan.FromHours(2));

        //act
        var sequenceNumbers = await PostgresQueueManager.ScheduleMessages(
            queue,
            ["{\"n\":1}", "{\"n\":2}"],
            deliverAt,
            CancellationToken.None
        );

        //assert
        sequenceNumbers.Should().HaveCount(2).And.BeInAscendingOrder();
        (await QueueManager.Peek(queue, 10, CancellationToken.None)).Should().BeEmpty();
        var scheduled = await QueueManager.PeekScheduled(queue, 10, CancellationToken.None);
        scheduled.Select(m => m.Body).Should().Equal("{\"n\":1}", "{\"n\":2}");
        scheduled
            .Select(m => m.SequenceNumber)
            .Should()
            .Equal(sequenceNumbers.Select(n => (long?)n));
        scheduled
            .Should()
            .AllSatisfy(m =>
                m.ScheduledTime!.Value.UtcDateTime.Should()
                    .BeCloseTo(deliverAt.UtcDateTime, TimeSpan.FromMilliseconds(1))
            );
        var properties = await QueueManager.Get(queue, CancellationToken.None);
        properties.ActiveMessageCount.Should().Be(0);
        properties.ScheduledMessageCount.Should().Be(2);
        (await QueueManager.List(CancellationToken.None))
            .Single(q => q.Name == queue)
            .ScheduledMessageCount.Should()
            .Be(2);
    }

    [Test]
    public async Task Should_list_a_message_the_bus_scheduled_as_scheduled()
    {
        //arrange
        var queue = AutoMessageMapper.GetQueueName<PostgresTestCommand>();
        await QueueInitializer.InitQueue(PostgresQueueName.Create(queue), PostgresSetup.DataSource);

        //act
        await _bus.ScheduleAsync(
            new PostgresTestCommand("later"),
            TimeSpan.FromMinutes(5),
            CancellationToken.None
        );

        //assert
        (await QueueManager.PeekScheduled(queue, 10, CancellationToken.None))
            .Should()
            .ContainSingle();
        (await QueueManager.Peek(queue, 10, CancellationToken.None)).Should().BeEmpty();
    }

    [Test]
    public async Task Should_not_list_a_message_a_consumer_holds_as_scheduled()
    {
        //arrange: fetching holds the message with a visibility timeout in the future
        var queue = await SendMessage("held");
        await GetMessageStateHandler(queue);

        //act
        var scheduled = await QueueManager.PeekScheduled(queue, 10, CancellationToken.None);

        //assert
        scheduled.Should().BeEmpty();
        (await QueueManager.Peek(queue, 10, CancellationToken.None)).Should().ContainSingle();
        (await QueueManager.Get(queue, CancellationToken.None))
            .ScheduledMessageCount.Should()
            .Be(0);
    }

    [Test]
    public async Task Should_cancel_a_scheduled_message()
    {
        //arrange
        var queue = await CreateQueue();
        var sequenceNumbers = await PostgresQueueManager.ScheduleMessages(
            queue,
            ["{\"n\":1}"],
            DateTimeOffset.UtcNow.AddMinutes(5),
            CancellationToken.None
        );

        //act
        await PostgresQueueManager.CancelScheduledMessage(
            queue,
            sequenceNumbers[0],
            CancellationToken.None
        );

        //assert
        (await QueueManager.PeekScheduled(queue, 10, CancellationToken.None))
            .Should()
            .BeEmpty();
    }

    [Test]
    public async Task Should_refuse_to_cancel_a_message_that_is_not_scheduled()
    {
        //arrange
        var queue = await SendMessage("now");
        var message = (await QueueManager.Peek(queue, 1, CancellationToken.None))[0];

        //act
        var act = () =>
            PostgresQueueManager.CancelScheduledMessage(
                queue,
                long.Parse(message.MessageId),
                CancellationToken.None
            );

        //assert
        await act.Should().ThrowAsync<InvalidOperationException>();
        (await QueueManager.Peek(queue, 10, CancellationToken.None)).Should().ContainSingle();
    }

    private async Task CleanUpTestData()
    {
        var queues = await QueueManager.List(default);
        await QueueManager.Delete(AutoMessageMapper.GetQueueName<PostgresTestCommand>(), default);
        foreach (var queue in queues)
        {
            await QueueManager.Delete(queue.Name, default);
        }
    }
}

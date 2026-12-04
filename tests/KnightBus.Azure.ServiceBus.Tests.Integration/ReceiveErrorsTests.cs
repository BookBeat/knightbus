using AwesomeAssertions;
using Azure.Messaging.ServiceBus;
using NUnit.Framework;

namespace KnightBus.Azure.ServiceBus.Tests.Integration;

[TestFixture]
public class ReceiveErrorsTests
{
    [Test]
    public void Should_treat_a_receiver_that_cannot_attach_as_terminal() =>
        ReceiveErrors
            .IsTerminal(
                Error(
                    new InvalidOperationException(
                        "Cannot create a message receiver on an entity with auto-forwarding enabled."
                    ),
                    ServiceBusErrorSource.Receive
                )
            )
            .Should()
            .BeTrue();

    [TestCase(ServiceBusFailureReason.ServiceCommunicationProblem)]
    [TestCase(ServiceBusFailureReason.ServiceTimeout)]
    [TestCase(ServiceBusFailureReason.ServiceBusy)]
    [TestCase(ServiceBusFailureReason.MessagingEntityNotFound)]
    public void Should_keep_retrying_a_service_bus_error(ServiceBusFailureReason reason) =>
        ReceiveErrors
            .IsTerminal(
                Error(new ServiceBusException("transient", reason), ServiceBusErrorSource.Receive)
            )
            .Should()
            .BeFalse();

    [Test]
    public void Should_keep_retrying_an_error_of_another_kind() =>
        ReceiveErrors
            .IsTerminal(Error(new TimeoutException(), ServiceBusErrorSource.Receive))
            .Should()
            .BeFalse();

    [TestCase(ServiceBusErrorSource.Complete)]
    [TestCase(ServiceBusErrorSource.Abandon)]
    [TestCase(ServiceBusErrorSource.RenewLock)]
    [TestCase(ServiceBusErrorSource.ProcessMessageCallback)]
    public void Should_only_stop_on_the_receive_path(ServiceBusErrorSource source) =>
        ReceiveErrors
            .IsTerminal(Error(new InvalidOperationException("one message"), source))
            .Should()
            .BeFalse();

    private static ProcessErrorEventArgs Error(Exception exception, ServiceBusErrorSource source) =>
        new(
            exception,
            source,
            "ns.servicebus.windows.net",
            "some-topic/Subscriptions/some-sub",
            CancellationToken.None
        );
}

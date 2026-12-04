using System;
using Azure.Messaging.ServiceBus;

namespace KnightBus.Azure.ServiceBus;

internal static class ReceiveErrors
{
    /// <summary>
    /// Whether an error the processor raised while receiving is one that trying again cannot
    /// resolve, such as a receiver on a subscription that forwards to a queue, or on a session
    /// enabled entity. The SDK retries a failing receive for as long as the processor runs, so a
    /// receiver that hits one of these has to stop instead of failing in a loop.
    /// </summary>
    /// <remarks>
    /// A transport problem arrives as a <see cref="ServiceBusException"/>, which does not derive
    /// from <see cref="InvalidOperationException"/> and so keeps retrying.
    /// </remarks>
    public static bool IsTerminal(ProcessErrorEventArgs arg) =>
        arg.ErrorSource == ServiceBusErrorSource.Receive
        && arg.Exception is InvalidOperationException;
}

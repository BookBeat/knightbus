using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace KnightBus.Core.Management;

public interface IQueueMessageSender
{
    /// <summary>
    /// Sends a message to the queue
    /// </summary>
    Task SendMessage(string path, string jsonBody, CancellationToken cancellationToken);
    Task SendMessages(
        string path,
        IEnumerable<string> jsonBodies,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Schedules one message per body for delivery at <paramref name="scheduledEnqueueTime"/> and
    /// returns their sequence numbers in body order. Pass a sequence number to
    /// <see cref="CancelScheduledMessage"/> to cancel its message.
    /// </summary>
    /// <remarks>
    /// ScheduleMessages is only supported by Azure Service Bus. The default implementation throws
    /// <see cref="NotSupportedException"/>.
    /// </remarks>
    Task<IReadOnlyList<long>> ScheduleMessages(
        string path,
        IEnumerable<string> jsonBodies,
        DateTimeOffset scheduledEnqueueTime,
        CancellationToken cancellationToken
    ) => throw new NotSupportedException($"{GetType().Name} does not support scheduling messages.");

    /// <summary>
    /// Cancels a scheduled message identified by its sequence number in the specified entity path.
    /// </summary>
    /// <remarks>
    /// CancelScheduledMessage with sequence number is only supported by Azure Service Bus.
    /// </remarks>
    Task CancelScheduledMessage(
        string path,
        long sequenceNumber,
        CancellationToken cancellationToken
    );
}

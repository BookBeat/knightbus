namespace KnightBus.PostgreSql.Management;

/// <summary>
/// A message written for delivery at <see cref="ScheduledEnqueueTime"/> that no consumer has read yet.
/// </summary>
public sealed record PostgresScheduledMessage(
    PostgresMessage<DictionaryMessage> Message,
    DateTimeOffset ScheduledEnqueueTime
);

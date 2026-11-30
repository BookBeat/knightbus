namespace KnightBus.PostgreSql;

/// <summary>
/// How queues, topics and subscriptions are stored in the <c>knightbus</c> schema
/// </summary>
public enum PostgresStorageLayout
{
    /// <summary>
    /// One table per queue, subscription and dead letter queue, named after it. Names longer than
    /// the 63 byte identifier limit are truncated by PostgreSQL, so long subscription names can
    /// collide and share a table.
    /// </summary>
    TablePerQueue = 0,

    /// <summary>
    /// Moving from <see cref="TablePerQueue"/> to <see cref="SharedTables"/>. Receivers register in
    /// both layouts and read from both. Senders write to the shared tables when the receiving queue
    /// or subscription is registered there, and to the table per queue otherwise, so services can
    /// be moved over one at a time in any order.
    /// </summary>
    Migrating = 1,

    /// <summary>
    /// Three tables shared by every queue: <c>queues</c>, <c>messages</c> and <c>deliveries</c>.
    /// Names are stored as data rather than identifiers, so they have no length limit, and an
    /// event is stored once however many subscriptions it is delivered to.
    /// </summary>
    SharedTables = 2,
}

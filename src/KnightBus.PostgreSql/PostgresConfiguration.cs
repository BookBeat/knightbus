using KnightBus.Core;
using KnightBus.Messages;

namespace KnightBus.PostgreSql;

public interface IPostgresConfiguration : ITransportConfiguration
{
    TimeSpan PollingDelay { get; set; }

    /// <summary>
    /// How queues are stored, see <see cref="PostgresStorageLayout"/>. Defaults to
    /// <see cref="PostgresStorageLayout.TablePerQueue"/>.
    /// </summary>
    PostgresStorageLayout StorageLayout
    {
        get => PostgresStorageLayout.TablePerQueue;
        set =>
            throw new NotSupportedException(
                $"{GetType().Name} does not support changing the storage layout, derive from {nameof(PostgresConfiguration)} instead"
            );
    }
}

public class PostgresConfiguration : IPostgresConfiguration
{
    public PostgresConfiguration(string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ConnectionString = connectionString;
    }

    public PostgresConfiguration() { }

    public string? ConnectionString { get; set; }
    public IMessageSerializer MessageSerializer { get; set; } = new MicrosoftJsonSerializer();
    public TimeSpan PollingDelay { get; set; } = TimeSpan.FromSeconds(5);
    public PostgresStorageLayout StorageLayout { get; set; } = PostgresStorageLayout.TablePerQueue;
}

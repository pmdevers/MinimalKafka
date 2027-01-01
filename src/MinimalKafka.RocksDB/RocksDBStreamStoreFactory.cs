using Microsoft.Extensions.Options;
using RocksDbSharp;
using System.Collections.Concurrent;

namespace MinimalKafka.Stream.Storage.RocksDB;

/// <summary>
/// A factory for creating instances of <see cref="RocksDBStreamStore"/> for different Kafka topics.
/// </summary>
public sealed class RocksDBStreamStoreFactory : IKafkaStoreFactory
{
    private readonly RocksDb _db;
    private readonly ConcurrentDictionary<string, ColumnFamilyHandle> _columnFamilies = new(StringComparer.Ordinal);
    private RocksDb? _taskDb;
    private readonly ConcurrentDictionary<string, ColumnFamilyHandle> _taskColumnFamilies = new(StringComparer.Ordinal);

    /// <summary>
    /// Initializes a new instance of the <see cref="RocksDBStreamStoreFactory"/> class.
    /// </summary>
    /// <param name="serviceProvider">The service provider.</param>
    /// <param name="config">The RocksDB configuration options.</param>
    public RocksDBStreamStoreFactory(IServiceProvider serviceProvider, IOptions<RocksDBOptions> config)
    {
        ArgumentNullException.ThrowIfNull(serviceProvider);
        ArgumentNullException.ThrowIfNull(config);
        ArgumentException.ThrowIfNullOrWhiteSpace(config.Value.DataPath);

        ServiceProvider = serviceProvider;
        Config = config;

        _db = OpenDatabase(Config.Value.DataPath, _columnFamilies);
    }

    private static RocksDb OpenDatabase(string path, ConcurrentDictionary<string, ColumnFamilyHandle> handles)
    {
        var options = new DbOptions()
            .SetCreateIfMissing(true)
            .SetCreateMissingColumnFamilies(true);

        Directory.CreateDirectory(path);

        // Load existing column families
        // Get existing column families or default if database is new
        string[] existingFamilies;
        try
        {
            existingFamilies = [.. RocksDb.ListColumnFamilies(options, path)];
        }
        catch
        {
            existingFamilies = ["default"];
        }

        var cfDescriptors = new ColumnFamilies();

        foreach (var name in existingFamilies)
        {
            cfDescriptors.Add(name, new ColumnFamilyOptions());
        }

        var db = RocksDb.Open(options, path, cfDescriptors);

        // Store all handles
        for (int i = 0; i < existingFamilies.Length; i++)
        {
            handles[existingFamilies[i]] = db.GetColumnFamily(existingFamilies[i]);
        }
        return db;
    }

    /// <inheritdoc />
    public IServiceProvider ServiceProvider { get; }

    /// <summary>
    /// Gets the RocksDB configuration options.
    /// </summary>
    public IOptions<RocksDBOptions> Config { get; }

    /// <summary>
    /// Disposes the RocksDB instance and releases any resources used by the factory.
    /// </summary>
    public void Dispose()
    {
        _taskDb?.Dispose();
        _db?.Dispose();
    }

#if NET9_0_OR_GREATER
    private readonly Lock _lock = new();
#else
    private readonly object _lock = new();
#endif

    /// <inheritdoc />
    public IKafkaStore GetStore(string topicName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(topicName);

        lock (_lock)
        {
            var cfHandle = _columnFamilies.GetOrAdd(topicName, key =>
            {
                return _db.CreateColumnFamily(new ColumnFamilyOptions(), key);
            });

            return new RocksDBStreamStore(ServiceProvider, topicName, _db, cfHandle);
        }
    }

    /// <inheritdoc />
    public ITaskKafkaStore GetStore(string storeName, StreamTaskId taskId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storeName);
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId.TopologyId);
        ArgumentOutOfRangeException.ThrowIfNegative(taskId.Partition);

        lock (_lock)
        {
            _taskDb ??= OpenDatabase(Path.Combine(Config.Value.DataPath, "task-stores"), _taskColumnFamilies);
            var name = $"{Encode(storeName)}-{Encode(taskId.TopologyId)}-{taskId.Partition.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
            var handle = _taskColumnFamilies.GetOrAdd(name, key =>
                _taskDb.CreateColumnFamily(new ColumnFamilyOptions(), key));
            return new RocksDBTaskStreamStore(ServiceProvider, storeName, taskId, _taskDb, handle);
        }
    }

    private static string Encode(string value) =>
        string.Concat(value.Select(c => ((int)c).ToString("X4", System.Globalization.CultureInfo.InvariantCulture)));
}

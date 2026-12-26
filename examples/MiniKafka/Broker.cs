namespace MiniKafka;

public sealed record Record(long Offset, long Timestamp, byte[]? Key, byte[] Value);

/// <summary>An append-only, in-memory log. The record's offset is its index in the log.</summary>
public sealed class Partition
{
    private readonly List<Record> _log = [];
    private readonly object _lock = new();

    public long Append(byte[]? key, byte[] value)
    {
        lock (_lock)
        {
            var offset = _log.Count;
            _log.Add(new Record(offset, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), key, value));
            return offset;
        }
    }

    public IReadOnlyList<Record> Read(long offset, int max)
    {
        lock (_lock)
        {
            if (offset < 0 || offset >= _log.Count)
            {
                return [];
            }

            return _log.GetRange((int)offset, (int)Math.Min(max, _log.Count - offset));
        }
    }
}

public sealed class Topic(string name, int partitionCount)
{
    private int _roundRobin = -1;

    public string Name { get; } = name;

    public Partition[] Partitions { get; } = Enumerable.Range(0, partitionCount).Select(_ => new Partition()).ToArray();

    /// <summary>Keyed records always map to the same partition; keyless records are spread round-robin.</summary>
    public int SelectPartition(byte[]? key)
    {
        if (key is null)
        {
            return (int)((uint)Interlocked.Increment(ref _roundRobin) % (uint)Partitions.Length);
        }

        var hash = 2166136261u;
        foreach (var b in key)
        {
            hash = (hash ^ b) * 16777619u;
        }

        return (int)(hash % (uint)Partitions.Length);
    }
}

public sealed class Broker
{
    private readonly Dictionary<string, Topic> _topics = new(StringComparer.Ordinal);
    private readonly object _lock = new();

    public void CreateTopic(string name, int partitions)
    {
        if (string.IsNullOrWhiteSpace(name) || partitions < 1)
        {
            throw new ArgumentException("A topic needs a name and at least one partition.");
        }

        lock (_lock)
        {
            if (!_topics.TryAdd(name, new Topic(name, partitions)))
            {
                throw new InvalidOperationException($"Topic '{name}' already exists.");
            }
        }
    }

    public (int Partition, long Offset) Produce(string topic, byte[]? key, byte[] value)
    {
        var t = GetTopic(topic);
        var partition = t.SelectPartition(key);
        return (partition, t.Partitions[partition].Append(key, value));
    }

    public IReadOnlyList<Record> Fetch(string topic, int partition, long offset, int max)
    {
        var t = GetTopic(topic);
        if (partition < 0 || partition >= t.Partitions.Length)
        {
            throw new ArgumentException($"Topic '{topic}' has no partition {partition}.");
        }

        return t.Partitions[partition].Read(offset, max);
    }

    private Topic GetTopic(string name)
    {
        lock (_lock)
        {
            return _topics.TryGetValue(name, out var topic)
                ? topic
                : throw new KeyNotFoundException($"Topic '{name}' does not exist.");
        }
    }
}

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MinimalKafka.Stream;

/// <summary>Opt-in transactional changelog recovery for stream task stores.</summary>
public sealed class StreamStateRecoveryOptions
{
    /// <summary>Enables recovery. Disabled by default.</summary>
    public bool Enabled { get; set; }

    /// <summary>A stable application identity, which must equal the consumer group ID.</summary>
    public string ApplicationId { get; set; } = string.Empty;

    /// <summary>
    /// Declared physical store names, including stores accessed dynamically. Each declaration is
    /// restored for every topology task before its first handler runs.
    /// </summary>
    public HashSet<string> StoreNames { get; set; } = new(StringComparer.Ordinal);

    /// <summary>The maximum time allowed to restore each store partition.</summary>
    public TimeSpan RestoreTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Gets the physical changelog topic to provision for a topology and declared store.
    /// This name is not transformed by the topic naming convention.
    /// </summary>
    public string GetChangelogTopic(string topologyId, string storeName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ApplicationId);
        ArgumentException.ThrowIfNullOrWhiteSpace(topologyId);
        ArgumentException.ThrowIfNullOrWhiteSpace(storeName);
        var identity = JsonSerializer.Serialize(new[] { ApplicationId, topologyId, storeName });
        return $"minimalkafka-state-{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity))).ToLowerInvariant()}";
    }

    /// <summary>Gets the topic to provision for a stream configured with WithTopologyName.</summary>
    public string GetChangelogTopicForNamedTopology(string topologyName, string storeName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(topologyName);
        var nameHash = SHA256.HashData(new UTF8Encoding(false, true).GetBytes(topologyName));
        return GetChangelogTopic($"topology-named-{Convert.ToHexString(nameHash).ToLowerInvariant()}", storeName);
    }

    internal void Validate(KafkaOptions options)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ApplicationId);
        if (options.CreateConsumerConfig().GroupId != ApplicationId)
        {
            throw new InvalidOperationException("State recovery ApplicationId must equal the Kafka consumer group ID.");
        }

        ArgumentNullException.ThrowIfNull(StoreNames);
        foreach (var name in StoreNames)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
        }

        if (RestoreTimeout <= TimeSpan.Zero)
        {
            throw new InvalidOperationException("State recovery RestoreTimeout must be positive.");
        }
    }
}

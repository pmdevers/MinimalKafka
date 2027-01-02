using MinimalKafka.Runtime;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MinimalKafka.Stream;

internal enum StreamOperatorKind
{
    Process,
    Branch,
    Table,
    KeyJoin,
    PredicateJoin,
    WindowedAggregate,
    IntervalJoin
}

internal sealed record StreamSourceNode(
    string Id,
    string Topic,
    Type KeyType,
    Type ValueType);

internal sealed record StreamHandlerBinding(
    string SourceId,
    ConsumerDelegate Handler);

internal sealed record StreamOperatorNode(
    string Id,
    StreamOperatorKind Kind,
    IReadOnlyList<string> InputSourceIds,
    IReadOnlyList<StreamHandlerBinding> Handlers,
    IReadOnlyList<string> OutputTopics);

internal sealed record StreamTopologyDefinition(
    string Id,
    IReadOnlyList<StreamSourceNode> Sources,
    StreamOperatorNode Operator)
{
    internal string? Name { get; init; }
}

internal sealed class StreamTopologyRegistry
{
    private readonly Lock _gate = new();
    private readonly List<StreamTopologyDefinition> _topologies = [];

    public IReadOnlyList<StreamTopologyDefinition> Topologies
    {
        get
        {
            lock (_gate)
            {
                return _topologies.ToArray();
            }
        }
    }

    internal void Add(StreamTopologyDefinition topology)
    {
        lock (_gate)
        {
            if (topology.Name is not null && _topologies.Any(existing =>
                string.Equals(existing.Name, topology.Name, StringComparison.Ordinal)))
            {
                throw new InvalidOperationException($"A stream topology named '{topology.Name}' is already registered.");
            }

            // Unnamed topologies of the same shape share an ID, and therefore window state.
            if (topology.Operator.Kind is StreamOperatorKind.IntervalJoin
                && _topologies.Any(existing => existing.Id == topology.Id))
            {
                throw new InvalidOperationException(
                    "An interval join of these topics is already registered; give each one a distinct WithTopologyName.");
            }

            _topologies.Add(topology);
        }
    }
}

internal sealed class StreamTopologyCompiler(
    TopicRegistry topicRegistry,
    StreamTopologyRegistry topologyRegistry)
{
    private static readonly UTF8Encoding _topologyNameEncoding = new(false, true);
    private readonly TopicRegistry _topicRegistry = topicRegistry;
    private readonly StreamTopologyRegistry _topologyRegistry = topologyRegistry;

    internal void Register(StreamTopologyDefinition topology)
    {
        Validate(topology);
        topology = AssignStableIds(topology);
        _topologyRegistry.Add(topology);

        foreach (var topic in topology.Sources.Select(source => source.Topic).Distinct(StringComparer.Ordinal))
        {
            _topicRegistry.AddStreamSource(topic);
        }
    }

    private StreamTopologyDefinition AssignStableIds(StreamTopologyDefinition topology)
    {
        var sourceIds = topology.Sources
            .Select((source, index) => (OriginalId: source.Id, CompiledId: $"source-{index}"))
            .ToDictionary(item => item.OriginalId, item => item.CompiledId, StringComparer.Ordinal);
        var sources = topology.Sources
            .Select(source => source with { Id = sourceIds[source.Id] })
            .ToArray();
        var terminal = topology.Operator with
        {
            Id = "operator-0",
            InputSourceIds = topology.Operator.InputSourceIds
                .Select(sourceId => sourceIds[sourceId])
                .ToArray(),
            Handlers = topology.Operator.Handlers
                .Select(handler => handler with { SourceId = sourceIds[handler.SourceId] })
                .ToArray()
        };

        return topology with
        {
            Id = CreateStableTopologyId(topology),
            Sources = sources,
            Operator = terminal
        };
    }

    private static string CreateStableTopologyId(StreamTopologyDefinition topology)
    {
        if (topology.Name is not null)
        {
            var nameHash = SHA256.HashData(_topologyNameEncoding.GetBytes(topology.Name));
            return $"topology-named-{Convert.ToHexString(nameHash).ToLowerInvariant()}";
        }

        var sourceTopics = topology.Sources
            .Select(source => source.Topic)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(topic => topic, StringComparer.Ordinal)
            .ToArray();
        var outputTopics = topology.Operator.OutputTopics
            .OrderBy(topic => topic, StringComparer.Ordinal)
            .ToArray();
        var identity = JsonSerializer.Serialize(new
        {
            Sources = sourceTopics,
            Kind = topology.Operator.Kind,
            Outputs = outputTopics
        });
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(identity));
        return $"topology-{Convert.ToHexString(hash).ToLowerInvariant()}";
    }

    internal static void Validate(StreamTopologyDefinition topology)
    {
        ArgumentNullException.ThrowIfNull(topology);
        ArgumentException.ThrowIfNullOrWhiteSpace(topology.Id);
        if (topology.Name is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(topology.Name);
        }
        ArgumentNullException.ThrowIfNull(topology.Sources);
        ArgumentNullException.ThrowIfNull(topology.Operator);

        if (topology.Sources.Count == 0)
        {
            throw new InvalidOperationException($"Stream topology '{topology.Id}' must have at least one source.");
        }

        var sourceIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var source in topology.Sources)
        {
            ArgumentNullException.ThrowIfNull(source);
            ArgumentException.ThrowIfNullOrWhiteSpace(source.Id);
            ArgumentException.ThrowIfNullOrWhiteSpace(source.Topic);
            ArgumentNullException.ThrowIfNull(source.KeyType);
            ArgumentNullException.ThrowIfNull(source.ValueType);
            if (!sourceIds.Add(source.Id))
            {
                throw new InvalidOperationException(
                    $"Stream topology '{topology.Id}' contains duplicate source id '{source.Id}'.");
            }
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(topology.Operator.Id);
        if (!Enum.IsDefined(topology.Operator.Kind))
        {
            throw new InvalidOperationException(
                $"Operator '{topology.Operator.Id}' in topology '{topology.Id}' has an unsupported kind.");
        }
        ArgumentNullException.ThrowIfNull(topology.Operator.InputSourceIds);
        ArgumentNullException.ThrowIfNull(topology.Operator.Handlers);
        ArgumentNullException.ThrowIfNull(topology.Operator.OutputTopics);

        var inputSourceIds = new HashSet<string>(topology.Operator.InputSourceIds, StringComparer.Ordinal);
        if (inputSourceIds.Count == 0)
        {
            throw new InvalidOperationException(
                $"Operator '{topology.Operator.Id}' in topology '{topology.Id}' must have at least one input.");
        }

        if (inputSourceIds.Count != topology.Operator.InputSourceIds.Count
            || inputSourceIds.Any(sourceId => !sourceIds.Contains(sourceId)))
        {
            throw new InvalidOperationException(
                $"Operator '{topology.Operator.Id}' in topology '{topology.Id}' references an invalid or duplicate source.");
        }

        var handlerSourceIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var handler in topology.Operator.Handlers)
        {
            ArgumentNullException.ThrowIfNull(handler);
            ArgumentException.ThrowIfNullOrWhiteSpace(handler.SourceId);
            ArgumentNullException.ThrowIfNull(handler.Handler);
            if (!handlerSourceIds.Add(handler.SourceId) || !inputSourceIds.Contains(handler.SourceId))
            {
                throw new InvalidOperationException(
                    $"Operator '{topology.Operator.Id}' in topology '{topology.Id}' has an invalid or duplicate handler binding.");
            }
        }

        if (!inputSourceIds.SetEquals(handlerSourceIds))
        {
            throw new InvalidOperationException(
                $"Operator '{topology.Operator.Id}' in topology '{topology.Id}' must have exactly one handler for each input source.");
        }

        foreach (var outputTopic in topology.Operator.OutputTopics)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(outputTopic);
        }
    }
}

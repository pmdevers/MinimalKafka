using Confluent.Kafka;
using MinimalKafka.Stream;

namespace MinimalKafka.Runtime;

internal sealed class StreamTaskManager(StreamTopologyRegistry topologyRegistry)
{
    private readonly StreamTopologyRegistry _topologyRegistry = topologyRegistry;
    private readonly Lock _gate = new();
    private readonly HashSet<TopicPartition> _assignments = [];
    private readonly Dictionary<StreamTaskId, StreamTask> _tasks = [];

    internal bool HasSource(string topic) =>
        _topologyRegistry.Topologies.Any(topology => topology.Sources.Any(source => source.Topic == topic));

    internal int TaskCount
    {
        get
        {
            lock (_gate)
            {
                return _tasks.Count;
            }
        }
    }

    internal void Assign(IEnumerable<TopicPartition> partitions)
    {
        lock (_gate)
        {
            foreach (var partition in partitions)
            {
                _assignments.Add(partition);
            }

            ReconcileTasks();
        }
    }

    /// <summary>
    /// Whether the partition is assigned and every topology consuming its topic has a task for it.
    /// </summary>
    internal bool IsReady(TopicPartition partition)
    {
        lock (_gate)
        {
            return _assignments.Contains(partition)
                && _topologyRegistry.Topologies
                    .Where(topology => topology.Sources.Any(source => source.Topic == partition.Topic))
                    .All(topology => _tasks.ContainsKey(new StreamTaskId(topology.Id, partition.Partition.Value)));
        }
    }

    internal void Release(IEnumerable<TopicPartition> partitions)
    {
        lock (_gate)
        {
            foreach (var partition in partitions)
            {
                _assignments.Remove(partition);
            }

            ReconcileTasks();
        }
    }

    internal void CloseAll()
    {
        lock (_gate)
        {
            foreach (var task in _tasks.Values)
            {
                task.Suspend();
                task.Close();
            }

            _tasks.Clear();
            _assignments.Clear();
        }
    }

    internal Task ProcessAsync(ConsumeResult<byte[], byte[]> result, KafkaContext context)
    {
        StreamTask[] tasks;
        lock (_gate)
        {
            var partition = new TopicPartition(result.Topic, result.Partition);
            tasks = _tasks.Values
                .Where(task => task.Owns(partition))
                .ToArray();
        }

        return ProcessTasksAsync(tasks, context);
    }

    private static async Task ProcessTasksAsync(StreamTask[] tasks, KafkaContext context)
    {
        if (context.StreamState is { } state)
        {
            foreach (var task in tasks)
            {
                await state.InitializeTaskAsync(task.Id).ConfigureAwait(false);
            }
        }
        foreach (var task in tasks)
        {
            await task.ProcessAsync(context).ConfigureAwait(false);
        }
    }

    internal void PrepareCommit(ConsumeResult<byte[], byte[]> result)
    {
        var partition = new TopicPartition(result.Topic, result.Partition);
        lock (_gate)
        {
            foreach (var task in _tasks.Values.Where(task => task.Owns(partition)))
            {
                task.PrepareCommit();
            }
        }
    }

    private void ReconcileTasks()
    {
        var expected = new Dictionary<StreamTaskId, (IReadOnlyList<StreamTopologyDefinition> Topologies, HashSet<TopicPartition> Partitions)>();

        foreach (var topologyGroup in _topologyRegistry.Topologies.GroupBy(topology => topology.Id, StringComparer.Ordinal))
        {
            var topologies = topologyGroup.ToArray();
            var sourceTopics = topologies
                .SelectMany(topology => topology.Sources)
                .Select(source => source.Topic)
                .ToHashSet(StringComparer.Ordinal);
            var completePartitions = _assignments
                .Where(partition => sourceTopics.Contains(partition.Topic))
                .GroupBy(partition => partition.Partition.Value)
                .Where(group => group.Count() == sourceTopics.Count);
            foreach (var group in completePartitions)
            {
                expected.Add(new StreamTaskId(topologyGroup.Key, group.Key), (topologies, [.. group]));
            }
        }

        foreach (var (id, current) in _tasks.ToArray())
        {
            if (expected.TryGetValue(id, out var next) && current.OwnsExactly(next.Partitions))
            {
                expected.Remove(id);
                continue;
            }

            current.Suspend();
            current.Close();
            _tasks.Remove(id);
        }

        var created = new List<StreamTask>();
        try
        {
            foreach (var (id, plan) in expected)
            {
                var task = new StreamTask(id, plan.Topologies, plan.Partitions);
                task.Initialize();
                _tasks.Add(id, task);
                created.Add(task);
            }
        }
        catch
        {
            foreach (var task in created)
            {
                task.Suspend();
                task.Close();
                _tasks.Remove(task.Id);
            }

            throw;
        }
    }

    private sealed class StreamTask(
        StreamTaskId id,
        IReadOnlyList<StreamTopologyDefinition> topologies,
        HashSet<TopicPartition> partitions)
    {
        private readonly IReadOnlyList<StreamTopologyDefinition> _topologies = topologies;
        private readonly HashSet<TopicPartition> _partitions = [.. partitions];
        private bool _initialized;
        private bool _suspended;
        private bool _closed;

        internal StreamTaskId Id { get; } = id;

        internal void Initialize()
        {
            if (_closed)
            {
                throw new InvalidOperationException("A closed stream task cannot be initialized.");
            }

            _initialized = true;
            _suspended = false;
        }

        internal bool Owns(TopicPartition partition) => _partitions.Contains(partition);

        internal bool OwnsExactly(HashSet<TopicPartition> partitions) => _partitions.SetEquals(partitions);

        internal async Task ProcessAsync(KafkaContext context)
        {
            if (!_initialized || _suspended || _closed)
            {
                throw new InvalidOperationException($"Stream task '{Id}' is not active.");
            }

            var partition = new TopicPartition(context.Topic, context.Partition);
            if (!_partitions.Contains(partition))
            {
                return;
            }

            var previousTaskId = context.StreamTaskId;
            context.StreamTaskId = Id;
            try
            {
                if (context.StreamState is { } state)
                {
                    await state.InitializeTaskAsync(Id).ConfigureAwait(false);
                }
                using var stateBinding = context.StreamState?.Bind();
                var handlers = _topologies.SelectMany(topology =>
                {
                    var sourceTopics = topology.Sources.ToDictionary(
                        source => source.Id,
                        source => source.Topic,
                        StringComparer.Ordinal);
                    return topology.Operator.Handlers
                        .Where(binding => sourceTopics[binding.SourceId] == context.Topic)
                        .Select(binding => InvokeHandlerAsync(binding.Handler, context));
                });
                await Task.WhenAll(handlers).ConfigureAwait(false);
            }
            finally
            {
                context.StreamTaskId = previousTaskId;
            }
        }

        private static async Task InvokeHandlerAsync(ConsumerDelegate handler, KafkaContext context) =>
            await handler(context).ConfigureAwait(false);

        internal void PrepareCommit()
        {
            if (!_initialized || _suspended || _closed)
            {
                throw new InvalidOperationException($"Stream task '{Id}' is not active.");
            }
        }

        internal void Suspend() => _suspended = true;

        internal void Close()
        {
            _closed = true;
            _initialized = false;
        }
    }
}
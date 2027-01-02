using Microsoft.Extensions.Options;

namespace MinimalKafka.Stream;

internal sealed class StreamStateException(string message, Exception? inner = null) : InvalidOperationException(message, inner);

internal sealed class RecoveringKafkaStoreFactory(
    IKafkaStoreFactory local,
    IOptions<KafkaOptions> options) : IKafkaStoreFactory
{
    private readonly AsyncLocal<StreamStateMessage?> _message = new();

    internal IKafkaStoreFactory Local { get; } = local;

    public IServiceProvider ServiceProvider => Local.ServiceProvider;

    public ITaskKafkaStore GetStore(string storeName, StreamTaskId taskId)
    {
        if (!options.Value.StateRecovery.Enabled)
        {
            return Local.GetStore(storeName, taskId);
        }

        return (_message.Value ?? throw new StreamStateException(
            "Recovered state may only be accessed by the owning stream handler."))
            .GetStore(storeName, taskId);
    }

    internal IDisposable Bind(StreamStateMessage message)
    {
        var previous = _message.Value;
        _message.Value = message;
        return new Binding(() => _message.Value = previous);
    }

    public void Dispose() => Local.Dispose();

    private sealed class Binding(Action release) : IDisposable
    {
        public void Dispose() => release();
    }
}

using System.Net;
using System.Net.Sockets;
using System.Text;

namespace MiniKafka;

/// <summary>
/// Length-prefixed binary protocol. Every frame is [int32 length][payload].
/// Request payload: [byte op][args]. Response payload: [byte status][body] where status 1 carries an error string.
/// </summary>
internal static class Protocol
{
    public const byte CreateTopic = 1;
    public const byte Produce = 2;
    public const byte Fetch = 3;

    public static async Task WriteFrameAsync(Stream stream, Action<BinaryWriter> write, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        using (var writer = new BinaryWriter(buffer, Encoding.UTF8, leaveOpen: true))
        {
            write(writer);
        }

        var length = new byte[4];
        BitConverter.TryWriteBytes(length, (int)buffer.Length);
        await stream.WriteAsync(length, ct);
        await stream.WriteAsync(buffer.GetBuffer().AsMemory(0, (int)buffer.Length), ct);
    }

    public static async Task<BinaryReader?> ReadFrameAsync(Stream stream, CancellationToken ct)
    {
        var length = new byte[4];
        if (!await TryReadExactAsync(stream, length, ct))
        {
            return null;
        }

        var size = BitConverter.ToInt32(length);
        if (size is < 0 or > 16 * 1024 * 1024)
        {
            throw new InvalidDataException("Invalid frame size.");
        }

        var payload = new byte[size];
        if (!await TryReadExactAsync(stream, payload, ct))
        {
            return null;
        }

        return new BinaryReader(new MemoryStream(payload), Encoding.UTF8);
    }

    public static void WriteBytes(BinaryWriter writer, byte[]? value)
    {
        writer.Write(value is not null);
        if (value is not null)
        {
            writer.Write(value.Length);
            writer.Write(value);
        }
    }

    public static byte[]? ReadBytes(BinaryReader reader) =>
        reader.ReadBoolean() ? reader.ReadBytes(reader.ReadInt32()) : null;

    private static async Task<bool> TryReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(read), ct);
            if (n == 0)
            {
                return false;
            }

            read += n;
        }

        return true;
    }
}

public sealed class BrokerServer(Broker broker, int port)
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, port);

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public async Task RunAsync(CancellationToken ct)
    {
        _listener.Start();
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var client = await _listener.AcceptTcpClientAsync(ct);
                _ = Task.Run(() => HandleAsync(client, ct), ct);
            }
        }
        catch (OperationCanceledException)
        {
            // shutting down
        }
        finally
        {
            _listener.Stop();
        }
    }

    public void Start() => _listener.Start();

    private async Task HandleAsync(TcpClient client, CancellationToken ct)
    {
        using var _ = client;
        var stream = client.GetStream();
        try
        {
            while (await Protocol.ReadFrameAsync(stream, ct) is { } request)
            {
                using (request)
                {
                    await RespondAsync(stream, request, ct);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or InvalidDataException)
        {
            // client went away or sent garbage
        }
    }

    private async Task RespondAsync(Stream stream, BinaryReader request, CancellationToken ct)
    {
        Action<BinaryWriter> body;
        try
        {
            body = Execute(request);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or KeyNotFoundException or EndOfStreamException)
        {
            await Protocol.WriteFrameAsync(stream, w => { w.Write((byte)1); w.Write(ex.Message); }, ct);
            return;
        }

        await Protocol.WriteFrameAsync(stream, w => { w.Write((byte)0); body(w); }, ct);
    }

    private Action<BinaryWriter> Execute(BinaryReader r)
    {
        switch (r.ReadByte())
        {
            case Protocol.CreateTopic:
                broker.CreateTopic(r.ReadString(), r.ReadInt32());
                return _ => { };
            case Protocol.Produce:
                var (partition, offset) = broker.Produce(r.ReadString(), Protocol.ReadBytes(r), Protocol.ReadBytes(r) ?? []);
                return w => { w.Write(partition); w.Write(offset); };
            case Protocol.Fetch:
                var records = broker.Fetch(r.ReadString(), r.ReadInt32(), r.ReadInt64(), r.ReadInt32());
                return w =>
                {
                    w.Write(records.Count);
                    foreach (var record in records)
                    {
                        w.Write(record.Offset);
                        w.Write(record.Timestamp);
                        Protocol.WriteBytes(w, record.Key);
                        Protocol.WriteBytes(w, record.Value);
                    }
                };
            default:
                throw new ArgumentException("Unknown operation.");
        }
    }
}

public sealed class BrokerClient : IAsyncDisposable
{
    private readonly TcpClient _tcp = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private NetworkStream? _stream;

    public async Task ConnectAsync(string host, int port, CancellationToken ct = default)
    {
        await _tcp.ConnectAsync(host, port, ct);
        _stream = _tcp.GetStream();
    }

    public Task CreateTopicAsync(string topic, int partitions, CancellationToken ct = default) =>
        SendAsync(w => { w.Write(Protocol.CreateTopic); w.Write(topic); w.Write(partitions); }, _ => 0, ct);

    public Task<(int Partition, long Offset)> ProduceAsync(string topic, byte[]? key, byte[] value, CancellationToken ct = default) =>
        SendAsync(
            w => { w.Write(Protocol.Produce); w.Write(topic); Protocol.WriteBytes(w, key); Protocol.WriteBytes(w, value); },
            r => (r.ReadInt32(), r.ReadInt64()),
            ct);

    public Task<IReadOnlyList<Record>> FetchAsync(string topic, int partition, long offset, int max = 100, CancellationToken ct = default) =>
        SendAsync(
            w => { w.Write(Protocol.Fetch); w.Write(topic); w.Write(partition); w.Write(offset); w.Write(max); },
            r =>
            {
                var records = new List<Record>();
                for (var count = r.ReadInt32(); count > 0; count--)
                {
                    records.Add(new Record(r.ReadInt64(), r.ReadInt64(), Protocol.ReadBytes(r), Protocol.ReadBytes(r) ?? []));
                }

                return (IReadOnlyList<Record>)records;
            },
            ct);

    private async Task<T> SendAsync<T>(Action<BinaryWriter> write, Func<BinaryReader, T> read, CancellationToken ct)
    {
        var stream = _stream ?? throw new InvalidOperationException("Not connected.");
        await _gate.WaitAsync(ct);
        try
        {
            await Protocol.WriteFrameAsync(stream, write, ct);
            using var response = await Protocol.ReadFrameAsync(stream, ct)
                ?? throw new IOException("Broker closed the connection.");
            return response.ReadByte() == 0 ? read(response) : throw new InvalidOperationException(response.ReadString());
        }
        finally
        {
            _gate.Release();
        }
    }

    public ValueTask DisposeAsync()
    {
        _tcp.Dispose();
        _gate.Dispose();
        return ValueTask.CompletedTask;
    }
}

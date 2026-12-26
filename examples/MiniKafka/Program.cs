using System.Text;
using MiniKafka;

const int DefaultPort = 5555;

if (args.Length == 0)
{
    Console.WriteLine("""
        Usage:
          MiniKafka serve [port]
          MiniKafka create <topic> <partitions> [port]
          MiniKafka produce <topic> <value> [key] [port]
          MiniKafka fetch <topic> <partition> <offset> [port]
        """);
    return 1;
}

static int PortAt(string[] args, int index) => args.Length > index && int.TryParse(args[index], out var p) ? p : DefaultPort;

if (args[0] == "serve")
{
    var port = PortAt(args, 1);
    var server = new BrokerServer(new Broker(), port);
    using var cts = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
    Console.WriteLine($"MiniKafka broker listening on 127.0.0.1:{port}");
    await server.RunAsync(cts.Token);
    return 0;
}

try
{
    await using var client = new BrokerClient();
    switch (args)
    {
        case ["create", var createTopic, var partitions, ..]:
            await client.ConnectAsync("127.0.0.1", PortAt(args, 3));
            await client.CreateTopicAsync(createTopic, int.Parse(partitions));
            Console.WriteLine($"Created topic '{createTopic}' with {partitions} partition(s).");
            return 0;
        case ["produce", var produceTopic, var value, ..]:
            var key = args.Length > 3 && !int.TryParse(args[3], out _) ? args[3] : null;
            await client.ConnectAsync("127.0.0.1", PortAt(args, key is null ? 3 : 4));
            var (producedPartition, producedOffset) = await client.ProduceAsync(
                produceTopic, key is null ? null : Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes(value));
            Console.WriteLine($"Produced to {produceTopic}[{producedPartition}] at offset {producedOffset}.");
            return 0;
        case ["fetch", var fetchTopic, var partition, var offset, ..]:
            await client.ConnectAsync("127.0.0.1", PortAt(args, 4));
            foreach (var record in await client.FetchAsync(fetchTopic, int.Parse(partition), long.Parse(offset)))
            {
                var recordKey = record.Key is null ? "<none>" : Encoding.UTF8.GetString(record.Key);
                Console.WriteLine($"{record.Offset}\t{recordKey}\t{Encoding.UTF8.GetString(record.Value)}");
            }

            return 0;
        default:
            Console.Error.WriteLine("Unknown or incomplete command.");
            return 1;
    }
}
catch (Exception ex) when (ex is InvalidOperationException or IOException or FormatException or System.Net.Sockets.SocketException)
{
    Console.Error.WriteLine(ex.Message);
    return 1;
}

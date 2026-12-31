namespace MinimalKafka.PostgreSQL.Models;

internal sealed class StreamRow
{
    public required string StoreNamespace { get; set; }
    public required string Topic { get; set; }
    public required byte[] Key { get; set; }
    public required byte[] Value { get; set; }
}

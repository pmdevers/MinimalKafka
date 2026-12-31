namespace MinimalKafka.PostgreSQL.Models;

internal sealed class AggregateRow
{
    public required string StoreId { get; set; }
    public required byte[] Key { get; set; }
    public required byte[] State { get; set; }
    public required byte[] Offsets { get; set; }
    public long Revision { get; set; }
}

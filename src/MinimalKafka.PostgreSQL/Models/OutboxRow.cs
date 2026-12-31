namespace MinimalKafka.PostgreSQL.Models;

internal sealed class OutboxRow
{
    public Guid Id { get; set; }
    public required string StoreId { get; set; }
    public long Sequence { get; set; }
    public required byte[] Message { get; set; }
}

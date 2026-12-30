using Microsoft.EntityFrameworkCore;

namespace MinimalKafka.PostgreSQL;

internal sealed class PostgreSqlContext(DbContextOptions<PostgreSqlContext> options) : DbContext(options)
{
    public DbSet<StreamRow> Streams => Set<StreamRow>();
    public DbSet<AggregateRow> Aggregates => Set<AggregateRow>();
    public DbSet<OutboxRow> Outbox => Set<OutboxRow>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<StreamRow>(entity =>
        {
            entity.ToTable("streams", "minimal_kafka");
            entity.HasKey(x => new { x.StoreNamespace, x.Topic, x.Key });
            entity.Property(x => x.StoreNamespace).HasColumnName("store_namespace");
            entity.Property(x => x.Topic).HasColumnName("topic");
            entity.Property(x => x.Key).HasColumnName("key");
            entity.Property(x => x.Value).HasColumnName("value");
        });
        modelBuilder.Entity<AggregateRow>(entity =>
        {
            entity.ToTable("aggregates", "minimal_kafka");
            entity.HasKey(x => new { x.StoreId, x.Key });
            entity.Property(x => x.StoreId).HasColumnName("store_id");
            entity.Property(x => x.Key).HasColumnName("key");
            entity.Property(x => x.State).HasColumnName("state");
            entity.Property(x => x.Offsets).HasColumnName("offsets");
            entity.Property(x => x.Revision).HasColumnName("revision");
        });
        modelBuilder.Entity<OutboxRow>(entity =>
        {
            entity.ToTable("outbox", "minimal_kafka");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
            entity.Property(x => x.StoreId).HasColumnName("store_id");
            entity.Property(x => x.Sequence).HasColumnName("sequence").UseIdentityAlwaysColumn();
            entity.Property(x => x.Message).HasColumnName("message");
        });
    }
}

internal sealed class StreamRow
{
    public required string StoreNamespace { get; set; }
    public required string Topic { get; set; }
    public required byte[] Key { get; set; }
    public required byte[] Value { get; set; }
}

internal sealed class AggregateRow
{
    public required string StoreId { get; set; }
    public required byte[] Key { get; set; }
    public required byte[] State { get; set; }
    public required byte[] Offsets { get; set; }
    public long Revision { get; set; }
}

internal sealed class OutboxRow
{
    public Guid Id { get; set; }
    public required string StoreId { get; set; }
    public long Sequence { get; set; }
    public required byte[] Message { get; set; }
}

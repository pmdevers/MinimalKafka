using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using MinimalKafka.PostgreSQL.Models;

namespace MinimalKafka.PostgreSQL.Configurations;

internal sealed class AggregateRowConfiguration : IEntityTypeConfiguration<AggregateRow>
{
    public void Configure(EntityTypeBuilder<AggregateRow> builder)
    {
        builder.ToTable("aggregates", "minimal_kafka");
        builder.HasKey(x => new { x.StoreId, x.Key });
        builder.Property(x => x.StoreId).HasColumnName("store_id");
        builder.Property(x => x.Key).HasColumnName("key");
        builder.Property(x => x.State).HasColumnName("state");
        builder.Property(x => x.Offsets).HasColumnName("offsets");
        builder.Property(x => x.Revision).HasColumnName("revision");
    }
}

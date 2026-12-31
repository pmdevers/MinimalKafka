using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using MinimalKafka.PostgreSQL.Models;

namespace MinimalKafka.PostgreSQL.Configurations;

internal sealed class StreamRowConfiguration : IEntityTypeConfiguration<StreamRow>
{
    public void Configure(EntityTypeBuilder<StreamRow> builder)
    {
        builder.ToTable("streams", "minimal_kafka");
        builder.HasKey(x => new { x.StoreNamespace, x.Topic, x.Key });
        builder.Property(x => x.StoreNamespace).HasColumnName("store_namespace");
        builder.Property(x => x.Topic).HasColumnName("topic");
        builder.Property(x => x.Key).HasColumnName("key");
        builder.Property(x => x.Value).HasColumnName("value");
    }
}

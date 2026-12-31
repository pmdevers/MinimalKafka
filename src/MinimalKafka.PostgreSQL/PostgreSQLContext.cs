using Microsoft.EntityFrameworkCore;
using MinimalKafka.PostgreSQL.Configurations;
using MinimalKafka.PostgreSQL.Models;

namespace MinimalKafka.PostgreSQL;

internal sealed class PostgreSqlContext(DbContextOptions<PostgreSqlContext> options) : DbContext(options)
{
    public DbSet<StreamRow> Streams => Set<StreamRow>();
    public DbSet<AggregateRow> Aggregates => Set<AggregateRow>();
    public DbSet<OutboxRow> Outbox => Set<OutboxRow>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.ApplyConfiguration(new StreamRowConfiguration());
        modelBuilder.ApplyConfiguration(new AggregateRowConfiguration());
        modelBuilder.ApplyConfiguration(new OutboxRowConfiguration());
    }
}

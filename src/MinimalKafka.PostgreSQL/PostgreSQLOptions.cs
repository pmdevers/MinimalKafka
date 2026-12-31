namespace MinimalKafka.PostgreSQL;

/// <summary>Options for PostgreSQL stream and aggregate storage.</summary>
public sealed class PostgreSqlOptions
{
    /// <summary>Gets or sets the PostgreSQL connection string.</summary>
    public string ConnectionString { get; set; } = string.Empty;

    /// <summary>Gets or sets the namespace separating stores in a shared database.</summary>
    public string StoreNamespace { get; set; } = "default";
}

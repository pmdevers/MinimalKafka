namespace KafkaAdventure.Domain;

public sealed record PlayerInventory(Guid PlayerId, List<string> Items);

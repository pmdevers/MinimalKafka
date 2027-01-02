namespace KafkaAdventure.Domain;

public sealed record PlayerQuestProgress(Guid PlayerId, List<string> CompletedQuests);

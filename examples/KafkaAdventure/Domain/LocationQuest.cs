namespace KafkaAdventure.Domain;

public sealed class LocationQuest
{
    public required string Id { get; set; }
    public required string Prompt { get; set; }
    public required string Answer { get; set; }
    public required string Success { get; set; }
}

namespace KafkaAdventure.Domain;

public sealed record AdventureEvent(Location? Location, Guid? PlayerId, AppCommand? Command);

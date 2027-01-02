namespace MinimalKafka.Stream;

internal static class TaskStoreFactoryExtensions
{
    internal static ITaskKafkaStore GetStoreForTask(
        this IKafkaStoreFactory factory,
        string storeName,
        StreamTaskId? taskId) =>
        taskId is { } id
            ? factory.GetStore(storeName, id)
            : throw new InvalidOperationException($"Stream state store '{storeName}' requires a stream task.");
}

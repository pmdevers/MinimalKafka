namespace MinimalKafka.Stream;

internal static class TaskStoreFactoryExtensions
{
    internal static IKafkaStore GetStoreForTask(
        this IKafkaStoreFactory factory,
        string storeName,
        StreamTaskId? taskId) =>
        taskId is { } id
            ? factory.GetStore(storeName, id)
            : factory.GetStore(storeName);
}

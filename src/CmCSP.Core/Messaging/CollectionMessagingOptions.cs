namespace CmCSP.Messaging;

public sealed class CollectionMessagingOptions
{
    public const string SectionName = "CollectionMessaging";

    public bool Enabled { get; set; }
    public string FullyQualifiedNamespace { get; set; } = string.Empty;
    public string QueueName { get; set; } = "cmcsp-collection";
    public int PartitionCount { get; set; } = 1;
}

public sealed record RunCostCollection(
    Guid RequestId,
    string Trigger,
    int PartitionIndex,
    int PartitionCount);

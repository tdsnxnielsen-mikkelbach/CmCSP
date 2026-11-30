using Azure.Core;
using Azure.Messaging.ServiceBus;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Text.Json;

namespace CmCSP.Messaging;

public sealed class CollectionCommandSender(
    ServiceBusSender sender,
    CollectionMessagingOptions options,
    ILogger<CollectionCommandSender> logger)
{
    public async Task<Guid> EnqueueAsync(
        string trigger,
        int? partitionCount = null,
        CancellationToken cancellationToken = default)
    {
        var requestId = Guid.NewGuid();
        var partitions = Math.Clamp(partitionCount ?? options.PartitionCount, 1, 20);
        var messages = Enumerable.Range(0, partitions)
            .Select(index =>
            {
                var command = new RunCostCollection(requestId, trigger, index, partitions);
                return new ServiceBusMessage(BinaryData.FromBytes(JsonSerializer.SerializeToUtf8Bytes(command)))
                {
                    MessageId = Guid.NewGuid().ToString("N"),
                    CorrelationId = requestId.ToString("N"),
                    ContentType = "application/json",
                    Subject = nameof(RunCostCollection)
                };
            })
            .ToArray();

        await sender.SendMessagesAsync(messages, cancellationToken);
        logger.LogInformation(
            "Queued collection request {RequestId} ({Trigger}) as {PartitionCount} partition message(s).",
            requestId, trigger, partitions);
        return requestId;
    }
}

public static class CollectionMessagingRegistration
{
    public static bool AddCollectionCommandSender(this IHostApplicationBuilder builder, TokenCredential credential)
    {
        var options = builder.Configuration.GetSection(CollectionMessagingOptions.SectionName)
            .Get<CollectionMessagingOptions>() ?? new CollectionMessagingOptions();
        if (!options.Enabled)
            return false;

        if (string.IsNullOrWhiteSpace(options.FullyQualifiedNamespace) ||
            Uri.CheckHostName(options.FullyQualifiedNamespace) != UriHostNameType.Dns)
            throw new InvalidOperationException(
                "CollectionMessaging:FullyQualifiedNamespace must be a Service Bus namespace host name.");
        if (string.IsNullOrWhiteSpace(options.QueueName))
            throw new InvalidOperationException("CollectionMessaging:QueueName must be configured.");

        options.PartitionCount = Math.Clamp(options.PartitionCount, 1, 20);
        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton(_ => new ServiceBusClient(options.FullyQualifiedNamespace, credential));
        builder.Services.AddSingleton(services =>
            services.GetRequiredService<ServiceBusClient>().CreateSender(options.QueueName));
        builder.Services.AddSingleton<CollectionCommandSender>();
        return true;
    }
}

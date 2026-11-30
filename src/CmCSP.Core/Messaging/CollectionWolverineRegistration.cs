using Azure.Core;
using Azure.Messaging.ServiceBus;
using CmCSP.Data;
using System.Reflection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Wolverine;
using Wolverine.AzureServiceBus;
using Wolverine.Postgresql;
using Wolverine.Util;

namespace CmCSP.Messaging;

public static class CollectionWolverineRegistration
{
    public static void AddCollectionWolverineConsumer(
        this IHostApplicationBuilder builder,
        TokenCredential credential,
        Assembly handlerAssembly)
    {
        var configuration = builder.Configuration;
        var options = configuration.GetSection(CollectionMessagingOptions.SectionName)
            .Get<CollectionMessagingOptions>() ?? new CollectionMessagingOptions();
        if (!options.Enabled)
            throw new InvalidOperationException("CollectionMessaging:Enabled must be true for the collector worker.");
        if (string.IsNullOrWhiteSpace(options.FullyQualifiedNamespace) ||
            Uri.CheckHostName(options.FullyQualifiedNamespace) != UriHostNameType.Dns)
            throw new InvalidOperationException(
                "CollectionMessaging:FullyQualifiedNamespace must be a Service Bus namespace host name.");
        if (string.IsNullOrWhiteSpace(options.QueueName))
            throw new InvalidOperationException("CollectionMessaging:QueueName must be configured.");
        if (string.IsNullOrWhiteSpace(configuration.GetConnectionString("Postgres")))
            throw new InvalidOperationException(
                "ConnectionStrings:Postgres is required for the durable Wolverine collector inbox.");
        if (!builder.Services.Any(service => service.ServiceType == typeof(NpgsqlDataSource)) &&
            !builder.AddCmCspAzurePostgres(credential))
            throw new InvalidOperationException(
                "ConnectionStrings:Postgres is required for the durable Wolverine collector inbox.");

        builder.UseWolverine(wolverine =>
        {
            wolverine.PersistMessagesWithPostgresqlUsingDataSourceFromContainer(
                schemaName: "wolverine");
            wolverine.UseAzureServiceBus(options.FullyQualifiedNamespace, credential)
                .SystemQueuesAreEnabled(false);
            wolverine.ListenToAzureServiceBusQueue(options.QueueName)
                .InteropWith(new CollectionRequestEnvelopeMapper())
                .UseDurableInbox();
            wolverine.Discovery.IncludeAssembly(handlerAssembly);
        });
    }
}

public sealed class CollectionRequestEnvelopeMapper : IAzureServiceBusEnvelopeMapper
{
    public void MapEnvelopeToOutgoing(Envelope envelope, ServiceBusMessage outgoing)
    {
        if (envelope.Data is null)
            throw new InvalidOperationException("Wolverine cannot publish a collection envelope without a body.");

        outgoing.Body = BinaryData.FromBytes(envelope.Data);
        outgoing.MessageId = envelope.Id.ToString("N");
        outgoing.CorrelationId = envelope.CorrelationId;
        outgoing.ContentType = "application/json";
        outgoing.Subject = envelope.MessageType;
    }

    public void MapIncomingToEnvelope(Envelope envelope, ServiceBusReceivedMessage incoming)
    {
        if (!string.Equals(incoming.Subject, nameof(RunCostCollection), StringComparison.Ordinal))
            throw new InvalidOperationException($"Unexpected collection queue message subject '{incoming.Subject}'.");

        envelope.Data = incoming.Body.ToArray();
        if (!Guid.TryParseExact(incoming.MessageId, "N", out var messageId))
            throw new InvalidOperationException("The collection queue message must have a GUID MessageId.");
        envelope.Id = messageId;
        envelope.CorrelationId = incoming.CorrelationId;
        envelope.MessageType = typeof(RunCostCollection).ToMessageTypeName();
    }
}

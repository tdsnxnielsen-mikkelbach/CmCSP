using System.Diagnostics;
using CmCSP.Messaging;
using CmCSP.Models;
using CmCSP.Services;
using Microsoft.Extensions.Logging;

public sealed class CostCollectionRunner(
    CostManagementOptions costOptions,
    ICostManagementService costService,
    CollectionAuditService audit,
    CustomerStore customerStore,
    CostCollectionContextAccessor collectionContextAccessor,
    SubscriptionStoreService subscriptionStore,
    AiUsageService aiUsage,
    ILogger<CostCollectionRunner> logger)
{
    private static readonly TimeSpan PartitionBarrierTimeout = TimeSpan.FromMinutes(25);
    private static readonly TimeSpan PartitionBarrierPollInterval = TimeSpan.FromSeconds(5);

    public async Task<CollectionAuditRecord> RunAsync(
        string trigger,
        string correlationId,
        int partitionIndex,
        int partitionCount)
    {
        if (partitionCount is < 1 or > 20 || partitionIndex < 0 || partitionIndex >= partitionCount)
            throw new ArgumentOutOfRangeException(nameof(partitionIndex), "Collection partition is outside the configured range.");

        _ = subscriptionStore;
        trigger = trigger.Trim().ToLowerInvariant();
        var replicaName = Environment.GetEnvironmentVariable("CONTAINER_APP_REPLICA_NAME") ?? Environment.MachineName;
        var startedUtc = DateTimeOffset.UtcNow;
        var stopwatch = Stopwatch.StartNew();
        long mainRows = 0, rgRows = 0, tagRows = 0, amortRows = 0;
        var subscriptionCount = 0;
        var auditRecord = new CollectionAuditRecord
        {
            Trigger = trigger,
            StartedUtc = startedUtc,
            ReplicaName = replicaName,
            CorrelationId = correlationId
        };

        try
        {
            var multiTenant = costOptions.MultiTenancy.Enabled && customerStore.IsEnabled;
            if (multiTenant)
            {
                var allCustomers = (await customerStore.GetActiveCustomersAsync())
                    .OrderBy(customer => customer.Id)
                    .ToList();
                var homeCustomer = await customerStore.GetHomeCustomerAsync();
                var homeCustomerId = homeCustomer?.Id ?? 0;
                var homeSubscriptions = costOptions.SubscriptionIds
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                var customers = partitionCount > 1
                    ? allCustomers.Where((_, index) => index % partitionCount == partitionIndex).ToList()
                    : allCustomers;

                logger.LogInformation(
                    "CostCollector[{CorrelationId}]: multi-tenant fan-out — partition {Index}/{Count} handling {Subset} of {Total} customer(s).",
                    correlationId, partitionIndex, partitionCount, customers.Count, allCustomers.Count);

                if (partitionIndex == 0 && homeCustomer is not null && homeSubscriptions.Count > 0)
                {
                    using (collectionContextAccessor.Push(new CostCollectionContext(new TenantScope
                    {
                        IsUnscoped = false,
                        IsPartner = false,
                        CustomerIds = [homeCustomer.Id],
                        TenantId = homeCustomer.TenantId
                    }, homeSubscriptions)))
                    {
                        subscriptionCount += homeSubscriptions.Count;
                        logger.LogInformation(
                            "CostCollector[{CorrelationId}]: collecting home tenant ({Subs} subscription(s)) from export blobs.",
                            correlationId, homeSubscriptions.Count);
                        var result = await costService.RefreshAsync();
                        var amortized = await costService.GetAmortizedMainCostDataAsync();
                        mainRows += result.Main;
                        rgRows += result.Rg;
                        tagRows += result.Tag;
                        amortRows += amortized.Count;
                        await CollectAiUsageAsync(correlationId);
                    }
                }

                foreach (var customer in customers)
                {
                    if (customer.Id == homeCustomerId)
                        continue;

                    var subscriptions = (await customerStore.GetSubscriptionIdsAsync(customer.Id)).ToList();
                    if (subscriptions.Count == 0)
                    {
                        logger.LogInformation(
                            "CostCollector[{CorrelationId}]: customer {Customer} has no mapped subscriptions — skipping.",
                            correlationId, customer.DisplayName);
                        continue;
                    }

                    using (collectionContextAccessor.Push(new CostCollectionContext(new TenantScope
                    {
                        IsUnscoped = false,
                        IsPartner = false,
                        CustomerIds = [customer.Id],
                        TenantId = customer.TenantId
                    }, subscriptions)))
                    {
                        subscriptionCount += subscriptions.Count;
                        logger.LogInformation(
                            "CostCollector[{CorrelationId}]: collecting customer {Customer} ({Subs} subscription(s)) via live Query API.",
                            correlationId, customer.DisplayName, subscriptions.Count);
                        var result = costService is BlobCostManagementService blobApi
                            ? await blobApi.RefreshFromApiAsync()
                            : await costService.RefreshAsync();
                        var amortized = await costService.GetAmortizedMainCostDataAsync();
                        mainRows += result.Main;
                        rgRows += result.Rg;
                        tagRows += result.Tag;
                        amortRows += amortized.Count;
                        await CollectAiUsageAsync(correlationId);
                    }
                }

                if (partitionIndex == 0 && costService is BlobCostManagementService blobAggregate)
                {
                    if (partitionCount > 1)
                        await WaitForOtherPartitionsAsync(correlationId, partitionCount);

                    try
                    {
                        using var context = collectionContextAccessor.Push(new CostCollectionContext(new TenantScope
                        {
                            IsUnscoped = false,
                            IsPartner = true,
                            CustomerIds = allCustomers.Select(customer => customer.Id).ToList(),
                            TenantId = costOptions.MultiTenancy.HomeTenantId
                        }));
                        await blobAggregate.RefreshScopedCacheFromStoreAsync();
                        logger.LogInformation(
                            "CostCollector[{CorrelationId}]: refreshed partner-aggregate cache for {Count} customer(s).",
                            correlationId, allCustomers.Count);
                    }
                    catch (Exception ex)
                    {
                        logger.LogWarning(ex,
                            "CostCollector[{CorrelationId}]: partner-aggregate cache refresh failed (will rebuild lazily).",
                            correlationId);
                    }
                }
            }
            else
            {
                var subscriptions = costOptions.SubscriptionIds;
                if (partitionCount > 1)
                {
                    var allSubscriptions = costOptions.SubscriptionIds
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .OrderBy(subscription => subscription, StringComparer.OrdinalIgnoreCase)
                        .ToList();
                    subscriptions = allSubscriptions
                        .Where((_, index) => index % partitionCount == partitionIndex)
                        .ToList();
                    logger.LogInformation(
                        "CostCollector[{CorrelationId}]: partition {Index}/{Count} handling {Subset} of {Total} subscription(s).",
                        correlationId, partitionIndex, partitionCount, subscriptions.Count, allSubscriptions.Count);
                }

                using (collectionContextAccessor.Push(new CostCollectionContext(
                    TenantScope.Unscoped,
                    partitionCount > 1 ? subscriptions : null)))
                {
                    subscriptionCount = subscriptions.Count;
                    logger.LogInformation(
                        "CostCollector[{CorrelationId}]: starting {Trigger} collection for {SubCount} subscription(s) on replica {Replica}.",
                        correlationId, trigger, subscriptionCount, replicaName);
                    var result = await costService.RefreshAsync();
                    var amortized = await costService.GetAmortizedMainCostDataAsync();
                    mainRows += result.Main;
                    rgRows += result.Rg;
                    tagRows += result.Tag;
                    amortRows += amortized.Count;
                    await CollectAiUsageAsync(correlationId);
                }
            }

            auditRecord.Status = "Success";
            logger.LogInformation(
                "CostCollector[{CorrelationId}]: collection complete. main={Main}, rg={Rg}, tag={Tag}, amort={Amort}.",
                correlationId, mainRows, rgRows, tagRows, amortRows);
        }
        catch (Exception ex)
        {
            auditRecord.Status = "Failed";
            auditRecord.Error = ex.Message;
            logger.LogError(ex, "CostCollector[{CorrelationId}]: collection failed.", correlationId);
        }

        stopwatch.Stop();
        auditRecord.SubscriptionCount = subscriptionCount;
        auditRecord.MainRows = (int)mainRows;
        auditRecord.RgRows = (int)rgRows;
        auditRecord.TagRows = (int)tagRows;
        auditRecord.AmortRows = (int)amortRows;
        auditRecord.FinishedUtc = DateTimeOffset.UtcNow;
        auditRecord.DurationMs = stopwatch.ElapsedMilliseconds;
        await audit.WriteAsync(auditRecord);
        logger.LogInformation(
            "CostCollector[{CorrelationId}]: {Status} in {DurationMs} ms (trigger={Trigger}).",
            correlationId, auditRecord.Status, auditRecord.DurationMs, trigger);
        return auditRecord;
    }

    // AI usage is supplementary: a failure must never fail the cost collection run.
    private async Task CollectAiUsageAsync(string correlationId)
    {
        try
        {
            await aiUsage.CollectAsync();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "CostCollector[{CorrelationId}]: AI usage collection failed.", correlationId);
        }
    }

    private async Task WaitForOtherPartitionsAsync(string correlationId, int partitionCount)
    {
        var separator = correlationId.LastIndexOf('-');
        if (separator <= 0)
            throw new InvalidOperationException(
                $"Partitioned collection correlation ID '{correlationId}' does not include its request ID.");

        var prefix = correlationId[..(separator + 1)];
        var expectedCorrelationIds = Enumerable.Range(1, partitionCount - 1)
            .Select(index => $"{prefix}{index}")
            .ToHashSet(StringComparer.Ordinal);
        var deadline = DateTimeOffset.UtcNow + PartitionBarrierTimeout;

        logger.LogInformation(
            "CostCollector[{CorrelationId}]: waiting for {PartitionCount} other partition(s) before refreshing partner cache.",
            correlationId, expectedCorrelationIds.Count);

        while (true)
        {
            var records = await audit.GetByCorrelationPrefixAsync(prefix);
            var completed = records
                .Where(record => expectedCorrelationIds.Contains(record.CorrelationId))
                .GroupBy(record => record.CorrelationId, StringComparer.Ordinal)
                .Select(group => group.OrderByDescending(record => record.FinishedUtc).First())
                .ToList();
            var failed = completed.Where(record => record.Status != "Success").ToList();
            if (failed.Count > 0)
                throw new InvalidOperationException(
                    $"Partner cache refresh skipped because collection partition(s) failed: {string.Join(", ", failed.Select(record => record.CorrelationId))}.");

            var completedIds = completed.Select(record => record.CorrelationId)
                .ToHashSet(StringComparer.Ordinal);
            var missing = expectedCorrelationIds.Except(completedIds, StringComparer.Ordinal).ToList();
            if (missing.Count == 0)
                return;
            if (DateTimeOffset.UtcNow >= deadline)
                throw new TimeoutException(
                    $"Timed out waiting for collection partition(s): {string.Join(", ", missing)}.");

            await Task.Delay(PartitionBarrierPollInterval);
        }
    }
}

public static class CostCollectionCommandHandler
{
    public static async Task Handle(RunCostCollection message, CostCollectionRunner runner)
    {
        var correlationId = $"{message.RequestId:N}-{message.PartitionIndex}";
        await runner.RunAsync(
            message.Trigger,
            correlationId,
            message.PartitionIndex,
            message.PartitionCount);
    }
}

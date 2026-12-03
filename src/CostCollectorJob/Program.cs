using CmCSP.Data;
using CmCSP.Messaging;
using CmCSP.Models;
using CmCSP.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;

var checkPostgres = args.Contains("--check-postgres", StringComparer.Ordinal);
var publishScheduled = args.Contains("--publish-scheduled", StringComparer.Ordinal);
var runAsWorker = args.Contains("--worker", StringComparer.Ordinal);
if (checkPostgres && args.Length != 1)
{
    Console.Error.WriteLine("--check-postgres cannot be combined with other arguments.");
    return 2;
}
if (publishScheduled && runAsWorker)
{
    Console.Error.WriteLine("--publish-scheduled cannot be combined with --worker.");
    return 2;
}

var hostArgs = args
    .Where(argument => argument is not "--check-postgres" and not "--publish-scheduled" and not "--worker")
    .ToArray();
var builder = Host.CreateApplicationBuilder(hostArgs);
var azureCredential = AzureCredentialFactory.Create();
builder.Services.AddSingleton(azureCredential);

var keyVaultUri = builder.Configuration["KeyVaultUri"];
if (!string.IsNullOrWhiteSpace(keyVaultUri))
    builder.Configuration.AddAzureKeyVault(new Uri(keyVaultUri), azureCredential);

if (checkPostgres)
{
    if (!builder.AddCmCspAzurePostgres(azureCredential))
    {
        Console.Error.WriteLine("Configure ConnectionStrings:Postgres before running --check-postgres.");
        return 1;
    }

    using var checkHost = builder.Build();
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    var dataSource = checkHost.Services.GetRequiredService<NpgsqlDataSource>();
    await using var command = dataSource.CreateCommand("SELECT 1");
    try
    {
        if (await command.ExecuteScalarAsync(timeout.Token) is not 1)
        {
            Console.Error.WriteLine("PostgreSQL connection check returned an unexpected result.");
            return 1;
        }
    }
    catch (OperationCanceledException) when (timeout.IsCancellationRequested)
    {
        Console.Error.WriteLine("PostgreSQL connection check timed out.");
        return 1;
    }
    catch (NpgsqlException ex)
    {
        Console.Error.WriteLine($"PostgreSQL connection check failed: {ex.Message}");
        return 1;
    }

    Console.WriteLine("PostgreSQL Entra connection check passed.");
    return 0;
}

var costOptions = builder.Configuration
    .GetSection(CostManagementOptions.SectionName)
    .Get<CostManagementOptions>() ?? new CostManagementOptions();
var ratesFromConfig = builder.Configuration
    .GetSection($"{CostManagementOptions.SectionName}:ExchangeRates")
    .Get<Dictionary<string, decimal>>();
if (ratesFromConfig is { Count: > 0 })
{
    foreach (var (currency, rate) in ratesFromConfig)
        costOptions.ExchangeRates[currency] = rate;
}

builder.Services.AddSingleton(costOptions);
builder.AddCmCspDbContextFactory(azureCredential);
builder.Services.AddMemoryCache();
builder.Services.AddHttpClient("AzureMgmt", client => client.Timeout = TimeSpan.FromSeconds(180));
if (costOptions.Redis.Enabled)
    builder.Services.AddSingleton<ICacheService, RedisCacheService>();
else
    builder.Services.AddSingleton<ICacheService, AzureStorageCacheService>();
builder.Services.AddSingleton<AzureTokenService>();
builder.Services.AddSingleton<DataLoadingStateService>();
builder.Services.AddSingleton<ExportProvisioningService>();
builder.Services.AddSingleton<SubscriptionStoreService>();
builder.Services.AddSingleton<CollectionAuditService>();
builder.Services.AddSingleton<CustomerStore>();
builder.Services.AddSingleton<TenantScopeAccessor>();
builder.Services.AddSingleton<CostCollectionContextAccessor>();

if (costOptions.ExportBlob.Enabled)
{
    builder.Services.AddSingleton<CostManagementService>();
    builder.Services.AddSingleton<ICostManagementService, BlobCostManagementService>();
}
else
{
    builder.Services.AddSingleton<ICostManagementService, CostManagementService>();
}

builder.Services.AddSingleton<CostCollectionRunner>();
builder.Services.AddSingleton<AiUsageService>();

if (publishScheduled)
{
    if (!builder.AddCollectionCommandSender(azureCredential))
    {
        Console.Error.WriteLine("CollectionMessaging:Enabled must be true for scheduled message publishing.");
        return 1;
    }

    using var publisherHost = builder.Build();
    await publisherHost.Services.GetRequiredService<CollectionCommandSender>()
        .EnqueueAsync("schedule");
    return 0;
}

if (runAsWorker)
{
    builder.AddCollectionWolverineConsumer(
        azureCredential,
        typeof(CostCollectionCommandHandler).Assembly);
    using var workerHost = builder.Build();
    await workerHost.RunAsync();
    return 0;
}

using var host = builder.Build();
var trigger = Environment.GetEnvironmentVariable("COLLECT_TRIGGER") ?? "manual";
var partitionCount = int.TryParse(Environment.GetEnvironmentVariable("COLLECT_PARTITION_COUNT"), out var configuredCount)
    ? Math.Clamp(configuredCount, 1, 20)
    : 1;
var partitionIndex = int.TryParse(Environment.GetEnvironmentVariable("COLLECT_PARTITION_INDEX"), out var configuredIndex)
    ? Math.Clamp(configuredIndex, 0, partitionCount - 1)
    : 0;
var auditRecord = await host.Services.GetRequiredService<CostCollectionRunner>()
    .RunAsync(trigger, Guid.NewGuid().ToString("N"), partitionIndex, partitionCount);
return auditRecord.Status == "Success" ? 0 : 1;

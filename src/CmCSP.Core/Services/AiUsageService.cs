using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using CmCSP.Data;
using CmCSP.Models;
using Microsoft.EntityFrameworkCore;

namespace CmCSP.Services;

/// <summary>
/// Collects daily AI (Azure OpenAI / Foundry) meter usage — cost, billed quantity and derived
/// token counts — per subscription via the Cost Management Query API into <c>AiUsageFact</c>,
/// and serves tenant-scoped reads for the AI Spend page. The Query API is used for every
/// subscription (home and customer tenants) because the export pipeline only keeps the meter
/// category, not the meter name and quantity needed for token-level reporting.
/// </summary>
public sealed class AiUsageService
{
    private const int MaxRateLimitRetries = 3;
    private const int SaveBatchSize = 5000;
    private static readonly TimeSpan DefaultRetryDelay = TimeSpan.FromSeconds(60);
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    private readonly IHttpClientFactory _httpFactory;
    private readonly AzureTokenService _tokenService;
    private readonly CostManagementOptions _options;
    private readonly IDbContextFactory<CmcspDbContext>? _dbFactory;
    private readonly CustomerStore? _customers;
    private readonly TenantScopeAccessor? _scopeAccessor;
    private readonly CostCollectionContextAccessor? _collectionContextAccessor;
    private readonly ILogger<AiUsageService> _logger;

    public AiUsageService(
        IHttpClientFactory httpFactory,
        AzureTokenService tokenService,
        CostManagementOptions options,
        ILogger<AiUsageService> logger,
        IDbContextFactory<CmcspDbContext>? dbFactory = null,
        CustomerStore? customers = null,
        TenantScopeAccessor? scopeAccessor = null,
        CostCollectionContextAccessor? collectionContextAccessor = null)
    {
        _httpFactory = httpFactory;
        _tokenService = tokenService;
        _options = options;
        _logger = logger;
        _dbFactory = dbFactory;
        _customers = customers;
        _scopeAccessor = scopeAccessor;
        _collectionContextAccessor = collectionContextAccessor;
    }

    public bool IsEnabled => _options.AiSpend.Enabled && _dbFactory is not null;

    private TenantScope Scope =>
        _collectionContextAccessor?.Current?.Scope ??
        _scopeAccessor?.Current ??
        TenantScope.Unscoped;

    // ── Collection (collector job) ────────────────────────────────────────────

    /// <summary>
    /// Collects AI usage for the subscriptions of the ambient collection context and upserts it.
    /// Best-effort per subscription: failures are logged and never fail the collection run.
    /// Returns the number of rows written.
    /// </summary>
    public async Task<int> CollectAsync(CancellationToken ct = default)
    {
        if (!IsEnabled)
            return 0;

        var subscriptions = _collectionContextAccessor?.Current?.SubscriptionIds?.ToList()
            ?? _options.SubscriptionIds.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (subscriptions.Count == 0)
            return 0;

        var scope = Scope;
        var tenantId = string.IsNullOrWhiteSpace(scope.TenantId) ? null : scope.TenantId;
        var (ownerId, ownerTenant) = await ResolveWriteOwnerAsync(scope, ct);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var incrementalFrom = new DateOnly(today.Year, today.Month, 1).AddMonths(-1);
        var written = 0;

        foreach (var subscriptionId in subscriptions)
        {
            try
            {
                var from = await HasHistoryAsync(subscriptionId, ct)
                    ? incrementalFrom
                    : today.AddDays(-Math.Clamp(_options.AiSpend.BackfillDays, 1, 364));
                var facts = await QuerySubscriptionAsync(subscriptionId, tenantId, from, today, ownerId, ownerTenant, ct);
                written += await UpsertAsync(subscriptionId, from, facts, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "AI usage collection failed for subscription {SubscriptionId}.", subscriptionId);
            }
        }

        _logger.LogInformation(
            "AI usage collection wrote {Rows} row(s) for {Count} subscription(s).", written, subscriptions.Count);
        return written;
    }

    private async Task<bool> HasHistoryAsync(string subscriptionId, CancellationToken ct)
    {
        await using var db = await _dbFactory!.CreateDbContextAsync(ct);
        return await db.AiUsageFacts.AnyAsync(f => f.SubscriptionId == subscriptionId, ct);
    }

    private async Task<List<AiUsageFact>> QuerySubscriptionAsync(
        string subscriptionId,
        string? tenantId,
        DateOnly from,
        DateOnly to,
        long ownerId,
        string ownerTenant,
        CancellationToken ct)
    {
        var url = $"https://management.azure.com/subscriptions/{subscriptionId}" +
                  $"/providers/Microsoft.CostManagement/query?api-version={_options.ApiVersion}";
        var body = new
        {
            type = "ActualCost",
            timeframe = "Custom",
            timePeriod = new { from = from.ToString("yyyy-MM-dd"), to = to.ToString("yyyy-MM-dd") },
            dataset = new
            {
                granularity = "Daily",
                aggregation = new
                {
                    totalCost = new { name = "PreTaxCost", function = "Sum" },
                    totalQuantity = new { name = "UsageQuantity", function = "Sum" }
                },
                grouping = new[]
                {
                    new { type = "Dimension", name = "MeterSubCategory" },
                    new { type = "Dimension", name = "Meter" },
                    new { type = "Dimension", name = "UnitOfMeasure" }
                },
                filter = new
                {
                    dimensions = new
                    {
                        name = "MeterCategory",
                        @operator = "In",
                        values = _options.AiSpend.MeterCategories.Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
                    }
                }
            }
        };

        var accum = new Dictionary<string, AiUsageFact>(StringComparer.OrdinalIgnoreCase);
        string? next = url;
        var first = true;
        while (!string.IsNullOrEmpty(next))
        {
            var props = await SendAsync(next, first ? body : null, tenantId, ct);
            first = false;
            if (props is null)
                break;

            var colMap = props.Columns
                .Select((c, i) => (Name: c.Name.ToLowerInvariant(), Index: i))
                .ToDictionary(x => x.Name, x => x.Index);

            foreach (var row in props.Rows)
            {
                if (!TryParseDate(GetInt(row, colMap, "usagedate"), out var date))
                    continue;

                var cost = GetDecimal(row, colMap, "pretaxcost");
                var quantity = GetDecimal(row, colMap, "usagequantity");
                if (cost == 0m && quantity == 0m)
                    continue;

                var currency = GetString(row, colMap, "currency");
                var meter = GetString(row, colMap, "meter");
                var subCategory = GetString(row, colMap, "metersubcategory");
                var unit = GetString(row, colMap, "unitofmeasure");
                var key = $"{date:yyyyMMdd}|{subCategory}|{meter}|{unit}|{currency}";

                if (accum.TryGetValue(key, out var existing))
                {
                    existing.Cost += cost;
                    existing.NormalizedCost += NormaliseCurrency(cost, currency);
                    existing.Quantity += quantity;
                    existing.Tokens += AiMeterClassifier.ToTokens(quantity, meter, unit);
                    continue;
                }

                accum[key] = new AiUsageFact
                {
                    UsageDate = date,
                    SubscriptionId = subscriptionId,
                    MeterSubCategory = subCategory,
                    Meter = meter,
                    UnitOfMeasure = unit,
                    Model = AiMeterClassifier.ExtractModel(meter),
                    TokenType = AiMeterClassifier.ClassifyTokenType(meter, unit),
                    Quantity = quantity,
                    Tokens = AiMeterClassifier.ToTokens(quantity, meter, unit),
                    Cost = cost,
                    Currency = currency,
                    NormalizedCost = NormaliseCurrency(cost, currency),
                    CustomerId = ownerId,
                    TenantId = ownerTenant
                };
            }

            next = props.NextLink;
        }

        return [.. accum.Values];
    }

    private async Task<CostApiProperties?> SendAsync(string url, object? body, string? tenantId, CancellationToken ct)
    {
        using var client = _httpFactory.CreateClient("AzureMgmt");
        for (var attempt = 0; ; attempt++)
        {
            var token = await _tokenService.GetAccessTokenAsync(tenantId, ct);
            using var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, url);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            if (body is not null)
                request.Content = JsonContent.Create(body, options: JsonOpts);

            using var response = await client.SendAsync(request, ct);
            if (response.StatusCode == HttpStatusCode.TooManyRequests && attempt < MaxRateLimitRetries)
            {
                var delay = RetryDelay(response);
                _logger.LogInformation(
                    "AI usage query rate-limited; retrying in {Seconds}s (attempt {Attempt}/{Max}).",
                    delay.TotalSeconds, attempt + 1, MaxRateLimitRetries);
                await Task.Delay(delay, ct);
                continue;
            }

            if (!response.IsSuccessStatusCode)
            {
                var error = await response.Content.ReadAsStringAsync(ct);
                throw new HttpRequestException(
                    $"AI usage query returned {(int)response.StatusCode}: {error}", null, response.StatusCode);
            }

            var payload = await response.Content.ReadFromJsonAsync<CostApiResponse>(JsonOpts, ct);
            return payload?.Properties;
        }
    }

    private static TimeSpan RetryDelay(HttpResponseMessage response)
    {
        if (response.Headers.RetryAfter?.Delta is { } delta && delta > TimeSpan.Zero)
            return delta;

        foreach (var header in response.Headers)
        {
            if (header.Key.EndsWith("retry-after", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(header.Value.FirstOrDefault(), out var seconds) && seconds > 0)
                return TimeSpan.FromSeconds(seconds);
        }

        return DefaultRetryDelay;
    }

    private async Task<int> UpsertAsync(
        string subscriptionId, DateOnly from, List<AiUsageFact> incoming, CancellationToken ct)
    {
        await using var db = await _dbFactory!.CreateDbContextAsync(ct);
        var existing = await db.AiUsageFacts
            .Where(f => f.SubscriptionId == subscriptionId && f.UsageDate >= from)
            .ToDictionaryAsync(NaturalKey, f => f, StringComparer.OrdinalIgnoreCase, ct);

        var pending = 0;
        foreach (var fact in incoming)
        {
            if (existing.Remove(NaturalKey(fact), out var current))
            {
                current.Model = fact.Model;
                current.TokenType = fact.TokenType;
                current.Quantity = fact.Quantity;
                current.Tokens = fact.Tokens;
                current.Cost = fact.Cost;
                current.NormalizedCost = fact.NormalizedCost;
                current.CustomerId = fact.CustomerId;
                current.TenantId = fact.TenantId;
            }
            else
            {
                db.AiUsageFacts.Add(fact);
            }

            if (++pending >= SaveBatchSize)
            {
                await db.SaveChangesAsync(ct);
                pending = 0;
            }
        }

        // Rows still left in the re-queried window no longer exist at the source (e.g. a
        // re-rated meter), so drop them to keep the store consistent with Cost Management.
        if (existing.Count > 0)
            db.AiUsageFacts.RemoveRange(existing.Values);

        await db.SaveChangesAsync(ct);
        return incoming.Count;
    }

    private static string NaturalKey(AiUsageFact f) =>
        $"{f.UsageDate:yyyyMMdd}|{f.MeterSubCategory}|{f.Meter}|{f.UnitOfMeasure}|{f.Currency}";

    private async Task<(long CustomerId, string TenantId)> ResolveWriteOwnerAsync(TenantScope scope, CancellationToken ct)
    {
        if (!scope.IsUnscoped && scope.CustomerIds.Count == 1)
            return (scope.CustomerIds[0], scope.TenantId);

        if (_customers is { IsEnabled: true })
        {
            var home = await _customers.GetHomeCustomerAsync(ct);
            if (home is not null) return (home.Id, home.TenantId);
        }

        return (0L, string.Empty);
    }

    // ── Reads (web app) ───────────────────────────────────────────────────────

    /// <summary>Returns AI usage since <paramref name="from"/> for the current tenant scope.</summary>
    public async Task<List<AiUsageRow>> GetUsageAsync(DateOnly from, CancellationToken ct = default)
    {
        if (!IsEnabled)
            return [];

        var scope = Scope;
        if (scope.IsDenied || (!scope.IsUnscoped && scope.CustomerIds.Count == 0))
            return [];

        await using var db = await _dbFactory!.CreateDbContextAsync(ct);
        var query = db.AiUsageFacts.AsNoTracking().Where(f => f.UsageDate >= from);
        if (!scope.IsUnscoped)
        {
            var ids = scope.CustomerIds;
            query = query.Where(f => ids.Contains(f.CustomerId));
        }

        return await query
            .Select(f => new AiUsageRow(
                f.UsageDate,
                f.SubscriptionId,
                f.MeterSubCategory,
                f.Meter,
                f.Model,
                f.TokenType,
                f.UnitOfMeasure,
                f.Tokens,
                f.NormalizedCost,
                f.CustomerId,
                f.TenantId))
            .ToListAsync(ct);
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private decimal NormaliseCurrency(decimal cost, string fromCurrency)
    {
        if (string.IsNullOrWhiteSpace(fromCurrency) ||
            fromCurrency.Equals(_options.TargetCurrency, StringComparison.OrdinalIgnoreCase))
            return cost;

        return _options.ExchangeRates.TryGetValue(fromCurrency, out var rate) ? cost * rate : cost;
    }

    private static decimal GetDecimal(List<JsonElement> row, Dictionary<string, int> map, string col) =>
        map.TryGetValue(col, out var idx) && idx < row.Count && row[idx].ValueKind == JsonValueKind.Number
            ? row[idx].GetDecimal()
            : 0m;

    private static string GetString(List<JsonElement> row, Dictionary<string, int> map, string col) =>
        map.TryGetValue(col, out var idx) && idx < row.Count && row[idx].ValueKind == JsonValueKind.String
            ? row[idx].GetString() ?? string.Empty
            : string.Empty;

    private static int GetInt(List<JsonElement> row, Dictionary<string, int> map, string col) =>
        map.TryGetValue(col, out var idx) && idx < row.Count && row[idx].ValueKind == JsonValueKind.Number
            ? row[idx].GetInt32()
            : 0;

    private static bool TryParseDate(int yyyymmdd, out DateOnly date)
    {
        date = default;
        if (yyyymmdd <= 0)
            return false;
        try
        {
            date = new DateOnly(yyyymmdd / 10000, yyyymmdd / 100 % 100, yyyymmdd % 100);
            return true;
        }
        catch (ArgumentOutOfRangeException)
        {
            return false;
        }
    }
}

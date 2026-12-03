namespace CmCSP.Models;

/// <summary>One day of AI meter usage for a subscription, read from the durable store.</summary>
public sealed record AiUsageRow(
    DateOnly Date,
    string SubscriptionId,
    string MeterSubCategory,
    string Meter,
    string Model,
    string TokenType,
    string UnitOfMeasure,
    decimal Tokens,
    decimal NormalizedCost,
    long CustomerId,
    string TenantId);

public enum AiSpendLevel
{
    Ok,
    Warning,
    OverBudget
}

/// <summary>Current-month AI spend evaluated against the budget and the previous month.</summary>
public sealed record AiSpendStatus(
    decimal MonthToDate,
    decimal Forecast,
    decimal Budget,
    decimal PercentUsed,
    decimal ForecastPercent,
    decimal PreviousPeriod,
    decimal? GrowthPercent,
    DateOnly? LatestDataDate,
    AiSpendLevel Level,
    IReadOnlyList<string> Reasons);

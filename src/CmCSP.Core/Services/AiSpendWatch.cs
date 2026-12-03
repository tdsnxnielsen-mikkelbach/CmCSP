using CmCSP.Models;

namespace CmCSP.Services;

/// <summary>
/// Evaluates current-month AI spend against the monthly budget (actual and run-rate forecast)
/// and against the same period of the previous month. Pure computation over daily totals.
/// </summary>
public static class AiSpendWatch
{
    public static AiSpendStatus Evaluate(
        IEnumerable<(DateOnly Date, decimal Cost)> daily,
        DateOnly today,
        decimal budget,
        decimal warningPercent,
        decimal growthWarningPercent,
        string currency)
    {
        var monthStart = new DateOnly(today.Year, today.Month, 1);
        var prevStart = monthStart.AddMonths(-1);
        var days = daily.ToList();

        var current = days.Where(d => d.Date >= monthStart && d.Date <= today).ToList();
        var monthToDate = current.Sum(d => d.Cost);
        DateOnly? latest = current.Count > 0 ? current.Max(d => d.Date) : null;

        // Forecast from the run-rate through the latest day with data (exports lag ~1 day).
        var elapsed = latest?.Day ?? 0;
        var daysInMonth = DateTime.DaysInMonth(today.Year, today.Month);
        var forecast = elapsed > 0 ? monthToDate / elapsed * daysInMonth : 0m;

        // Compare against the same number of days at the start of the previous month.
        var prevEnd = prevStart.AddDays(Math.Min(Math.Max(elapsed, 1), DateTime.DaysInMonth(prevStart.Year, prevStart.Month)) - 1);
        var previous = days.Where(d => d.Date >= prevStart && d.Date <= prevEnd).Sum(d => d.Cost);
        decimal? growth = previous > 0 && elapsed > 0 ? (monthToDate - previous) / previous * 100m : null;

        var percentUsed = budget > 0 ? monthToDate / budget * 100m : 0m;
        var forecastPercent = budget > 0 ? forecast / budget * 100m : 0m;

        var level = AiSpendLevel.Ok;
        var reasons = new List<string>();
        if (budget > 0)
        {
            if (monthToDate >= budget)
            {
                level = AiSpendLevel.OverBudget;
                reasons.Add($"Month-to-date AI spend {monthToDate:N0} {currency} has exceeded the {budget:N0} {currency} budget.");
            }
            else
            {
                if (percentUsed >= warningPercent)
                {
                    level = AiSpendLevel.Warning;
                    reasons.Add($"Month-to-date AI spend is {percentUsed:N0}% of the {budget:N0} {currency} budget.");
                }
                if (forecast >= budget)
                {
                    level = AiSpendLevel.Warning;
                    reasons.Add($"Forecast {forecast:N0} {currency} will exceed the {budget:N0} {currency} budget this month.");
                }
            }
        }

        if (growth is { } g && g >= growthWarningPercent)
        {
            if (level == AiSpendLevel.Ok) level = AiSpendLevel.Warning;
            reasons.Add($"AI spend is up {g:N0}% versus the same period last month ({previous:N0} → {monthToDate:N0} {currency}).");
        }

        return new AiSpendStatus(
            monthToDate,
            forecast,
            budget,
            percentUsed,
            forecastPercent,
            previous,
            growth,
            latest,
            level,
            reasons);
    }
}

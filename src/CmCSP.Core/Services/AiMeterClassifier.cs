using System.Globalization;
using System.Text.RegularExpressions;

namespace CmCSP.Services;

/// <summary>
/// Derives the model, token type and absolute token count from Azure OpenAI / Foundry meter
/// names such as "gpt 4.1 mini cached Inp glbl Tokens" or "6.1-sol ShortCo Opt Std DZ 1M Tokens".
/// </summary>
public static partial class AiMeterClassifier
{
    public const string Input = "Input";
    public const string CachedInput = "Cached input";
    public const string CacheWrite = "Cache write";
    public const string Output = "Output";
    public const string Embedding = "Embedding";
    public const string OtherTokens = "Other tokens";
    public const string NonToken = "Non-token";

    // Deployment-type, direction and unit words that are not part of the model name.
    private static readonly HashSet<string> NoiseWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "inp", "input", "outp", "output", "opt", "out", "cached", "cache", "cd", "wr", "read", "write",
        "glbl", "global", "std", "standard", "dz", "datazone", "rgnl", "regional", "tokens", "token",
        "1k", "1m", "prvsnd", "provisioned"
    };

    public static bool IsTokenMeter(string meter, string unitOfMeasure) =>
        meter.Contains("token", StringComparison.OrdinalIgnoreCase) ||
        unitOfMeasure.Contains("token", StringComparison.OrdinalIgnoreCase);

    /// <summary>Converts a quantity in <paramref name="unitOfMeasure"/> units to an absolute count.</summary>
    public static decimal ToTokens(decimal quantity, string meter, string unitOfMeasure) =>
        IsTokenMeter(meter, unitOfMeasure) ? quantity * UnitMultiplier(unitOfMeasure) : 0m;

    /// <summary>Parses units such as "1K", "1M", "10K Tokens", "1 Million" or "1000" into a multiplier.</summary>
    public static decimal UnitMultiplier(string unitOfMeasure)
    {
        var match = UnitPattern().Match(unitOfMeasure ?? string.Empty);
        if (!match.Success)
            return 1m;

        var number = decimal.Parse(match.Groups["n"].Value, CultureInfo.InvariantCulture);
        var suffix = match.Groups["s"].Value.ToLowerInvariant();
        var scale = suffix switch
        {
            "k" or "thousand" => 1_000m,
            "m" or "million" => 1_000_000m,
            "b" or "billion" => 1_000_000_000m,
            _ => 1m
        };
        return number * scale;
    }

    public static string ClassifyTokenType(string meter, string unitOfMeasure)
    {
        if (!IsTokenMeter(meter, unitOfMeasure))
            return NonToken;

        var words = Words(meter);
        bool Has(string w) => words.Contains(w);

        if (meter.Contains("embedding", StringComparison.OrdinalIgnoreCase))
            return Embedding;
        if (Has("cd") && Has("wr") || meter.Contains("cache write", StringComparison.OrdinalIgnoreCase))
            return CacheWrite;
        if (Has("cached") || Has("cd") || meter.Contains("cache read", StringComparison.OrdinalIgnoreCase))
            return CachedInput;
        if (Has("outp") || Has("output") || Has("opt") || Has("out"))
            return Output;
        if (Has("inp") || Has("input") || Has("in"))
            return Input;
        return OtherTokens;
    }

    /// <summary>Returns a normalised model label, e.g. "gpt 4.1 mini" or "6.1 sol shortco".</summary>
    public static string ExtractModel(string meter)
    {
        var kept = meter
            .Replace('-', ' ')
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(w => !NoiseWords.Contains(w))
            .Select(w => w.ToLowerInvariant())
            .ToList();
        return kept.Count == 0 ? meter.Trim() : string.Join(' ', kept);
    }

    private static HashSet<string> Words(string meter) =>
        meter.Replace('-', ' ')
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    [GeneratedRegex(@"^\s*(?<n>\d+(?:\.\d+)?)\s*(?<s>k|m|b|thousand|million|billion)?\b", RegexOptions.IgnoreCase)]
    private static partial Regex UnitPattern();
}

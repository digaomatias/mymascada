using System.Collections.Concurrent;
using System.Text.RegularExpressions;

namespace MyMascada.Domain.Common;

/// <summary>
/// Evaluates user-supplied rule patterns. Patterns run on the linear-time NonBacktracking engine,
/// the same engine the MCP tools validate new patterns against. Older patterns that need
/// backtracking-only constructs (backreferences, lookarounds) fall back to the backtracking
/// engine with a short match timeout, so existing rules keep working.
/// </summary>
public static class RuleRegularExpression
{
    private const int MaxCachedPatterns = 512;
    // NonBacktracking runs in linear time, so its timeout is only a safety net; it must also absorb
    // the one-off lazy construction cost on a busy host. The backtracking fallback keeps a tight bound.
    private static readonly TimeSpan LinearMatchTimeout = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan BacktrackingMatchTimeout = TimeSpan.FromMilliseconds(25);
    private static readonly ConcurrentDictionary<(string Pattern, RegexOptions Options), Regex?> Cache = new();

    public static bool IsMatch(string input, string pattern, RegexOptions options)
    {
        var regex = GetRegex(pattern, options);
        if (regex is null)
            return false;

        try
        {
            return regex.IsMatch(input);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    private static Regex? GetRegex(string pattern, RegexOptions options)
    {
        if (Cache.TryGetValue((pattern, options), out var cached))
            return cached;

        if (Cache.Count >= MaxCachedPatterns)
            Cache.Clear();

        return Cache.GetOrAdd((pattern, options), static key => Create(key.Pattern, key.Options));
    }

    private static Regex? Create(string pattern, RegexOptions options)
    {
        try
        {
            return new Regex(pattern, options | RegexOptions.NonBacktracking, LinearMatchTimeout);
        }
        catch (NotSupportedException)
        {
            // Pattern uses a construct NonBacktracking does not support.
        }
        catch (ArgumentOutOfRangeException)
        {
            // Options such as RightToLeft or ECMAScript cannot be combined with NonBacktracking.
        }
        catch (ArgumentException)
        {
            return null;
        }

        try
        {
            return new Regex(pattern, options, BacktrackingMatchTimeout);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }
}

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

[assembly: InternalsVisibleTo("MyMascada.Tests.Unit")]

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
    // Lookups stay lock-free; inserts and evictions take this lock so the size check, the clear
    // and the insert happen as one step and the cache never grows past its cap.
    private static readonly object CacheWriteLock = new();

    internal const int CacheCapacity = MaxCachedPatterns;

    /// <summary>Number of cached patterns; exposed for tests.</summary>
    internal static int CachedPatternCount => Cache.Count;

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
        var key = (pattern, options);
        if (Cache.TryGetValue(key, out var cached))
            return cached;

        // Build outside the lock so a slow pattern doesn't block other threads' inserts.
        var created = Create(pattern, options);
        lock (CacheWriteLock)
        {
            if (Cache.TryGetValue(key, out cached))
                return cached;

            if (Cache.Count >= MaxCachedPatterns)
                Cache.Clear();

            Cache[key] = created;
            return created;
        }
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

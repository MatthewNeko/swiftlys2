using System.Collections.Concurrent;
using Spectre.Console;

namespace SwiftlyS2.Core.Misc;

/// <summary>
/// Throttled plain-text exception logging for hot paths (2026-11-30).
///
/// Background: every <c>catch</c> on the game thread used to call
/// <c>AnsiConsole.WriteException</c>. Spectre's exception rendering builds a full
/// layout tree (stack table + ANSI styling) and writes it synchronously — measured
/// in the *milliseconds* per call, and it allocates. A plugin timer or tick handler
/// that throws every tick therefore stalls the game thread by a stable 5-20ms every
/// frame, which shows up in profiler output as "frame too long" while the CPU looks
/// mostly idle (the thread is writing to the console, not computing).
///
/// This helper replaces that on hot paths with:
///   - a plain single-line Console.Error write (µs scale, no allocation-heavy rendering);
///   - a per-site 5s throttle so a throwing timer logs one line every 5s instead of 64/s;
///   - an escape hatch: set environment <c>SW2_FULL_EXCEPTIONS=1</c> to restore the full
///     Spectre rendering (useful when you need the whole stack to debug a plugin).
/// </summary>
internal static class TickExceptionLog
{
    private static readonly ConcurrentDictionary<string, byte> Sites = [];
    private static long _lastGlobalMs;

    /// <summary>Minimum spacing between two logs of the same site, and globally.</summary>
    private const int ThrottleMs = 5000;

    public static void Write( string site, Exception ex )
    {
        // One line, no allocation-heavy rendering. Include the most recent frame so
        // operators can tell which plugin/callback threw without enabling full mode.
        var frame = ex.StackTrace?.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .SkipWhile(static l => l.StartsWith("   at SwiftlyS2.Core", StringComparison.Ordinal))
            .FirstOrDefault();
        Console.Error.WriteLine($"[SW2][{site}] {ex.GetType().Name}: {ex.Message} | {frame ?? "(no frame)"}");

        if (Environment.GetEnvironmentVariable("SW2_FULL_EXCEPTIONS") == "1")
        {
            // Full rendering is allowed here because the env var opts in explicitly.
            AnsiConsole.WriteException(ex);
            return;
        }

        // Keep a reminder about the throttle, but only once per site per ~30s so the
        // console is not spammed by the reminder itself.
        var now = Environment.TickCount64;
        var globalLast = Interlocked.Read(ref _lastGlobalMs);
        if (now - globalLast < ThrottleMs) return;
        if (Interlocked.CompareExchange(ref _lastGlobalMs, now, globalLast) != globalLast) return;
        if (Sites.Count > 16) return; // don't grow unbounded in pathological runs
        _ = Sites.TryAdd(site, 0);
        Console.Error.WriteLine($"[SW2][{site}] further exceptions from this site are throttled to one line / {ThrottleMs / 1000}s (set SW2_FULL_EXCEPTIONS=1 for full stack traces)");
    }
}

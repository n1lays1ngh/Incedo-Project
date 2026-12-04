using Npgsql;

namespace Bank.Infrastructure;

/// <summary>
/// Lambda freezes the process between requests, and Neon closes idle connections (and suspends its compute
/// after a few minutes). A pooled connection that died while we were frozen fails on its first use with
/// "Exception while reading from stream". Retrying is not an option because use cases run explicit transactions,
/// so instead: when no request has arrived for a while, drop the idle pooled connections before the next one.
/// The cost is one fresh connection after an idle gap; busy periods keep using the pool as normal.
/// </summary>
public sealed class IdleConnectionGuard
{
    public static readonly TimeSpan IdleLimit = TimeSpan.FromSeconds(60);

    // Wall-clock time, so the gap is measured even while the process was frozen.
    private long lastRequestTicks = DateTime.UtcNow.Ticks;

    /// <summary>Call at the start of every request. Returns true when the pool was cleared.</summary>
    public bool BeforeRequest()
    {
        var now = DateTime.UtcNow.Ticks;
        var last = Interlocked.Exchange(ref lastRequestTicks, now);
        if (now - last < IdleLimit.Ticks) return false;

        NpgsqlConnection.ClearAllPools();
        return true;
    }
}

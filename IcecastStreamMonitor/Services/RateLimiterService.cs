using System.Collections.Concurrent;

namespace IcecastStreamMonitor.Services;

/// <summary>
/// Thread-safe sliding window rate limiter to protect authentication and ingest endpoints from brute-force attacks.
/// </summary>
public class RateLimiterService
{
    private readonly ConcurrentDictionary<string, List<DateTime>> _failedAttempts = new(StringComparer.OrdinalIgnoreCase);
    private readonly int _maxAttempts;
    private readonly TimeSpan _window;

    public RateLimiterService(int maxAttempts = 5, int windowSeconds = 60)
    {
        _maxAttempts = maxAttempts;
        _window = TimeSpan.FromSeconds(windowSeconds);
    }

    /// <summary>
    /// Checks if an IP is currently blocked due to exceeding allowed failure attempts.
    /// </summary>
    public bool IsBlocked(string ip)
    {
        if (string.IsNullOrWhiteSpace(ip) || ip == "127.0.0.1" || ip == "::1" || ip == "localhost")
            return false;

        if (!_failedAttempts.TryGetValue(ip, out var attempts))
            return false;

        var cutoff = DateTime.UtcNow - _window;
        lock (attempts)
        {
            attempts.RemoveAll(t => t < cutoff);
            return attempts.Count >= _maxAttempts;
        }
    }

    /// <summary>
    /// Records a failed authentication attempt for an IP.
    /// </summary>
    public void RecordFailure(string ip)
    {
        if (string.IsNullOrWhiteSpace(ip) || ip == "127.0.0.1" || ip == "::1" || ip == "localhost")
            return;

        var attempts = _failedAttempts.GetOrAdd(ip, _ => new List<DateTime>());
        var now = DateTime.UtcNow;
        var cutoff = now - _window;
        lock (attempts)
        {
            attempts.RemoveAll(t => t < cutoff);
            attempts.Add(now);
        }
    }

    /// <summary>
    /// Clears failure history upon successful authentication.
    /// </summary>
    public void RecordSuccess(string ip)
    {
        if (string.IsNullOrWhiteSpace(ip)) return;
        _failedAttempts.TryRemove(ip, out _);
    }
}

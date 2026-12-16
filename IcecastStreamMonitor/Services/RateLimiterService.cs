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
    private readonly bool _exemptLocalhost;

    public RateLimiterService(int maxAttempts = 5, int windowSeconds = 60, bool exemptLocalhost = true)
    {
        _maxAttempts = maxAttempts;
        _window = TimeSpan.FromSeconds(windowSeconds);
        _exemptLocalhost = exemptLocalhost;
    }

    private bool IsExempt(string ip) =>
        string.IsNullOrWhiteSpace(ip) ||
        (_exemptLocalhost && (ip == "127.0.0.1" || ip == "::1" || ip == "localhost"));

    /// <summary>
    /// Checks if an IP is currently blocked due to exceeding allowed failure attempts.
    /// </summary>
    public bool IsBlocked(string ip)
    {
        if (IsExempt(ip))
            return false;

        if (!_failedAttempts.TryGetValue(ip, out var attempts))
            return false;

        var cutoff = DateTime.UtcNow - _window;
        lock (attempts)
        {
            attempts.RemoveAll(t => t < cutoff);
            if (attempts.Count == 0)
            {
                _failedAttempts.TryRemove(ip, out _);
                return false;
            }
            return attempts.Count >= _maxAttempts;
        }
    }

    /// <summary>
    /// Records a failed authentication attempt for an IP.
    /// </summary>
    public void RecordFailure(string ip)
    {
        if (IsExempt(ip))
            return;

        var now = DateTime.UtcNow;
        var cutoff = now - _window;

        if (_failedAttempts.Count >= 1024)
        {
            foreach (var kv in _failedAttempts)
            {
                lock (kv.Value)
                {
                    kv.Value.RemoveAll(t => t < cutoff);
                    if (kv.Value.Count == 0)
                    {
                        _failedAttempts.TryRemove(kv.Key, out _);
                    }
                }
            }
        }

        var attempts = _failedAttempts.GetOrAdd(ip, _ => new List<DateTime>());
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

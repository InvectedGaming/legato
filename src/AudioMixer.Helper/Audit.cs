using System.Diagnostics;

namespace AudioMixer.Helper;

/// <summary>Who sent a request (for the audit log).</summary>
/// <param name="ProcessId">Client process id (GetNamedPipeClientProcessId), 0 if unknown.</param>
/// <param name="User">Client account name, if it could be read.</param>
/// <param name="Sid">Client account SID, read from the client's token (identification-level impersonation). Rate limits are per SID.</param>
public sealed record ClientInfo(uint ProcessId, string? User, string? Sid = null)
{
    public override string ToString() => $"pid {ProcessId}{(User is null ? "" : ", user " + User)}{(Sid is null ? "" : ", sid " + Sid)}";
}

public enum AuditKind
{
    Renamed = 1000,
    Restored = 1001,
    Rejected = 2000,
    RateLimited = 2001,
    /// <summary>Summary of audit events dropped by <see cref="RateLimitedAudit"/>.</summary>
    Suppressed = 2002,
    Failed = 3000,
    Started = 100,
}

/// <summary>Audit trail of every state-changing request and every rejection.</summary>
public interface IAuditLog
{
    void Write(AuditKind kind, string message);
}

/// <summary>Writes to the Windows Application event log, source "audiomixer helper" (created by install-helper.ps1).</summary>
public sealed class EventLogAudit : IAuditLog
{
    public const string Source = "audiomixer helper";

    public void Write(AuditKind kind, string message)
    {
        var type = kind switch
        {
            AuditKind.Rejected or AuditKind.RateLimited or AuditKind.Suppressed => EventLogEntryType.Warning,
            AuditKind.Failed => EventLogEntryType.Error,
            _ => EventLogEntryType.Information,
        };
        try { EventLog.WriteEntry(Source, message, type, (int)kind); }
        catch { /* never fail a request because the log is unavailable */ }
    }
}

/// <summary>Sliding-window limit: at most <c>max</c> events per <c>window</c>.</summary>
public sealed class SlidingWindowLimiter
{
    private readonly int _max;
    private readonly TimeSpan _window;
    private readonly Func<DateTime> _clock;
    private readonly Queue<DateTime> _hits = new();
    private readonly object _lock = new();

    public SlidingWindowLimiter(int max, TimeSpan window, Func<DateTime>? clock = null)
    {
        _max = max;
        _window = window;
        _clock = clock ?? (() => DateTime.UtcNow);
    }

    public bool TryAcquire()
    {
        lock (_lock)
        {
            var now = _clock();
            while (_hits.Count > 0 && now - _hits.Peek() >= _window) _hits.Dequeue();
            if (_hits.Count >= _max) return false;
            _hits.Enqueue(now);
            return true;
        }
    }
}

/// <summary>One <see cref="SlidingWindowLimiter"/> per client key (the client's SID), so one client cannot use up another's budget.</summary>
public sealed class PerClientLimiter
{
    private readonly Func<SlidingWindowLimiter> _factory;
    private readonly int _maxClients;
    private readonly Dictionary<string, SlidingWindowLimiter> _byClient = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="factory">Creates the limiter for a new client.</param>
    /// <param name="maxClients">Bound on tracked clients; when reached, the table is cleared (only one account may connect, so this never happens in practice).</param>
    public PerClientLimiter(Func<SlidingWindowLimiter> factory, int maxClients = 64)
    {
        _factory = factory;
        _maxClients = maxClients;
    }

    public bool TryAcquire(string clientKey)
    {
        SlidingWindowLimiter limiter;
        lock (_byClient)
        {
            if (!_byClient.TryGetValue(clientKey, out limiter!))
            {
                if (_byClient.Count >= _maxClients) _byClient.Clear();
                _byClient[clientKey] = limiter = _factory();
            }
        }
        return limiter.TryAcquire();
    }
}

/// <summary>
/// Keeps a misbehaving client from flooding the event log. Changes (renamed, restored) and service start are always written:
/// they are already bounded by the per-client mutation limit. Everything else (rejections, rate-limit hits, failures) is
/// capped at <c>maxPerWindow</c> per window; the rest is counted and written as one "suppressed" summary when the window
/// ends (on the next event or timer tick) and when the service stops.
/// </summary>
public sealed class RateLimitedAudit : IAuditLog, IDisposable
{
    private readonly IAuditLog _inner;
    private readonly int _max;
    private readonly TimeSpan _window;
    private readonly Func<DateTime> _clock;
    private readonly object _lock = new();
    private readonly Dictionary<AuditKind, int> _suppressed = new();
    private readonly Timer? _timer;
    private DateTime _windowStart;
    private int _count;

    public RateLimitedAudit(IAuditLog inner, int maxPerWindow = 20, TimeSpan? window = null, Func<DateTime>? clock = null, bool flushTimer = false)
    {
        _inner = inner;
        _max = maxPerWindow;
        _window = window ?? TimeSpan.FromMinutes(1);
        _clock = clock ?? (() => DateTime.UtcNow);
        _windowStart = _clock();
        if (flushTimer) _timer = new Timer(_ => Tick(), null, _window, _window);
    }

    public void Write(AuditKind kind, string message)
    {
        lock (_lock)
        {
            Roll();
            if (kind is AuditKind.Renamed or AuditKind.Restored or AuditKind.Started)
            {
                _inner.Write(kind, message);
                return;
            }
            if (_count < _max)
            {
                _count++;
                _inner.Write(kind, message);
                return;
            }
            _suppressed[kind] = _suppressed.GetValueOrDefault(kind) + 1;
        }
    }

    /// <summary>Ends the window if it is over (writes the summary). Called by the timer; public for tests.</summary>
    public void Tick()
    {
        lock (_lock) Roll();
    }

    private void Roll()
    {
        var now = _clock();
        if (now - _windowStart < _window) return;
        Flush();
        _windowStart = now;
        _count = 0;
    }

    private void Flush()
    {
        if (_suppressed.Count == 0) return;
        var total = _suppressed.Values.Sum();
        var detail = string.Join(", ", _suppressed.OrderBy(p => p.Key).Select(p => $"{p.Value} {p.Key}"));
        _suppressed.Clear();
        _inner.Write(AuditKind.Suppressed, $"Suppressed {total} audit event(s) since {_windowStart:u} ({detail}); at most {_max} per {_window.TotalSeconds:0} s are written.");
    }

    public void Dispose()
    {
        _timer?.Dispose();
        lock (_lock) Flush();
    }
}

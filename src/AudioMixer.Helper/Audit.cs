using System.Diagnostics;

namespace AudioMixer.Helper;

/// <summary>Who sent a request (for the audit log).</summary>
/// <param name="ProcessId">Client process id (GetNamedPipeClientProcessId), 0 if unknown.</param>
/// <param name="User">Client account, if it could be read.</param>
public sealed record ClientInfo(uint ProcessId, string? User)
{
    public override string ToString() => $"pid {ProcessId}{(User is null ? "" : ", user " + User)}";
}

public enum AuditKind
{
    Renamed = 1000,
    Restored = 1001,
    Rejected = 2000,
    RateLimited = 2001,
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
            AuditKind.Rejected or AuditKind.RateLimited => EventLogEntryType.Warning,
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

// Services/ApiErrorMonitor.cs
// Unhandled API errors used to end in a generic 500 that nobody saw: stdout logging is off on
// MonsterASP and there is no external error tracker. This keeps the last errors in memory (for the
// SuperAdmin page) and e-mails the SuperAdmin — throttled per error signature and globally, so a
// broken endpoint under load produces a handful of mails, not thousands.
using System.Collections.Concurrent;
using System.Text.RegularExpressions;

namespace GentleBook.Api.Services;

public record ApiErrorEntry(
    DateTime OccurredAt,
    string Method,
    string Path,
    string ExceptionType,
    string Message,
    string TraceId,
    Guid? TenantId);

public record ApiErrorSignatureSummary(string Signature, int Count, DateTime LastOccurredAt);

public partial class ApiErrorMonitor
{
    public const int MaxEntries = 100;
    public static readonly TimeSpan SignatureCooldown = TimeSpan.FromMinutes(30);
    public const int MaxAlertsPerHour = 10;

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<ApiErrorMonitor> _logger;
    private readonly TimeProvider _time;
    private readonly ConcurrentQueue<ApiErrorEntry> _recent = new();
    private readonly ConcurrentDictionary<string, DateTime> _lastAlertBySignature = new();
    private readonly ConcurrentDictionary<string, (int Count, DateTime Last)> _counts = new();
    private readonly Queue<DateTime> _alertTimes = new();
    private readonly object _alertLock = new();

    public ApiErrorMonitor(IServiceScopeFactory scopeFactory, ILogger<ApiErrorMonitor> logger, TimeProvider? time = null)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>Ids, numbers and tokens in the path are collapsed so one broken endpoint is one signature.
    /// Query strings are never recorded (they may carry booking/pass tokens).</summary>
    public static string NormalizePath(string? path)
    {
        if (string.IsNullOrEmpty(path)) return "/";
        var p = path.Split('?')[0];
        p = GuidRegex().Replace(p, "{id}");
        p = NumberSegmentRegex().Replace(p, "/{n}");
        p = TokenSegmentRegex().Replace(p, "/{token}");
        return p.Length > 200 ? p[..200] : p;
    }

    public static string SignatureOf(string method, string normalizedPath, string exceptionType) =>
        $"{method} {normalizedPath} {exceptionType}";

    /// <summary>Records the error and returns true when an alert mail should go out for it.</summary>
    public bool Record(string method, string? path, Exception ex, string traceId, Guid? tenantId)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        var normalized = NormalizePath(path);
        var type = ex.GetType().Name;
        var message = ex.Message.Length > 500 ? ex.Message[..500] : ex.Message;

        _recent.Enqueue(new ApiErrorEntry(now, method, normalized, type, message, traceId, tenantId));
        while (_recent.Count > MaxEntries && _recent.TryDequeue(out _)) { }

        var signature = SignatureOf(method, normalized, type);
        _counts.AddOrUpdate(signature, (1, now), (_, c) => (c.Count + 1, now));

        lock (_alertLock)
        {
            if (_lastAlertBySignature.TryGetValue(signature, out var last) && now - last < SignatureCooldown)
                return false;
            while (_alertTimes.Count > 0 && now - _alertTimes.Peek() >= TimeSpan.FromHours(1))
                _alertTimes.Dequeue();
            if (_alertTimes.Count >= MaxAlertsPerHour)
                return false;
            _alertTimes.Enqueue(now);
            _lastAlertBySignature[signature] = now;
            return true;
        }
    }

    public void Report(string method, string? path, Exception ex, string traceId, Guid? tenantId)
    {
        _logger.LogError(ex, "Unhandled API error {Method} {Path} (trace {TraceId})", method, NormalizePath(path), traceId);
        if (!Record(method, path, ex, traceId, tenantId)) return;

        var signature = SignatureOf(method, NormalizePath(path), ex.GetType().Name);
        var message = ex.Message.Length > 500 ? ex.Message[..500] : ex.Message;
        _ = Task.Run(async () =>
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var email = scope.ServiceProvider.GetRequiredService<EmailService>();
                await email.SendApiErrorAlertAsync(signature, message, traceId, tenantId);
            }
            catch (Exception mailEx)
            {
                _logger.LogError(mailEx, "Failed to send API error alert for {Signature}", signature);
            }
        });
    }

    public IReadOnlyList<ApiErrorEntry> Recent() => _recent.Reverse().ToList();

    public IReadOnlyList<ApiErrorSignatureSummary> Signatures() => _counts
        .Select(kv => new ApiErrorSignatureSummary(kv.Key, kv.Value.Count, kv.Value.Last))
        .OrderByDescending(s => s.LastOccurredAt)
        .ToList();

    [GeneratedRegex("[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}")]
    private static partial Regex GuidRegex();
    [GeneratedRegex(@"/\d+(?=/|$)")]
    private static partial Regex NumberSegmentRegex();
    [GeneratedRegex(@"/[A-Za-z0-9_\-]{24,}(?=/|$)")]
    private static partial Regex TokenSegmentRegex();
}

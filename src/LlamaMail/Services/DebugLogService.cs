using System.Text.RegularExpressions;
using LlamaMail.Infrastructure;

namespace LlamaMail.Services;

public sealed record DebugLogEntry(
    long Id,
    DateTimeOffset Timestamp,
    string Source,
    string Level,
    string Scope,
    string Message)
{
    public string TimeDisplay =>
        LocalDateTimeFormatter.LongTime(Timestamp.LocalDateTime);
}

public sealed partial class DebugLogService
{
    private const int MaximumEntries = 10000;
    private const int MaximumRetainedCharacters = 4_000_000;
    private readonly object _gate = new();
    private readonly Queue<DebugLogEntry> _entries = new();
    private int _retainedCharacters;
    private bool _verboseEnabled;
    private long _nextId;

    public event EventHandler<DebugLogEntry>? EntryAdded;
    public event EventHandler? Cleared;

    public IReadOnlyList<DebugLogEntry> GetEntries(int limit = MaximumEntries)
    {
        lock (_gate)
            return _entries
                .TakeLast(Math.Clamp(limit, 1, MaximumEntries))
                .ToArray();
    }

    public void SetVerboseEnabled(bool enabled)
    {
        lock (_gate)
        {
            _verboseEnabled = enabled;
            if (enabled || _entries.Count == 0)
                return;

            var retained = _entries
                .Where(entry => !entry.Level.Equals(
                    "TRACE",
                    StringComparison.OrdinalIgnoreCase))
                .ToArray();
            _entries.Clear();
            _retainedCharacters = 0;
            foreach (var entry in retained)
            {
                _entries.Enqueue(entry);
                _retainedCharacters += GetRetainedCharacterCount(entry);
            }
        }
    }

    public void Write(string source, string level, string scope, string message)
    {
        if (level.Equals("trace", StringComparison.OrdinalIgnoreCase))
        {
            lock (_gate)
            {
                if (!_verboseEnabled)
                    return;
            }
        }

        var entry = new DebugLogEntry(
            Interlocked.Increment(ref _nextId),
            DateTimeOffset.Now,
            source.ToUpperInvariant(),
            level.ToUpperInvariant(),
            scope,
            Sanitize(message));
        lock (_gate)
        {
            _entries.Enqueue(entry);
            _retainedCharacters += GetRetainedCharacterCount(entry);
            while (_entries.Count > MaximumEntries ||
                   _retainedCharacters > MaximumRetainedCharacters)
            {
                var removed = _entries.Dequeue();
                _retainedCharacters -= GetRetainedCharacterCount(removed);
            }
        }
        EntryAdded?.Invoke(this, entry);
    }

    public void WritePayload(
        string source,
        string level,
        string scope,
        string label,
        string payload,
        int chunkSize = 16000)
    {
        if (string.IsNullOrEmpty(payload))
        {
            Write(source, level, scope, $"{label}: <empty>");
            return;
        }

        chunkSize = Math.Clamp(chunkSize, 1024, 64000);
        var partCount = (payload.Length + chunkSize - 1) / chunkSize;
        for (var offset = 0; offset < payload.Length; offset += chunkSize)
        {
            var part = offset / chunkSize + 1;
            var length = Math.Min(chunkSize, payload.Length - offset);
            Write(
                source,
                level,
                scope,
                partCount == 1
                    ? $"{label}: {payload.Substring(offset, length)}"
                    : $"{label} [{part}/{partCount}]: {payload.Substring(offset, length)}");
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _entries.Clear();
            _retainedCharacters = 0;
        }
        Cleared?.Invoke(this, EventArgs.Empty);
    }

    private static int GetRetainedCharacterCount(DebugLogEntry entry) =>
        entry.Source.Length +
        entry.Level.Length +
        entry.Scope.Length +
        entry.Message.Length;

    private static string Sanitize(string value)
    {
        value = PasswordRegex().Replace(value, "$1***");
        value = AuthRegex().Replace(value, "$1[REDACTED]");
        value = AuthorizationRegex().Replace(value, "$1[REDACTED]");
        return TokenRegex().Replace(value, "$1***");
    }

    [GeneratedRegex(@"(?i)(pass(?:word)?[\""'\s:=]+)([^\s\"",]+)")]
    private static partial Regex PasswordRegex();

    [GeneratedRegex(@"(?i)(AUTH(?:ENTICATE)?\s+(?:PLAIN|LOGIN|XOAUTH2)\s+)([A-Za-z0-9+/=]+)")]
    private static partial Regex AuthRegex();

    [GeneratedRegex(@"(?i)(Authorization\s*:\s*(?:Basic|Bearer)\s+)(\S+)")]
    private static partial Regex AuthorizationRegex();

    [GeneratedRegex(@"(?i)((?:access[_-]?token|refresh[_-]?token|client[_-]?secret|secret)\s*[\""':=]+\s*)([^\s\"",}]+)")]
    private static partial Regex TokenRegex();
}

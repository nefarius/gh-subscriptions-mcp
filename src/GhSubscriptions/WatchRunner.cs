using System.Globalization;
using System.Text;
using System.Text.Json;

namespace GhSubscriptions;

public static class WatchRunner
{
    private static readonly HashSet<string> HeldSessions = new(StringComparer.Ordinal);

    public static async Task<int> RunAsync(
        string stateRoot,
        string sessionId,
        TextWriter stdout,
        TextWriter stderr,
        TimeSpan pollInterval,
        CancellationToken cancellationToken,
        IWakeupSink? wakeup = null,
        TimeSpan? retryBase = null)
    {
        var delivery = new Delivery(wakeup, retryBase ?? TimeSpan.FromSeconds(2));
        if (!Rules.IsSession(sessionId))
        {
            stderr.WriteLine("session id must be 3-64 letters, digits, '_' or '-'.");
            return 2;
        }

        sessionId = Rules.CanonicalSession(sessionId);

        var store = new StateStore(stateRoot);
        lock (HeldSessions)
        {
            if (!HeldSessions.Add(sessionId))
            {
                stderr.WriteLine("watcher already running for this session; its output is not attached to this shell");
                return 3;
            }
        }

        FileStream? lockStream = null;
        try
        {
            try
            {
                lockStream = new FileStream(store.LockPath(sessionId), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Contention is a sharing or lock violation raised for the lock itself. Anything else, such as a
                // full disk, a read-only filesystem, or a denied path, means no watcher owns the session.
                if (!IsContention(ex))
                {
                    stderr.WriteLine("cannot take the watcher lock: " + ex.Message);
                    stderr.WriteLine("The watcher needs write access to " + store.Root + ". If this shell is sandboxed, run the command with access to that directory.");
                    return 1;
                }

                if (File.Exists(store.RetiringPath(sessionId)))
                {
                    stderr.WriteLine("watcher is exiting; start it again");
                    return 2;
                }

                stderr.WriteLine("watcher already running for this session; its output is not attached to this shell");
                return 3;
            }

            if (File.Exists(store.RetiringPath(sessionId)))
            {
                File.Delete(store.RetiringPath(sessionId));
            }

            var eventsPath = store.EventsPath(sessionId);
            var offsetPath = store.OffsetPath(sessionId);
            var offset = File.Exists(offsetPath) ? ReadOffset(offsetPath) : 0;
            WriteOffset(offsetPath, offset);

            using var watcher = new FileSystemWatcher(Path.GetDirectoryName(eventsPath)!, Path.GetFileName(eventsPath))
            {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.LastWrite
            };
            using var signal = new SemaphoreSlim(0);
            FileSystemEventHandler onChange = (_, _) =>
            {
                try
                {
                    signal.Release();
                }
                catch (ObjectDisposedException)
                {
                    // The watcher is shutting down.
                }
            };
            watcher.Changed += onChange;
            watcher.Created += onChange;
            watcher.EnableRaisingEvents = true;
            if (cancellationToken.IsCancellationRequested)
            {
                // Never serving this session, so its generated deadline must stay.
                Retire(ref lockStream, sessionId, store.RetiringPath(sessionId));
                return 0;
            }

            store.ConfirmSession(sessionId);
            using var registration = cancellationToken.Register(() =>
            {
                try
                {
                    signal.Release();
                }
                catch (ObjectDisposedException)
                {
                    // The watcher is shutting down.
                }
            });

            while (!cancellationToken.IsCancellationRequested)
            {
                offset = await EmitAsync(store, eventsPath, offset, offsetPath, sessionId, stdout, stderr, delivery, cancellationToken);
                if (!store.HasActive(sessionId, DateTimeOffset.UtcNow))
                {
                    // Announce the exit first, so a watcher started from here on is told to retry.
                    var retiring = store.RetiringPath(sessionId);
                    File.WriteAllText(retiring, "");
                    var drained = await EmitAsync(store, eventsPath, offset, offsetPath, sessionId, stdout, stderr, delivery, cancellationToken);
                    var active = store.HasActive(sessionId, DateTimeOffset.UtcNow);
                    // Drain again after the check: a result that closed a subscription meanwhile, or one the check
                    // itself recovered from the journal, is already in the log and must still wake the chat.
                    var late = await EmitAsync(store, eventsPath, drained, offsetPath, sessionId, stdout, stderr, delivery, cancellationToken);
                    var emitted = late != offset;
                    offset = late;
                    // A wake-up that failed is retried for about ten minutes, long enough for a Codex restart to bring the queue back, so a closing event is not lost silently.
                    // The grace period runs from entering the closing state, not from the first failure while active.
                    if (active || emitted)
                    {
                        delivery.ClosingSince = null;
                    }
                    else
                    {
                        delivery.ClosingSince ??= DateTimeOffset.UtcNow;
                    }

                    var undelivered = delivery.Pending && !active && !emitted
                        && DateTimeOffset.UtcNow - delivery.ClosingSince < delivery.ClosingBudget;
                    if (active || emitted || undelivered)
                    {
                        File.Delete(retiring);
                        if (!active && !emitted)
                        {
                            // Only a failed wake-up keeps us here: wait for the retry deadline instead of spinning.
                            var wait = delivery.RetryAt - DateTimeOffset.UtcNow;
                            try
                            {
                                await signal.WaitAsync(wait > pollInterval ? wait : pollInterval, cancellationToken);
                            }
                            catch (OperationCanceledException)
                            {
                                break;
                            }
                        }

                        continue;
                    }

                    Retire(ref lockStream, sessionId, retiring);
                    if (delivery.Pending)
                    {
                        // Distinct from a clean exit 0, so a caller that sees the exit knows events are unread.
                        stderr.WriteLine("ghsub: could not deliver the wake-up for session " + sessionId + "; events are unread, call read_events.");
                        return 4;
                    }

                    return 0;
                }

                // Active again: a later closing starts its own grace period.
                delivery.ClosingSince = null;
                try
                {
                    await signal.WaitAsync(pollInterval, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }

            Retire(ref lockStream, sessionId, store.RetiringPath(sessionId));
            return 0;
        }
        finally
        {
            lockStream?.Dispose();
            lock (HeldSessions)
            {
                HeldSessions.Remove(sessionId);
            }
        }
    }

    private static bool IsContention(Exception ex)
    {
        if (ex is not IOException)
        {
            return false;
        }

        if (OperatingSystem.IsWindows())
        {
            // ERROR_SHARING_VIOLATION and ERROR_LOCK_VIOLATION.
            return (ex.HResult & 0xFFFF) is 32 or 33;
        }

        // On Unix a held exclusive lock surfaces as EWOULDBLOCK, which is 11 on Linux and 35 on macOS.
        return ex.HResult == (OperatingSystem.IsMacOS() ? 35 : 11);
    }

    private sealed class Delivery(IWakeupSink? sink, TimeSpan retryBase)
    {
        public IWakeupSink? Sink { get; } = sink;

        public TimeSpan RetryBase { get; } = retryBase;

        public HashSet<string> Printed { get; } = new(StringComparer.Ordinal);

        public bool Pending { get; set; }

        public int Failures { get; set; }

        public DateTimeOffset? ClosingSince { get; set; }

        // Ten minutes at the default 2 second retry base.
        public TimeSpan ClosingBudget => RetryBase * 300;

        public DateTimeOffset RetryAt { get; set; }
    }

    private static void RecordFailure(Delivery delivery)
    {
        delivery.Failures++;
        delivery.Pending = true;
        var backoff = TimeSpan.FromTicks(Math.Min(delivery.RetryBase.Ticks * (1L << Math.Min(delivery.Failures - 1, 8)), delivery.RetryBase.Ticks * 5));
        delivery.RetryAt = DateTimeOffset.UtcNow + backoff;
    }

    private static async Task<long> EmitAsync(
        StateStore store,
        string eventsPath,
        long offset,
        string offsetPath,
        string sessionId,
        TextWriter stdout,
        TextWriter stderr,
        Delivery delivery,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(eventsPath))
        {
            return offset;
        }

        using var stream = new FileStream(eventsPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        if (stream.Length < offset)
        {
            offset = stream.Length;
        }

        if (stream.Length == offset)
        {
            return offset;
        }

        stream.Position = offset;
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        var text = Encoding.UTF8.GetString(memory.ToArray());
        var lastNewline = text.LastIndexOf('\n');
        if (lastNewline < 0)
        {
            return offset;
        }

        var complete = text[..(lastNewline + 1)];
        var batch = new List<StoredEvent>();
        foreach (var raw in complete.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length == 0)
            {
                continue;
            }

            try
            {
                var item = JsonSerializer.Deserialize(line, AppJsonContext.Default.StoredEvent);
                if (item is null)
                {
                    continue;
                }

                batch.Add(item);
                if (!delivery.Printed.Add(item.Id))
                {
                    continue;
                }

                var sentinel = JsonSerializer.Serialize(
                    new Sentinel(item.Id, item.SubscriptionId, item.Kind, item.Summary),
                    AppJsonContext.Default.Sentinel);
                stdout.Write("GHSUB_EVENT ");
                stdout.Write(sessionId);
                stdout.Write(' ');
                stdout.WriteLine(sentinel);
            }
            catch (JsonException ex)
            {
                stderr.WriteLine("ghsub: skipped malformed event: " + ex.Message);
            }
        }

        stdout.Flush();
        if (delivery.Sink is not null && batch.Count > 0)
        {
            // Acknowledged events were handled already, so a restart or duplicate never wakes the chat for them.
            IReadOnlySet<string> acknowledged;
            try
            {
                acknowledged = store.ReadAcknowledgedIds(sessionId);
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException or InvalidOperationException)
            {
                // Unknown acknowledgment state must not wake, but the batch stays pending and is retried.
                delivery.Pending = true;
                if (DateTimeOffset.UtcNow >= delivery.RetryAt)
                {
                    RecordFailure(delivery);
                    stderr.WriteLine("ghsub: cannot read acknowledgments, will retry: " + ex.Message);
                }

                return offset;
            }

            var unread = batch.Where(item => !acknowledged.Contains(item.Id)).ToArray();
            if (unread.Length > 0)
            {
                if (DateTimeOffset.UtcNow < delivery.RetryAt)
                {
                    delivery.Pending = true;
                    return offset;
                }

                try
                {
                    await delivery.Sink.WakeAsync(sessionId, unread, cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    RecordFailure(delivery);
                    stderr.WriteLine("ghsub: wake-up failed, will retry: " + ex.Message);
                    return offset;
                }
                catch (OperationCanceledException)
                {
                    return offset;
                }
            }
        }

        delivery.Pending = false;
        delivery.Failures = 0;
        var next = offset + Encoding.UTF8.GetByteCount(complete);
        WriteOffset(offsetPath, next);
        // Everything printed so far is committed and cannot be replayed, so the duplicate guard can start over.
        delivery.Printed.Clear();
        return next;
    }

    private static void Retire(ref FileStream? lockStream, string sessionId, string retiringPath)
    {
        var directory = Path.GetDirectoryName(retiringPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        File.WriteAllText(retiringPath, "");
        lockStream?.Dispose();
        lockStream = null;
        lock (HeldSessions)
        {
            HeldSessions.Remove(sessionId);
        }
    }

    private static long ReadOffset(string path)
    {
        var text = File.ReadAllText(path).Trim();
        return long.TryParse(text, out var offset) && offset >= 0 ? offset : 0;
    }

    private static void WriteOffset(string path, long offset)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temporary, offset.ToString(CultureInfo.InvariantCulture), new UTF8Encoding(false));
        File.Move(temporary, path, overwrite: true);
    }
}

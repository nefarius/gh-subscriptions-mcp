using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace GhSubscriptions;

public sealed class StateStore
{
    private readonly Mutex _mutex;
    private readonly string _root;
    private readonly string _subscriptionPath;
    private readonly string _sessionDir;

    public StateStore(string root)
    {
        _root = root;
        _sessionDir = Path.Combine(root, "sessions");
        _subscriptionPath = Path.Combine(root, "subscriptions.json");
        EnsurePrivateDirectory(_root);
        EnsurePrivateDirectory(_sessionDir);
        _mutex = CreateMutex(root);
        WithLock(() => 0);
    }

    public string Root => _root;

    public string EventsPath(string sessionId) => SessionFile(sessionId, ".jsonl");

    public string OffsetPath(string sessionId) => SessionFile(sessionId, ".offset");

    public string LockPath(string sessionId) => SessionFile(sessionId, ".watch.lock");

    public string RetiringPath(string sessionId) => SessionFile(sessionId, ".watch.retiring");

    private string AckPath(string sessionId) => SessionFile(sessionId, ".ack.json");

    private string SessionFile(string sessionId, string suffix) =>
        Path.Combine(_sessionDir, Rules.CanonicalSession(sessionId) + suffix);

    public StoredSubscription AddOrGet(StoredSubscription incoming, Func<StoredSubscription, bool> same)
    {
        return WithLock(() =>
        {
            var state = Load();
            var now = DateTimeOffset.UtcNow;
            var existing = state.Subscriptions.FirstOrDefault(item =>
                item.Status == "active"
                && (item.ExpiresAt is null || item.ExpiresAt > now)
                && same(item));
            if (existing is not null)
            {
                return Clone(existing);
            }

            state.Subscriptions.Add(incoming);
            Commit(state, []);
            return Clone(incoming);
        });
    }

    public bool TightenExpiry(string id, DateTimeOffset requested)
    {
        return Update(id, item =>
        {
            if (item.Status != "active")
            {
                return false;
            }

            var changed = item.PendingConfirmation;
            item.PendingConfirmation = false;
            if (item.ExpiresAt is not { } current || current > requested)
            {
                item.ExpiresAt = requested;
                changed = true;
            }

            return changed;
        });
    }

    // A watcher is waiting on a wake line, so a close the poller decides on must queue an event for it.
    public bool CloseIfUnchanged(string id, DateTimeOffset? expectedLastPoll, string reason, string? summary = null)
    {
        return WithLock(() =>
        {
            var state = Load();
            var item = state.Subscriptions.FirstOrDefault(candidate => candidate.Id == id);
            if (item is null || item.Status == "closed" || item.LastPollAt != expectedLastPoll)
            {
                return false;
            }

            // A not-found that arrives after the deadline is discarded like any other late result.
            if (CloseIfExpired(item, state, DateTimeOffset.UtcNow))
            {
                return false;
            }

            item.Status = "closed";
            item.CloseReason = reason;
            var events = new List<StoredEvent>();
            if (summary is not null && item.BaselineCaptured)
            {
                events.Add(new StoredEvent
                {
                    Id = Ids.New("evt_"),
                    SessionId = item.SessionId,
                    SubscriptionId = item.Id,
                    Kind = "subscription_closed",
                    Summary = summary,
                    PayloadJson = JsonSerializer.Serialize(
                        new ClosedPayload(item.Repo, item.PullNumber, item.Branch, reason),
                        AppJsonContext.Default.ClosedPayload),
                    CreatedAt = DateTimeOffset.UtcNow
                });
            }

            Commit(state, events);
            return true;
        });
    }

    public StoredSubscription? Find(string id)
    {
        return WithLock(() =>
        {
            var found = Load().Subscriptions.FirstOrDefault(item => item.Id == id);
            return found is null ? null : Clone(found);
        });
    }

    public IReadOnlyList<StoredSubscription> List(string? sessionId = null)
    {
        return WithLock(() => Load().Subscriptions
            .Where(item => sessionId is null || Rules.SameSession(item.SessionId, sessionId))
            .Select(Clone)
            .ToArray());
    }

    public IReadOnlyList<StoredSubscription> Due(DateTimeOffset now)
    {
        return List()
            .Where(item => item.Status == "active")
            .Where(item => item.NextPollNotBefore is null || item.NextPollNotBefore <= now)
            .Where(item => item.LastPollAt is null || (now - item.LastPollAt.Value).TotalSeconds >= item.PollIntervalSeconds)
            .ToArray();
    }

    public bool HasActive(string sessionId, DateTimeOffset now)
    {
        return WithLock(() => Load().Subscriptions.Any(item =>
            Rules.SameSession(item.SessionId, sessionId)
            && item.Status == "active"
            && (item.ExpiresAt is null || item.ExpiresAt > now)));
    }

    public bool Expire(string id)
    {
        return Update(id, item =>
        {
            var now = DateTimeOffset.UtcNow;
            if (item.Status != "active" || item.ExpiresAt is not { } expires || expires > now)
            {
                return false;
            }

            item.Status = "closed";
            item.CloseReason = "expired";
            return true;
        });
    }

    public bool Close(string id, string reason)
    {
        return Update(id, item =>
        {
            if (item.Status == "closed")
            {
                return false;
            }

            item.Status = "closed";
            item.CloseReason = reason;
            return true;
        });
    }

    public void ApplyPull(string id, DateTimeOffset? expectedLastPoll, PrStep step, DateTimeOffset now, IReadOnlyList<StoredEvent> events)
    {
        WithLock(() =>
        {
            var state = Load();
            var item = state.Subscriptions.FirstOrDefault(candidate => candidate.Id == id);
            if (item is null || item.Status != "active" || item.LastPollAt != expectedLastPoll)
            {
                return 0;
            }

            if (CloseIfExpired(item, state, now))
            {
                return 0;
            }

            item.BaselineCaptured = step.Cursor.BaselineCaptured;
            item.PrState = step.Cursor.State;
            item.Merged = step.Cursor.Merged;
            item.HeadSha = step.Cursor.HeadSha;
            item.CommentIds = step.Cursor.CommentIds.ToList();
            item.ReviewIds = step.Cursor.ReviewIds.ToList();
            item.ReviewCommentIds = step.Cursor.ReviewCommentIds.ToList();
            item.LastPollAt = now;
            item.LastError = null;
            item.NextPollNotBefore = null;
            if (step.Close)
            {
                item.Status = "closed";
                item.CloseReason = step.CloseReason;
            }

            Commit(state, events);
            return 0;
        });
    }

    public void ApplyCi(string id, DateTimeOffset? expectedLastPoll, CiStep step, string? defaultBranch, DateTimeOffset now, IReadOnlyList<StoredEvent> events)
    {
        WithLock(() =>
        {
            var state = Load();
            var item = state.Subscriptions.FirstOrDefault(candidate => candidate.Id == id);
            if (item is null || item.Status != "active" || item.LastPollAt != expectedLastPoll)
            {
                return 0;
            }

            if (CloseIfExpired(item, state, now))
            {
                return 0;
            }

            item.WatchingSha = step.Cursor.WatchingSha;
            item.LastDeliveredOutcome = step.Cursor.LastDeliveredOutcome;
            item.DeliveredSha = step.Cursor.DeliveredSha;
            item.DefaultDelivered = step.Cursor.DefaultDelivered;
            item.DefaultBranch = defaultBranch;
            item.BaselineCaptured = true;
            item.LastPollAt = now;
            item.LastError = null;
            item.NextPollNotBefore = null;
            if (step.Close)
            {
                item.Status = "closed";
                item.CloseReason = step.CloseReason;
            }

            Commit(state, events);
            return 0;
        });
    }

    public void ConfirmSession(string sessionId)
    {
        WithLock(() =>
        {
            var state = Load();
            var now = DateTimeOffset.UtcNow;
            var changed = false;
            foreach (var item in state.Subscriptions)
            {
                if (!Rules.SameSession(item.SessionId, sessionId) || !item.PendingConfirmation || item.Status != "active")
                {
                    continue;
                }

                if (item.ExpiresAt is { } expires && expires <= now)
                {
                    continue;
                }

                item.PendingConfirmation = false;
                item.ExpiresAt = null;
                changed = true;
            }

            if (changed)
            {
                Commit(state, []);
            }

            return 0;
        });
    }

    public void NotePoll(string id, DateTimeOffset? expectedLastPoll, DateTimeOffset now, string? error, DateTimeOffset? deferUntil)
    {
        Update(id, item =>
        {
            if (item.LastPollAt != expectedLastPoll)
            {
                return false;
            }

            item.LastPollAt = now;
            item.LastError = error;
            item.NextPollNotBefore = deferUntil;
            return true;
        });
    }

    public IReadOnlyList<StoredEvent> ReadEvents(string sessionId, bool acknowledge, int limit, IReadOnlyList<string>? acknowledgeIds = null)
    {
        return WithLock(() =>
        {
            if (acknowledgeIds is { Count: > 0 })
            {
                var prior = LoadAck(sessionId);
                foreach (var id in acknowledgeIds)
                {
                    if (!prior.Ids.Contains(id))
                    {
                        prior.Ids.Add(id);
                    }
                }

                SaveAck(sessionId, prior);
            }

            var unread = UnreadLocked(sessionId).Take(limit).ToArray();
            if (acknowledge && unread.Length > 0)
            {
                var ack = LoadAck(sessionId);
                foreach (var item in unread)
                {
                    if (!ack.Ids.Contains(item.Id))
                    {
                        ack.Ids.Add(item.Id);
                    }
                }

                SaveAck(sessionId, ack);
            }

            return unread;
        });
    }

    public IReadOnlySet<string> ReadAcknowledgedIds(string sessionId)
    {
        return WithLock(() => LoadAck(sessionId).Ids.ToHashSet(StringComparer.Ordinal));
    }

    public int UnreadCount(string sessionId, string subscriptionId)
    {
        return WithLock(() => UnreadLocked(sessionId).Count(item => item.SubscriptionId == subscriptionId));
    }

    private bool Update(string id, Func<StoredSubscription, bool> mutate)
    {
        return WithLock(() =>
        {
            var state = Load();
            var item = state.Subscriptions.FirstOrDefault(candidate => candidate.Id == id);
            if (item is null || !mutate(item))
            {
                return false;
            }

            Commit(state, []);
            return true;
        });
    }

    private void Commit(SubscriptionFile state, IReadOnlyList<StoredEvent> events)
    {
        var journalPath = Path.Combine(_root, "journal-" + DateTime.UtcNow.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N") + ".json");
        var journal = new PendingCommit
        {
            State = state,
            Events = events.ToList()
        };
        WriteAtomic(journalPath, JsonSerializer.Serialize(journal, AppJsonContext.Default.PendingCommit));
        Publish(journal);
        File.Delete(journalPath);
    }

    private void Publish(PendingCommit journal)
    {
        AppendMissing(journal.Events);
        if (journal.State is not null)
        {
            WriteAtomic(_subscriptionPath, JsonSerializer.Serialize(journal.State, AppJsonContext.Default.SubscriptionFile));
        }
    }

    private void Recover()
    {
        foreach (var path in Directory.EnumerateFiles(_root, "journal-*.json").OrderBy(Path.GetFileName, StringComparer.Ordinal))
        {
            PendingCommit? journal;
            try
            {
                journal = JsonSerializer.Deserialize(File.ReadAllText(path), AppJsonContext.Default.PendingCommit);
            }
            catch (JsonException)
            {
                continue;
            }

            if (journal?.State is null)
            {
                continue;
            }

            Publish(journal);
            File.Delete(path);
        }
    }

    private bool CloseIfExpired(StoredSubscription item, SubscriptionFile state, DateTimeOffset now)
    {
        // Compare against the clock under the lock, not the time the poller captured before waiting for it.
        if (item.ExpiresAt is not { } expires || expires > DateTimeOffset.UtcNow)
        {
            return false;
        }

        item.Status = "closed";
        item.CloseReason = "expired";
        item.LastPollAt = now;
        Commit(state, []);
        return true;
    }

    private static void TruncatePartialTail(string path)
    {
        if (!File.Exists(path))
        {
            return;
        }

        using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
        if (stream.Length == 0)
        {
            return;
        }

        stream.Position = stream.Length - 1;
        if (stream.ReadByte() == '\n')
        {
            return;
        }

        var keep = 0L;
        stream.Position = 0;
        var index = 0L;
        int value;
        while ((value = stream.ReadByte()) >= 0)
        {
            if (value == '\n')
            {
                keep = index + 1;
            }

            index++;
        }

        stream.SetLength(keep);
        stream.Flush(true);
    }

    private void AppendMissing(IReadOnlyList<StoredEvent> events)
    {
        foreach (var group in events.GroupBy(item => item.SessionId))
        {
            TruncatePartialTail(EventsPath(group.Key));
            var existing = ReadEventsLocked(group.Key).Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
            var fresh = group.Where(item => !existing.Contains(item.Id)).ToArray();
            if (fresh.Length == 0)
            {
                continue;
            }

            AppendLocked(fresh);
        }
    }

    private void AppendLocked(IReadOnlyList<StoredEvent> events)
    {
        foreach (var group in events.GroupBy(item => item.SessionId))
        {
            var path = EventsPath(group.Key);
            using (var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
            {
                using var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                foreach (var item in group)
                {
                    writer.WriteLine(JsonSerializer.Serialize(item, AppJsonContext.Default.StoredEvent));
                }

                writer.Flush();
                stream.Flush(true);
            }

            RestrictFile(path);
        }
    }

    private IEnumerable<StoredEvent> UnreadLocked(string sessionId)
    {
        var ack = LoadAck(sessionId).Ids.ToHashSet(StringComparer.Ordinal);
        foreach (var item in ReadEventsLocked(sessionId))
        {
            if (!ack.Contains(item.Id))
            {
                yield return item;
            }
        }
    }

    private IEnumerable<StoredEvent> ReadEventsLocked(string sessionId)
    {
        var path = EventsPath(sessionId);
        if (!File.Exists(path))
        {
            yield break;
        }

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        while (reader.ReadLine() is { } line)
        {
            if (line.Length == 0)
            {
                continue;
            }

            StoredEvent? parsed;
            try
            {
                parsed = JsonSerializer.Deserialize(line, AppJsonContext.Default.StoredEvent);
            }
            catch (JsonException)
            {
                continue;
            }

            if (parsed is not null)
            {
                yield return parsed;
            }
        }
    }

    private SubscriptionFile Load()
    {
        if (!File.Exists(_subscriptionPath))
        {
            return new SubscriptionFile();
        }

        var json = File.ReadAllText(_subscriptionPath);
        return JsonSerializer.Deserialize(json, AppJsonContext.Default.SubscriptionFile) ?? new SubscriptionFile();
    }

    private AckFile LoadAck(string sessionId)
    {
        var path = AckPath(sessionId);
        if (!File.Exists(path))
        {
            return new AckFile();
        }

        return JsonSerializer.Deserialize(File.ReadAllText(path), AppJsonContext.Default.AckFile) ?? new AckFile();
    }

    private void SaveAck(string sessionId, AckFile ack)
    {
        WriteAtomic(AckPath(sessionId), JsonSerializer.Serialize(ack, AppJsonContext.Default.AckFile));
    }

    private static void WriteAtomic(string path, string contents)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            var bytes = encoding.GetBytes(contents);
            stream.Write(bytes);
            stream.Flush(true);
        }

        RestrictFile(temporary);
        File.Move(temporary, path, overwrite: true);
        RestrictFile(path);
    }

    private T WithLock<T>(Func<T> action)
    {
        Lock();
        try
        {
            RequirePrivateDirectory(_root);
            RequirePrivateDirectory(_sessionDir);
            Recover();
            return action();
        }
        finally
        {
            _mutex.ReleaseMutex();
        }
    }

    private void Lock()
    {
        try
        {
            _mutex.WaitOne();
        }
        catch (AbandonedMutexException)
        {
        }
    }

    private static Mutex CreateMutex(string root)
    {
        var identity = CanonicalDirectory(root);
        if (OperatingSystem.IsWindows())
        {
            identity = identity.ToUpperInvariant();
        }

        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
        return new Mutex(false, "ghsub-" + hash);
    }

    // Two paths to one directory, such as a symbolic-link alias, must share one lock.
    public static string CanonicalDirectory(string path)
    {
        var current = Path.GetFullPath(path);
        for (var round = 0; round < 40; round++)
        {
            var root = Path.GetPathRoot(current) ?? "";
            var resolved = root;
            var changed = false;
            foreach (var part in current[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
            {
                resolved = Path.Combine(resolved, part);
                try
                {
                    var target = new DirectoryInfo(resolved).ResolveLinkTarget(true);
                    if (target is not null)
                    {
                        resolved = target.FullName;
                        changed = true;
                    }
                }
                catch (IOException)
                {
                }
                catch (UnauthorizedAccessException)
                {
                }
            }

            current = resolved;
            if (!changed)
            {
                break;
            }
        }

        return current;
    }

    private static void EnsurePrivateDirectory(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            if (!Directory.Exists(path))
            {
                Directory.CreateDirectory(path);
                ProtectWindowsDirectory(path);
            }

            RequirePrivateDirectory(path);
            return;
        }

        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            Directory.CreateDirectory(path);
            return;
        }

        if (!Directory.Exists(path))
        {
            Directory.CreateDirectory(path);
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        RequirePrivateDirectory(path);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void ProtectWindowsDirectory(string path)
    {
        var user = System.Security.Principal.WindowsIdentity.GetCurrent().User
            ?? throw new InvalidOperationException("Cannot determine the current Windows user.");
        var system = new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.LocalSystemSid, null);
        var inherit = System.Security.AccessControl.InheritanceFlags.ContainerInherit | System.Security.AccessControl.InheritanceFlags.ObjectInherit;
        var security = new System.Security.AccessControl.DirectorySecurity();
        security.SetAccessRuleProtection(true, false);
        foreach (var identity in new[] { user, system })
        {
            security.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
                identity,
                System.Security.AccessControl.FileSystemRights.FullControl,
                inherit,
                System.Security.AccessControl.PropagationFlags.None,
                System.Security.AccessControl.AccessControlType.Allow));
        }

        new DirectoryInfo(path).SetAccessControl(security);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void RequireWindowsPrivateDirectory(string path)
    {
        // Policy: only the current user, SYSTEM, and local Administrators (who can take any file anyway) may be
        // granted access. CREATOR OWNER is a placeholder for the owner, not another principal.
        var user = System.Security.Principal.WindowsIdentity.GetCurrent().User;
        var permitted = new[]
        {
            System.Security.Principal.WellKnownSidType.LocalSystemSid,
            System.Security.Principal.WellKnownSidType.BuiltinAdministratorsSid,
            System.Security.Principal.WellKnownSidType.CreatorOwnerSid
        };
        var rules = new DirectoryInfo(path).GetAccessControl()
            .GetAccessRules(true, true, typeof(System.Security.Principal.SecurityIdentifier));
        foreach (System.Security.AccessControl.FileSystemAccessRule rule in rules)
        {
            if (rule.AccessControlType == System.Security.AccessControl.AccessControlType.Allow
                && rule.IdentityReference is System.Security.Principal.SecurityIdentifier sid
                && !(user is not null && sid.Equals(user))
                && !permitted.Any(kind => sid.IsWellKnown(kind)))
            {
                throw new InvalidOperationException("State directory is not private: " + path);
            }
        }
    }

    private static void RequirePrivateDirectory(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            RequireWindowsPrivateDirectory(path);
            return;
        }

        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            return;
        }

        var mode = File.GetUnixFileMode(path);
        var shared = UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute
            | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;
        if ((mode & shared) == 0)
        {
            return;
        }

        // Earlier builds created this directory with the default umask. Without group or other write access nobody
        // else could have planted state in it, so its owner may tighten it. A directory others could write to may
        // hold state of unknown origin, so the owner must inspect it and run chmod 700 (or delete it) first.
        if ((mode & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0)
        {
            throw new InvalidOperationException(
                "State directory is not private and others can write to it: " + path
                + ". Check its contents, then run: chmod 700 " + Rules.ShellQuote(path) + " (or delete it to start fresh).");
        }

        try
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException("State directory is not private: " + path, ex);
        }

        if ((File.GetUnixFileMode(path) & shared) != 0)
        {
            throw new InvalidOperationException("State directory is not private: " + path);
        }
    }

    private static void RestrictFile(string path)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS() || !File.Exists(path))
        {
            return;
        }

        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    private static StoredSubscription Clone(StoredSubscription item) => new()
    {
        Id = item.Id,
        SessionId = item.SessionId,
        Kind = item.Kind,
        Repo = item.Repo,
        PullNumber = item.PullNumber,
        Branch = item.Branch,
        Status = item.Status,
        CloseReason = item.CloseReason,
        CreatedAt = item.CreatedAt,
        ExpiresAt = item.ExpiresAt,
        LastPollAt = item.LastPollAt,
        NextPollNotBefore = item.NextPollNotBefore,
        LastError = item.LastError,
        PollIntervalSeconds = item.PollIntervalSeconds,
        KeepWatchingAfterClose = item.KeepWatchingAfterClose,
        PendingConfirmation = item.PendingConfirmation,
        BaselineCaptured = item.BaselineCaptured,
        PrState = item.PrState,
        Merged = item.Merged,
        HeadSha = item.HeadSha,
        CommentIds = item.CommentIds.ToList(),
        ReviewIds = item.ReviewIds.ToList(),
        ReviewCommentIds = item.ReviewCommentIds.ToList(),
        WatchingSha = item.WatchingSha,
        LastDeliveredOutcome = item.LastDeliveredOutcome,
        DeliveredSha = item.DeliveredSha,
        DefaultDelivered = item.DefaultDelivered,
        DefaultBranch = item.DefaultBranch
    };
}

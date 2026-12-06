using System.Text;
using System.Text.Json;

namespace GhSubscriptions;

public sealed class StateStore
{
    private readonly object _gate = new();
    private readonly string _root;
    private readonly string _subscriptionPath;
    private readonly string _sessionDir;

    public StateStore(string root)
    {
        _root = root;
        _sessionDir = Path.Combine(root, "sessions");
        _subscriptionPath = Path.Combine(root, "subscriptions.json");
        Directory.CreateDirectory(_sessionDir);
    }

    public string Root => _root;

    public string EventsPath(string sessionId) => Path.Combine(_sessionDir, sessionId + ".jsonl");

    public string OffsetPath(string sessionId) => Path.Combine(_sessionDir, sessionId + ".offset");

    public string LockPath(string sessionId) => Path.Combine(_sessionDir, sessionId + ".watch.lock");

    private string AckPath(string sessionId) => Path.Combine(_sessionDir, sessionId + ".ack.json");

    public StoredSubscription AddOrGet(StoredSubscription incoming, Func<StoredSubscription, bool> same)
    {
        lock (_gate)
        {
            var state = Load();
            var existing = state.Subscriptions.FirstOrDefault(item => item.Status == "active" && same(item));
            if (existing is not null)
            {
                return Clone(existing);
            }

            state.Subscriptions.Add(incoming);
            Save(state);
            return Clone(incoming);
        }
    }

    public StoredSubscription? Find(string id)
    {
        lock (_gate)
        {
            var found = Load().Subscriptions.FirstOrDefault(item => item.Id == id);
            return found is null ? null : Clone(found);
        }
    }

    public IReadOnlyList<StoredSubscription> List(string? sessionId = null)
    {
        lock (_gate)
        {
            return Load().Subscriptions
                .Where(item => sessionId is null || item.SessionId == sessionId)
                .Select(Clone)
                .ToArray();
        }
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
        return List(sessionId).Any(item =>
            item.Status == "active" && (item.ExpiresAt is null || item.ExpiresAt > now));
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
        lock (_gate)
        {
            var state = Load();
            var item = state.Subscriptions.FirstOrDefault(candidate => candidate.Id == id);
            if (item is null || item.Status != "active" || item.LastPollAt != expectedLastPoll)
            {
                return;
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

            Save(state);
            AppendLocked(events);
        }
    }

    public void ApplyCi(string id, DateTimeOffset? expectedLastPoll, CiStep step, string? defaultBranch, DateTimeOffset now, IReadOnlyList<StoredEvent> events)
    {
        lock (_gate)
        {
            var state = Load();
            var item = state.Subscriptions.FirstOrDefault(candidate => candidate.Id == id);
            if (item is null || item.Status != "active" || item.LastPollAt != expectedLastPoll)
            {
                return;
            }

            item.WatchingSha = step.Cursor.WatchingSha;
            item.LastDeliveredOutcome = step.Cursor.LastDeliveredOutcome;
            item.DeliveredSha = step.Cursor.DeliveredSha;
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

            Save(state);
            AppendLocked(events);
        }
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

    public IReadOnlyList<StoredEvent> ReadEvents(string sessionId, bool acknowledge, int limit)
    {
        lock (_gate)
        {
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
        }
    }

    public int UnreadCount(string sessionId, string subscriptionId)
    {
        lock (_gate)
        {
            return UnreadLocked(sessionId).Count(item => item.SubscriptionId == subscriptionId);
        }
    }

    private bool Update(string id, Func<StoredSubscription, bool> mutate)
    {
        lock (_gate)
        {
            var state = Load();
            var item = state.Subscriptions.FirstOrDefault(candidate => candidate.Id == id);
            if (item is null || !mutate(item))
            {
                return false;
            }

            Save(state);
            return true;
        }
    }

    private void AppendLocked(IReadOnlyList<StoredEvent> events)
    {
        foreach (var group in events.GroupBy(item => item.SessionId))
        {
            var path = EventsPath(group.Key);
            using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            using var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            foreach (var item in group)
            {
                writer.WriteLine(JsonSerializer.Serialize(item, AppJsonContext.Default.StoredEvent));
            }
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

            var parsed = JsonSerializer.Deserialize(line, AppJsonContext.Default.StoredEvent);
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

    private void Save(SubscriptionFile state)
    {
        var json = JsonSerializer.Serialize(state, AppJsonContext.Default.SubscriptionFile);
        var temporary = _subscriptionPath + ".tmp";
        File.WriteAllText(temporary, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        File.Move(temporary, _subscriptionPath, overwrite: true);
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
        var path = AckPath(sessionId);
        var json = JsonSerializer.Serialize(ack, AppJsonContext.Default.AckFile);
        File.WriteAllText(path, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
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
        DefaultBranch = item.DefaultBranch
    };
}

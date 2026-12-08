namespace GhSubscriptions;

public interface IMcpHost
{
    Task<SubscribeResponse> SubscribePrAsync(PrSubscribeInput input, CancellationToken cancellationToken);

    Task<SubscribeResponse> SubscribeCiAsync(CiSubscribeInput input, CancellationToken cancellationToken);

    ListResponse List(string? sessionId);

    UnsubscribeResponse Unsubscribe(string sessionId, string subscriptionId);

    string ReadEvents(string sessionId, bool acknowledge, int limit, IReadOnlyList<string>? acknowledgeIds = null);
}

public sealed class AppHost : IMcpHost
{
    private readonly StateStore _store;
    private readonly Poller _poller;

    public AppHost(StateStore store, Poller poller)
    {
        _store = store;
        _poller = poller;
    }

    public async Task<SubscribeResponse> SubscribePrAsync(PrSubscribeInput input, CancellationToken cancellationToken)
    {
        string repo;
        int number;
        if (!string.IsNullOrWhiteSpace(input.PrUrl))
        {
            if (!Rules.TryParsePullUrl(input.PrUrl, out repo, out number))
            {
                throw new ArgumentException("prUrl must be an https://github.com/{owner}/{repo}/pull/{number} URL.");
            }
        }
        else if (input.Repo is not null && input.PullNumber is > 0 && Rules.IsRepo(input.Repo))
        {
            repo = input.Repo;
            number = input.PullNumber.Value;
        }
        else
        {
            throw new ArgumentException("Provide prUrl, or repo and pullNumber.");
        }

        var sessionId = RequireSession(input.SessionId);
        var interval = Rules.ClampPollSeconds(input.PollIntervalSeconds);
        var lifetime = Lifetime(input.SessionId, input.ExpiresInSeconds);
        var subscription = new StoredSubscription
        {
            Id = Ids.New("sub_"),
            SessionId = sessionId,
            Kind = "pr",
            Repo = repo,
            PullNumber = number,
            Status = "active",
            CreatedAt = DateTimeOffset.UtcNow,
            ExpiresAt = lifetime.ExpiresAt,
            PendingConfirmation = lifetime.PendingConfirmation,
            PollIntervalSeconds = interval,
            KeepWatchingAfterClose = input.KeepWatchingAfterClose
        };
        var stored = _store.AddOrGet(
            subscription,
            item => item.Kind == "pr"
                && Rules.SameSession(item.SessionId, sessionId)
                && item.PullNumber == number
                && string.Equals(item.Repo, repo, StringComparison.OrdinalIgnoreCase));
        return await FinishAsync(ApplyReuseExpiry(stored, subscription), stored.Id == subscription.Id, cancellationToken);
    }

    public async Task<SubscribeResponse> SubscribeCiAsync(CiSubscribeInput input, CancellationToken cancellationToken)
    {
        if (input.Repo is null || !Rules.IsRepo(input.Repo) || input.Branch is null || !Rules.IsBranch(input.Branch))
        {
            throw new ArgumentException("Provide a repo (owner/name) and a branch name.");
        }

        var sessionId = RequireSession(input.SessionId);
        var lifetime = Lifetime(input.SessionId, input.ExpiresInSeconds);
        var subscription = new StoredSubscription
        {
            Id = Ids.New("sub_"),
            SessionId = sessionId,
            Kind = "ci",
            Repo = input.Repo,
            Branch = input.Branch,
            Status = "active",
            CreatedAt = DateTimeOffset.UtcNow,
            ExpiresAt = lifetime.ExpiresAt,
            PendingConfirmation = lifetime.PendingConfirmation,
            PollIntervalSeconds = Rules.ClampPollSeconds(input.PollIntervalSeconds)
        };
        var stored = _store.AddOrGet(
            subscription,
            item => item.Kind == "ci"
                && Rules.SameSession(item.SessionId, sessionId)
                && string.Equals(item.Repo, input.Repo, StringComparison.OrdinalIgnoreCase)
                && string.Equals(item.Branch, input.Branch, StringComparison.Ordinal));
        return await FinishAsync(ApplyReuseExpiry(stored, subscription), stored.Id == subscription.Id, cancellationToken);
    }

    public ListResponse List(string? sessionId)
    {
        if (sessionId is not null && !Rules.IsSession(sessionId))
        {
            throw new ArgumentException("sessionId must be 3-64 letters, digits, '_' or '-'.");
        }

        var response = new ListResponse();
        foreach (var item in _store.List(sessionId))
        {
            response.Subscriptions.Add(new SubscriptionInfo
            {
                SubscriptionId = item.Id,
                SessionId = item.SessionId,
                Kind = item.Kind,
                Repo = item.Repo,
                PullNumber = item.PullNumber,
                Branch = item.Branch,
                Status = item.Status,
                CloseReason = item.CloseReason,
                LastPollAt = item.LastPollAt,
                ExpiresAt = item.ExpiresAt,
                LastError = item.LastError,
                UnreadCount = _store.UnreadCount(item.SessionId, item.Id)
            });
        }

        return response;
    }

    public UnsubscribeResponse Unsubscribe(string sessionId, string subscriptionId)
    {
        if (!Rules.IsSession(sessionId))
        {
            throw new ArgumentException("sessionId must be 3-64 letters, digits, '_' or '-'.");
        }

        if (string.IsNullOrWhiteSpace(subscriptionId))
        {
            throw new ArgumentException("subscriptionId is required.");
        }

        var found = _store.Find(subscriptionId);
        if (found is null || !Rules.SameSession(found.SessionId, sessionId))
        {
            return new UnsubscribeResponse(false);
        }

        return new UnsubscribeResponse(_store.Close(subscriptionId, "unsubscribed"));
    }

    public string ReadEvents(string sessionId, bool acknowledge, int limit, IReadOnlyList<string>? acknowledgeIds = null)
    {
        if (!Rules.IsSession(sessionId))
        {
            throw new ArgumentException("sessionId must be 3-64 letters, digits, '_' or '-'.");
        }

        if (limit is < 1 or > 100)
        {
            throw new ArgumentException("limit must be between 1 and 100.");
        }

        return EventText.Format(sessionId, _store.ReadEvents(sessionId, acknowledge, limit, acknowledgeIds));
    }

    private async Task<SubscribeResponse> FinishAsync(StoredSubscription stored, bool created, CancellationToken cancellationToken)
    {
        string? warning = null;
        if (created || !stored.BaselineCaptured)
        {
            warning = await _poller.PollAsync(stored.Id, cancellationToken);
        }

        var current = _store.Find(stored.Id) ?? stored;
        return new SubscribeResponse(
            current.Id,
            current.SessionId,
            created,
            current.BaselineCaptured ? "captured" : "pending",
            WatchCommand.Format(current.SessionId, _store.Root),
            warning,
            current.ExpiresAt);
    }

    private StoredSubscription ApplyReuseExpiry(StoredSubscription stored, StoredSubscription requested)
    {
        if (stored.Id != requested.Id && requested.ExpiresAt is { } deadline)
        {
            _store.TightenExpiry(stored.Id, deadline);
        }

        return stored;
    }

    private static string RequireSession(string? sessionId)
    {
        var session = sessionId ?? Ids.New("ses_");
        if (!Rules.IsSession(session))
        {
            throw new ArgumentException("sessionId must be 3-64 letters, digits, '_' or '-'.");
        }

        return Rules.CanonicalSession(session);
    }

    private static (DateTimeOffset? ExpiresAt, bool PendingConfirmation) Lifetime(string? sessionId, int? expiresInSeconds)
    {
        var expiresAt = Expires(expiresInSeconds);
        if (expiresAt is not null || !string.IsNullOrWhiteSpace(sessionId))
        {
            return (expiresAt, false);
        }

        return (DateTimeOffset.UtcNow.AddMinutes(30), true);
    }

    private static DateTimeOffset? Expires(int? seconds)
    {
        if (seconds is null)
        {
            return null;
        }

        if (seconds <= 0)
        {
            throw new ArgumentException("expiresInSeconds must be positive.");
        }

        return DateTimeOffset.UtcNow.AddSeconds(seconds.Value);
    }
}

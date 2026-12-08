namespace GhSubscriptions;

public sealed class Poller
{
    private readonly StateStore _store;
    private readonly IGitHubApi _api;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public Poller(StateStore store, IGitHubApi api)
    {
        _store = store;
        _api = api;
    }

    public async Task LoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                foreach (var subscription in _store.Due(DateTimeOffset.UtcNow))
                {
                    try
                    {
                        await PollAsync(subscription.Id, cancellationToken);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (Exception ex)
                    {
                        Console.Error.WriteLine("ghsub: " + ex.Message);
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("ghsub: " + ex.Message);
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    public async Task<string?> PollAsync(string id, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            return await PollCoreAsync(id, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<string?> PollCoreAsync(string id, CancellationToken cancellationToken)
    {
        if (_store.Expire(id))
        {
            return "Subscription expired.";
        }

        var snapshot = _store.Find(id);
        if (snapshot is null || snapshot.Status != "active")
        {
            return null;
        }

        try
        {
            if (snapshot.Kind == "pr")
            {
                var fetch = await _api.GetPullAsync(snapshot.Repo, snapshot.PullNumber ?? 0, cancellationToken);
                var step = PrMachine.Step(ToPrCursor(snapshot), fetch.Observation, snapshot.Repo, snapshot.PullNumber ?? 0);
                _store.ApplyPull(id, snapshot.LastPollAt, step, DateTimeOffset.UtcNow, ToEvents(snapshot, step.Events));
            }
            else
            {
                var fetch = await _api.GetCiAsync(snapshot.Repo, snapshot.Branch ?? "", cancellationToken);
                var step = CiMachine.Step(ToCiCursor(snapshot), fetch.Observation, snapshot.Repo);
                _store.ApplyCi(id, snapshot.LastPollAt, step, fetch.Observation.DefaultBranch, DateTimeOffset.UtcNow, ToEvents(snapshot, step.Events));
            }

            return null;
        }
        catch (GitHubNotFoundException ex)
        {
            var target = snapshot.Kind == "pr"
                ? snapshot.Repo + "#" + (snapshot.PullNumber ?? 0).ToString(System.Globalization.CultureInfo.InvariantCulture)
                : snapshot.Repo + "@" + snapshot.Branch;
            _store.CloseIfUnchanged(id, snapshot.LastPollAt, "not-found", $"Subscription to {target} closed: GitHub reports it as not found or not accessible.");
            return ex.Message;
        }
        catch (GitHubRateLimitException ex)
        {
            _store.NotePoll(id, snapshot.LastPollAt, DateTimeOffset.UtcNow, ex.Message, ex.RetryAt);
            return ex.Message;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            const string message = "GitHub request timed out.";
            _store.NotePoll(id, snapshot.LastPollAt, DateTimeOffset.UtcNow, message, null);
            return message;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _store.NotePoll(id, snapshot.LastPollAt, DateTimeOffset.UtcNow, ex.Message, null);
            return ex.Message;
        }
    }

    private static PrCursor ToPrCursor(StoredSubscription subscription) => new(
        subscription.BaselineCaptured,
        subscription.KeepWatchingAfterClose,
        subscription.PrState,
        subscription.Merged,
        subscription.HeadSha,
        subscription.CommentIds,
        subscription.ReviewIds,
        subscription.ReviewCommentIds);

    private static CiCursor ToCiCursor(StoredSubscription subscription) =>
        new(subscription.WatchingSha, subscription.LastDeliveredOutcome, subscription.DeliveredSha, subscription.DefaultDelivered);

    private static IReadOnlyList<StoredEvent> ToEvents(StoredSubscription subscription, IReadOnlyList<PendingEvent> events)
    {
        var now = DateTimeOffset.UtcNow;
        return events.Select(item => new StoredEvent
        {
            Id = Ids.New("evt_"),
            SessionId = subscription.SessionId,
            SubscriptionId = subscription.Id,
            Kind = item.Kind,
            Summary = item.Summary,
            PayloadJson = item.PayloadJson,
            CreatedAt = now
        }).ToArray();
    }
}

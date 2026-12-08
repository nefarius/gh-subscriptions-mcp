namespace GhSubscriptions;

public sealed class SubscriptionFile
{
    public int Version { get; set; } = 1;

    public List<StoredSubscription> Subscriptions { get; set; } = [];
}

public sealed class StoredSubscription
{
    public string Id { get; set; } = "";

    public string SessionId { get; set; } = "";

    public string Kind { get; set; } = "";

    public string Repo { get; set; } = "";

    public int? PullNumber { get; set; }

    public string? Branch { get; set; }

    public string Status { get; set; } = "active";

    public string? CloseReason { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset? ExpiresAt { get; set; }

    public DateTimeOffset? LastPollAt { get; set; }

    public DateTimeOffset? NextPollNotBefore { get; set; }

    public string? LastError { get; set; }

    public int PollIntervalSeconds { get; set; } = 20;

    public bool KeepWatchingAfterClose { get; set; }

    public bool PendingConfirmation { get; set; }

    public bool BaselineCaptured { get; set; }

    public string? PrState { get; set; }

    public bool Merged { get; set; }

    public string? HeadSha { get; set; }

    public List<long> CommentIds { get; set; } = [];

    public List<long> ReviewIds { get; set; } = [];

    public List<long> ReviewCommentIds { get; set; } = [];

    public string? WatchingSha { get; set; }

    public string? LastDeliveredOutcome { get; set; }

    public string? DeliveredSha { get; set; }

    public bool DefaultDelivered { get; set; }

    public string? DefaultBranch { get; set; }
}

public sealed class StoredEvent
{
    public string Id { get; set; } = "";

    public string SessionId { get; set; } = "";

    public string SubscriptionId { get; set; } = "";

    public string Kind { get; set; } = "";

    public string Summary { get; set; } = "";

    public string PayloadJson { get; set; } = "{}";

    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class AckFile
{
    public List<string> Ids { get; set; } = [];
}

public sealed record ClosedPayload(string Repo, int? PullNumber, string? Branch, string Reason);

public sealed record PrComment(long Id, string? Author, string? Url, string? Body);

public sealed record PrReview(long Id, string? Author, string? Url, string? State, string? Body);

public sealed record PrReviewComment(long Id, string? Author, string? Url, string? Body, string? Path, int? Line);

public sealed record PrObservation(
    string State,
    bool Merged,
    string HeadSha,
    string Title,
    string HtmlUrl,
    IReadOnlyList<PrComment> Comments,
    IReadOnlyList<PrReview> Reviews,
    IReadOnlyList<PrReviewComment> ReviewComments);

public sealed record PrCursor(
    bool BaselineCaptured,
    bool KeepWatchingAfterClose,
    string? State,
    bool Merged,
    string? HeadSha,
    IReadOnlyList<long> CommentIds,
    IReadOnlyList<long> ReviewIds,
    IReadOnlyList<long> ReviewCommentIds);

public sealed record CiCheck(string Name, bool Terminal, bool Failed, string? Url, bool Inconclusive = false);

public sealed record CiObservation(
    string HeadSha,
    string Branch,
    string DefaultBranch,
    IReadOnlyList<CiCheck> Checks);

public sealed record CiCursor(
    string? WatchingSha,
    string? LastDeliveredOutcome,
    string? DeliveredSha,
    bool DefaultDelivered = false);

public sealed record PendingEvent(string Kind, string Summary, string PayloadJson);

public sealed record PrStep(
    PrCursor Cursor,
    IReadOnlyList<PendingEvent> Events,
    bool Close,
    string? CloseReason);

public sealed record CiStep(
    CiCursor Cursor,
    IReadOnlyList<PendingEvent> Events,
    bool Close,
    string? CloseReason);

public sealed record PullFetch(PrObservation Observation, bool Changed);

public sealed record CiFetch(CiObservation Observation, bool Changed);

public sealed record ConditionalBody(bool NotModified, string Body, string? NextUrl = null, string? LastUrl = null);

public sealed class PendingCommit
{
    public SubscriptionFile? State { get; set; }

    public List<StoredEvent> Events { get; set; } = [];
}

public sealed record SubscribeResponse(
    string SubscriptionId,
    string SessionId,
    bool Created,
    string Baseline,
    string WatchCommand,
    string? Warning,
    DateTimeOffset? ExpiresAt = null);

public sealed record UnsubscribeResponse(bool Removed);

public sealed class SubscriptionInfo
{
    public string SubscriptionId { get; set; } = "";

    public string SessionId { get; set; } = "";

    public string Kind { get; set; } = "";

    public string Repo { get; set; } = "";

    public int? PullNumber { get; set; }

    public string? Branch { get; set; }

    public string Status { get; set; } = "";

    public string? CloseReason { get; set; }

    public DateTimeOffset? LastPollAt { get; set; }

    public DateTimeOffset? ExpiresAt { get; set; }

    public string? LastError { get; set; }

    public int UnreadCount { get; set; }
}

public sealed class ListResponse
{
    public List<SubscriptionInfo> Subscriptions { get; set; } = [];
}

public sealed record PrSubscribeInput(
    string? PrUrl,
    string? Repo,
    int? PullNumber,
    string? SessionId,
    int? ExpiresInSeconds,
    bool KeepWatchingAfterClose,
    int? PollIntervalSeconds);

public sealed record CiSubscribeInput(
    string? Repo,
    string? Branch,
    string? SessionId,
    int? ExpiresInSeconds,
    int? PollIntervalSeconds);

public sealed record CommentPayload(
    string Repo,
    int PullNumber,
    long CommentId,
    string? Author,
    string? Url,
    string? Body);

public sealed record ReviewPayload(
    string Repo,
    int PullNumber,
    long ReviewId,
    string? Author,
    string? State,
    string? Url,
    string? Body);

public sealed record ReviewCommentPayload(
    string Repo,
    int PullNumber,
    long CommentId,
    string? Author,
    string? Path,
    int? Line,
    string? Url,
    string? Body);

public sealed record PullStatePayload(string Repo, int PullNumber, string? Url, string? Title);

public sealed record CiFailedCheck(string Name, string? Url);

public sealed record CiPayload(
    string Repo,
    string Branch,
    string Sha,
    string Outcome,
    IReadOnlyList<CiFailedCheck> Failed);

public sealed record Sentinel(string Id, string SubscriptionId, string Kind, string Summary);

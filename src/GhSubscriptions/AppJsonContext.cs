using System.Text.Json.Serialization;

namespace GhSubscriptions;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(SubscriptionFile))]
[JsonSerializable(typeof(StoredSubscription))]
[JsonSerializable(typeof(StoredEvent))]
[JsonSerializable(typeof(AckFile))]
[JsonSerializable(typeof(PendingCommit))]
[JsonSerializable(typeof(SubscribeResponse))]
[JsonSerializable(typeof(UnsubscribeResponse))]
[JsonSerializable(typeof(ListResponse))]
[JsonSerializable(typeof(SubscriptionInfo))]
[JsonSerializable(typeof(CommentPayload))]
[JsonSerializable(typeof(ReviewPayload))]
[JsonSerializable(typeof(ReviewCommentPayload))]
[JsonSerializable(typeof(PullStatePayload))]
[JsonSerializable(typeof(CiPayload))]
[JsonSerializable(typeof(ClosedPayload))]
[JsonSerializable(typeof(CiFailedCheck))]
[JsonSerializable(typeof(Sentinel))]
[JsonSerializable(typeof(GhRepo))]
[JsonSerializable(typeof(GhBranch))]
[JsonSerializable(typeof(GhPull))]
[JsonSerializable(typeof(List<GhComment>))]
[JsonSerializable(typeof(List<GhReview>))]
[JsonSerializable(typeof(List<GhReviewComment>))]
[JsonSerializable(typeof(GhCheckRuns))]
[JsonSerializable(typeof(GhCommitStatus))]
internal partial class AppJsonContext : JsonSerializerContext;

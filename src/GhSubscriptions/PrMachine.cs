using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace GhSubscriptions;

public static class PrMachine
{
    public static PrStep Step(PrCursor cursor, PrObservation observation, string repo, int pullNumber)
    {
        if (!cursor.BaselineCaptured)
        {
            var baselined = cursor with
            {
                BaselineCaptured = true,
                State = observation.State,
                Merged = observation.Merged,
                HeadSha = observation.HeadSha,
                CommentIds = IdsOf(observation.Comments.Select(item => item.Id)),
                ReviewIds = IdsOf(observation.Reviews.Select(item => item.Id)),
                ReviewCommentIds = IdsOf(observation.ReviewComments.Select(item => item.Id))
            };
            var terminal = IsTerminal(observation);
            var close = terminal && !cursor.KeepWatchingAfterClose;
            return new PrStep(baselined, [], close, close ? CloseReason(observation) : null);
        }

        var events = new List<PendingEvent>();
        foreach (var comment in observation.Comments.OrderBy(item => item.Id))
        {
            if (cursor.CommentIds.Contains(comment.Id))
            {
                continue;
            }

            var excerpt = Rules.OneLine(comment.Body, 140);
            var summary = excerpt.Length == 0
                ? $"Comment by {Author(comment.Author)} on {repo}#{pullNumber}"
                : $"Comment by {Author(comment.Author)} on {repo}#{pullNumber}: {excerpt}";
            events.Add(new PendingEvent(
                "pr_comment",
                summary,
                Json(new CommentPayload(repo, pullNumber, comment.Id, comment.Author, comment.Url, Cap(comment.Body)), AppJsonContext.Default.CommentPayload)));
        }

        foreach (var review in observation.Reviews.OrderBy(item => item.Id))
        {
            if (cursor.ReviewIds.Contains(review.Id))
            {
                continue;
            }

            var state = string.IsNullOrWhiteSpace(review.State) ? "COMMENTED" : review.State;
            var excerpt = Rules.OneLine(review.Body, 140);
            var summary = excerpt.Length == 0
                ? $"Review {state} by {Author(review.Author)} on {repo}#{pullNumber}"
                : $"Review {state} by {Author(review.Author)} on {repo}#{pullNumber}: {excerpt}";
            events.Add(new PendingEvent(
                "pr_review",
                summary,
                Json(new ReviewPayload(repo, pullNumber, review.Id, review.Author, review.State, review.Url, Cap(review.Body)), AppJsonContext.Default.ReviewPayload)));
        }

        foreach (var comment in observation.ReviewComments.OrderBy(item => item.Id))
        {
            if (cursor.ReviewCommentIds.Contains(comment.Id))
            {
                continue;
            }

            var where = string.IsNullOrWhiteSpace(comment.Path) ? repo : comment.Path;
            var excerpt = Rules.OneLine(comment.Body, 140);
            var summary = excerpt.Length == 0
                ? $"Review comment by {Author(comment.Author)} on {where}"
                : $"Review comment by {Author(comment.Author)} on {where}: {excerpt}";
            events.Add(new PendingEvent(
                "pr_review_comment",
                summary,
                Json(
                new ReviewCommentPayload(
                    repo,
                    pullNumber,
                    comment.Id,
                    comment.Author,
                    comment.Path,
                    comment.Line,
                    comment.Url,
                    Cap(comment.Body)),
                AppJsonContext.Default.ReviewCommentPayload)));
        }

        var mergedNow = observation.Merged && !cursor.Merged;
        var closedNow = !observation.Merged
            && IsClosed(observation.State)
            && !IsClosed(cursor.State);
        if (mergedNow)
        {
            events.Add(new PendingEvent(
                "pr_merged",
                $"PR {repo}#{pullNumber} merged",
                Json(new PullStatePayload(repo, pullNumber, observation.HtmlUrl, observation.Title), AppJsonContext.Default.PullStatePayload)));
        }
        else if (closedNow)
        {
            events.Add(new PendingEvent(
                "pr_closed",
                $"PR {repo}#{pullNumber} closed",
                Json(new PullStatePayload(repo, pullNumber, observation.HtmlUrl, observation.Title), AppJsonContext.Default.PullStatePayload)));
        }

        var next = cursor with
        {
            State = observation.State,
            Merged = observation.Merged,
            HeadSha = observation.HeadSha,
            CommentIds = IdsOf(observation.Comments.Select(item => item.Id).Concat(cursor.CommentIds)),
            ReviewIds = IdsOf(observation.Reviews.Select(item => item.Id).Concat(cursor.ReviewIds)),
            ReviewCommentIds = IdsOf(observation.ReviewComments.Select(item => item.Id).Concat(cursor.ReviewCommentIds))
        };
        var shouldClose = IsTerminal(observation) && !cursor.KeepWatchingAfterClose;
        return new PrStep(next, events, shouldClose, shouldClose ? CloseReason(observation) : null);
    }

    private static bool IsTerminal(PrObservation observation) =>
        observation.Merged || IsClosed(observation.State);

    private static bool IsClosed(string? state) =>
        string.Equals(state, "closed", StringComparison.OrdinalIgnoreCase);

    private static string CloseReason(PrObservation observation) =>
        observation.Merged ? "merged" : "closed";

    private static string Author(string? login) =>
        string.IsNullOrWhiteSpace(login) ? "unknown" : login;

    private static string? Cap(string? body) =>
        body is null ? null : body.Length <= 16000 ? body : body[..16000];

    private static IReadOnlyList<long> IdsOf(IEnumerable<long> ids) =>
        ids.Distinct().Order().ToArray();

    private static string Json<T>(T value, JsonTypeInfo<T> info) =>
        JsonSerializer.Serialize(value, info);
}

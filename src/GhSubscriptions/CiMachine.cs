using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace GhSubscriptions;

public static class CiMachine
{
    public static CiStep Step(CiCursor cursor, CiObservation observation, string repo)
    {
        if (!IsTerminal(observation.Checks))
        {
            return new CiStep(cursor with { WatchingSha = observation.HeadSha }, [], false, null);
        }

        var failed = observation.Checks.Where(check => check.Failed).ToArray();
        if (failed.Length == 0 && observation.Checks.Any(check => check.Inconclusive))
        {
            return new CiStep(cursor with { WatchingSha = observation.HeadSha }, [], false, null);
        }
        var outcome = failed.Length > 0 ? "failure" : "success";
        var isDefault = string.Equals(observation.Branch, observation.DefaultBranch, StringComparison.Ordinal);
        var sameDelivery = string.Equals(cursor.DeliveredSha, observation.HeadSha, StringComparison.Ordinal)
            && string.Equals(cursor.LastDeliveredOutcome, outcome, StringComparison.Ordinal);
        bool deliver;
        if (isDefault)
        {
            // An earlier result on this branch, before it was the default, must not suppress the one-shot default delivery.
            deliver = outcome == "failure"
                ? !cursor.DefaultDelivered || !sameDelivery
                : !cursor.DefaultDelivered;
        }
        else if (outcome == "failure")
        {
            deliver = !sameDelivery;
        }
        else
        {
            deliver = !sameDelivery && (cursor.LastDeliveredOutcome is null || cursor.LastDeliveredOutcome == "failure");
        }

        var events = new List<PendingEvent>();
        if (deliver)
        {
            var names = string.Join(", ", failed
                .GroupBy(check => check.Name, StringComparer.Ordinal)
                .Select(group => group.Count() == 1 ? group.Key : group.Key + " (x" + group.Count().ToString(System.Globalization.CultureInfo.InvariantCulture) + ")"));
            var shortSha = observation.HeadSha.Length > 7 ? observation.HeadSha[..7] : observation.HeadSha;
            var summary = outcome == "failure"
                ? $"CI failed on {repo}@{observation.Branch}: {Rules.OneLine(names, 180)}"
                : $"CI succeeded on {repo}@{observation.Branch} ({shortSha})";
            events.Add(new PendingEvent(
                outcome == "failure" ? "ci_failure" : "ci_success",
                summary,
                Json(
                new CiPayload(
                    repo,
                    observation.Branch,
                    observation.HeadSha,
                    outcome,
                    failed.Select(check => new CiFailedCheck(check.Name, check.Url)).ToArray()),
                AppJsonContext.Default.CiPayload)));
        }

        var next = new CiCursor(
            observation.HeadSha,
            deliver ? outcome : cursor.LastDeliveredOutcome,
            deliver ? observation.HeadSha : cursor.DeliveredSha,
            cursor.DefaultDelivered || (isDefault && deliver));
        var close = isDefault && deliver;
        return new CiStep(next, events, close, close ? "default-branch" : null);
    }

    public static bool IsFailedConclusion(string? conclusion) =>
        conclusion is "failure" or "timed_out" or "action_required" or "startup_failure" or "error";

    public static bool IsInconclusiveConclusion(string? conclusion) =>
        conclusion is "cancelled" or "stale";

    public static CiCheck FromConclusion(string name, string? status, string? conclusion, string? url)
    {
        var completed = string.Equals(status, "completed", StringComparison.OrdinalIgnoreCase);
        var inconclusive = completed && IsInconclusiveConclusion(conclusion);
        var failed = completed && IsFailedConclusion(conclusion);
        return new CiCheck(name, completed, failed, url, inconclusive);
    }

    private static bool IsTerminal(IReadOnlyList<CiCheck> checks) =>
        checks.Count > 0 && checks.All(check => check.Terminal);

    private static string Json<T>(T value, JsonTypeInfo<T> info) =>
        JsonSerializer.Serialize(value, info);
}

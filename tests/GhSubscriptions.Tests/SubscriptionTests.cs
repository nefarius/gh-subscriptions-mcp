using System.Net;
using System.Text;

namespace GhSubscriptions.Tests;

public sealed class PrMachineTests
{
    [Fact]
    public void BaselineEmitsNothingAndClosesAnAlreadyMergedPull()
    {
        var step = PrMachine.Step(Cursor(), Observation(merged: true, state: "closed"), "acme/widget", 3);

        Assert.Empty(step.Events);
        Assert.True(step.Cursor.BaselineCaptured);
        Assert.True(step.Close);
        Assert.Equal("merged", step.CloseReason);
    }

    [Fact]
    public void NewCommentIsDeliveredOnce()
    {
        var baseline = PrMachine.Step(Cursor(), Observation(commentId: 1), "acme/widget", 3);
        var repeat = PrMachine.Step(baseline.Cursor, Observation(commentId: 1, title: "renamed"), "acme/widget", 3);
        var added = PrMachine.Step(repeat.Cursor, Observation(commentId: 2, body: "Ship it\nnow"), "acme/widget", 3);

        Assert.Empty(repeat.Events);
        var delivered = Assert.Single(added.Events);
        Assert.Equal("pr_comment", delivered.Kind);
        Assert.Contains("Ship it now", delivered.Summary, StringComparison.Ordinal);
        Assert.DoesNotContain("\n", delivered.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public void MergeEmitsOneEventAndCloseCanBeSuppressed()
    {
        var open = PrMachine.Step(Cursor(), Observation(), "acme/widget", 3);
        var merged = PrMachine.Step(open.Cursor, Observation(merged: true, state: "closed"), "acme/widget", 3);
        var kept = PrMachine.Step(Cursor(keepOpen: true), Observation(merged: true, state: "closed"), "acme/widget", 3);

        Assert.Equal("pr_merged", Assert.Single(merged.Events).Kind);
        Assert.True(merged.Close);
        Assert.False(kept.Close);
        Assert.Empty(kept.Events);
    }

    private static PrCursor Cursor(bool keepOpen = false) =>
        new(false, keepOpen, null, false, null, [], [], []);

    private static PrObservation Observation(
        bool merged = false,
        string state = "open",
        long? commentId = null,
        string title = "Fan",
        string? body = "hello") =>
        new(
            state,
            merged,
            "abc",
            title,
            "https://github.com/acme/widget/pull/3",
            commentId is long id ? [new PrComment(id, "octocat", "https://example.test", body)] : [],
            [],
            []);
}

public sealed class CiMachineTests
{
    [Fact]
    public void EmptyOrPendingChecksDoNotDeliver()
    {
        Assert.Empty(CiMachine.Step(Cursor(), Observation("sha-a", []), "acme/widget").Events);
        var pending = CiMachine.Step(Cursor(), Observation("sha-a", [new CiCheck("build", false, false, null)]), "acme/widget");
        Assert.Empty(pending.Events);
        Assert.Equal("sha-a", pending.Cursor.WatchingSha);
    }

    [Fact]
    public void SupersededHeadIsNotDeliveredUntilItIsTerminal()
    {
        var started = CiMachine.Step(Cursor(), Observation("sha-a", [new CiCheck("build", false, false, null)]), "acme/widget");
        var replaced = CiMachine.Step(started.Cursor, Observation("sha-b", [new CiCheck("build", false, false, null)]), "acme/widget");

        Assert.Empty(replaced.Events);
        Assert.Equal("sha-b", replaced.Cursor.WatchingSha);
        Assert.Null(replaced.Cursor.DeliveredSha);
    }

    [Fact]
    public void FailureAlwaysDeliversAndRepeatedSuccessDoesNot()
    {
        var failed = CiMachine.Step(Cursor(), Observation("sha-a", [Check("build", "failure"), Check("lint", "success")]), "acme/widget");
        var recovered = CiMachine.Step(failed.Cursor, Observation("sha-a", [Check("build", "success"), Check("lint", "success")]), "acme/widget");
        var greenAgain = CiMachine.Step(recovered.Cursor, Observation("sha-b", [Check("build", "success")]), "acme/widget");

        var failure = Assert.Single(failed.Events);
        Assert.Equal("ci_failure", failure.Kind);
        Assert.Contains("build", failure.Summary, StringComparison.Ordinal);
        Assert.Equal("ci_success", Assert.Single(recovered.Events).Kind);
        Assert.Empty(greenAgain.Events);
    }

    [Fact]
    public void DefaultBranchClosesAfterOneTerminalResult()
    {
        var step = CiMachine.Step(Cursor(), Observation("sha-a", [Check("build", "success")], "master", "master"), "acme/widget");

        Assert.Equal("ci_success", Assert.Single(step.Events).Kind);
        Assert.True(step.Close);
        Assert.Equal("default-branch", step.CloseReason);
    }

    private static CiCursor Cursor() => new(null, null, null);

    private static CiCheck Check(string name, string conclusion) =>
        new(name, true, CiMachine.IsFailedConclusion(conclusion), "https://example.test/" + name);

    private static CiObservation Observation(
        string sha,
        IReadOnlyList<CiCheck> checks,
        string branch = "feature",
        string defaultBranch = "master") =>
        new(sha, branch, defaultBranch, checks);
}

public sealed class GitHubApiTests
{
    [Fact]
    public async Task NotModifiedReusesTheCachedBody()
    {
        var handler = new EtagHandler();
        var api = new GitHubApi(new HttpClient(handler));

        var first = await api.GetPullAsync("acme/widget", 3, CancellationToken.None);
        var second = await api.GetPullAsync("acme/widget", 3, CancellationToken.None);

        Assert.Equal("Fan", first.Observation.Title);
        Assert.True(first.Changed);
        Assert.False(second.Changed);
        Assert.Equal("Fan", second.Observation.Title);
        Assert.Equal(8, handler.Calls);
    }

    [Fact]
    public async Task RateLimitExposesTheRetryTime()
    {
        var handler = new RateLimitHandler();
        var api = new ConditionalGet(new HttpClient(handler));

        var error = await Assert.ThrowsAsync<GitHubRateLimitException>(() => api.GetAsync("https://api.github.com/rate", CancellationToken.None));

        Assert.True(error.RetryAt > DateTimeOffset.UtcNow);
    }

    private sealed class EtagHandler : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            if (request.Headers.IfNoneMatch.Count > 0)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotModified));
            }

            var path = request.RequestUri?.AbsolutePath ?? "";
            var array = path.Contains("comments", StringComparison.Ordinal) || path.EndsWith("/reviews", StringComparison.Ordinal);
            var body = array
                ? "[]"
                : """{"state":"open","merged":false,"title":"Fan","html_url":"https://github.com/acme/widget/pull/3","head":{"sha":"abc123"}}""";
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
            response.Headers.ETag = new System.Net.Http.Headers.EntityTagHeaderValue("\"v1\"");
            return Task.FromResult(response);
        }
    }

    private sealed class RateLimitHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(HttpStatusCode.Forbidden)
            {
                Content = new StringContent("API rate limit exceeded")
            };
            response.Headers.TryAddWithoutValidation("Retry-After", "30");
            return Task.FromResult(response);
        }
    }
}

public sealed class PollerTests
{
    [Fact]
    public async Task BaselineThenCommentAndDedup()
    {
        var root = Temp();
        try
        {
            var store = new StateStore(root);
            var api = new FakeGitHub
            {
                Pull = new PrObservation("open", false, "sha", "Fan", "https://example.test", [], [], [])
            };
            var poller = new Poller(store, api);
            var host = new AppHost(store, poller);
            var created = await host.SubscribePrAsync(new PrSubscribeInput(null, "acme/widget", 3, "ses_test", null, false, 20), CancellationToken.None);
            var again = await host.SubscribePrAsync(new PrSubscribeInput("https://github.com/acme/widget/pull/3", null, null, "ses_test", null, false, 20), CancellationToken.None);

            Assert.True(created.Created);
            Assert.Equal("captured", created.Baseline);
            Assert.Contains("watch --session ses_test", created.WatchCommand, StringComparison.Ordinal);
            Assert.False(again.Created);
            Assert.Equal(created.SubscriptionId, again.SubscriptionId);
            Assert.Empty(store.ReadEvents("ses_test", acknowledge: false, 10));

            api.Pull = new PrObservation(
                "open",
                false,
                "sha",
                "Fan",
                "https://example.test",
                [new PrComment(9, "coderabbitai", "https://example.test/c", "Look here")],
                [],
                []);
            await poller.PollAsync(created.SubscriptionId, CancellationToken.None);
            var events = store.ReadEvents("ses_test", acknowledge: true, 10);

            Assert.Equal("pr_comment", Assert.Single(events).Kind);
            Assert.Empty(store.ReadEvents("ses_test", acknowledge: false, 10));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task NotFoundClosesTheSubscription()
    {
        var root = Temp();
        try
        {
            var store = new StateStore(root);
            var api = new FakeGitHub { Error = new GitHubNotFoundException("https://api.github.com/missing") };
            var poller = new Poller(store, api);
            var host = new AppHost(store, poller);
            var created = await host.SubscribeCiAsync(new CiSubscribeInput("acme/widget", "feature", "ses_ci", null, 20), CancellationToken.None);
            var stored = store.Find(created.SubscriptionId);

            Assert.Equal("pending", created.Baseline);
            Assert.NotNull(created.Warning);
            Assert.Equal("closed", stored?.Status);
            Assert.Equal("not-found", stored?.CloseReason);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static string Temp()
    {
        var path = Path.Combine(Path.GetTempPath(), "ghsub-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private sealed class FakeGitHub : IGitHubApi
    {
        public PrObservation? Pull { get; set; }

        public Exception? Error { get; set; }

        public Task<PullFetch> GetPullAsync(string repo, int number, CancellationToken cancellationToken)
        {
            if (Error is not null)
            {
                throw Error;
            }

            return Task.FromResult(new PullFetch(Pull!, true));
        }

        public Task<CiFetch> GetCiAsync(string repo, string branch, CancellationToken cancellationToken)
        {
            if (Error is not null)
            {
                throw Error;
            }

            throw new InvalidOperationException("CI was not arranged.");
        }
    }
}

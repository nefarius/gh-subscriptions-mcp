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
        var repeated = CiMachine.Step(
            Cursor(),
            Observation("sha-r", [Check("Dependabot", "failure"), Check("Dependabot", "failure"), Check("lint", "failure"), Check("build", "success")]),
            "acme/widget");
        var repeatedSummary = Assert.Single(repeated.Events).Summary;
        Assert.Contains("Dependabot (x2), lint", repeatedSummary, StringComparison.Ordinal);
        Assert.DoesNotContain("Dependabot, Dependabot", repeatedSummary, StringComparison.Ordinal);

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

    [Fact]
    public void BecomingTheDefaultBranchDeliversTheTerminalResult()
    {
        var feature = CiMachine.Step(Cursor(), Observation("sha-a", [Check("build", "success")], "feature", "master"), "acme/widget");
        var nowDefault = CiMachine.Step(feature.Cursor, Observation("sha-a", [Check("build", "success")], "feature", "feature"), "acme/widget");
        var failed = CiMachine.Step(Cursor(), Observation("sha-b", [Check("build", "failure")], "topic", "master"), "acme/widget");
        var failedOnDefault = CiMachine.Step(failed.Cursor, Observation("sha-b", [Check("build", "failure")], "topic", "topic"), "acme/widget");

        Assert.False(feature.Close);
        Assert.Equal("ci_success", Assert.Single(nowDefault.Events).Kind);
        Assert.True(nowDefault.Close);
        Assert.Equal("ci_failure", Assert.Single(failed.Events).Kind);
        Assert.Equal("ci_failure", Assert.Single(failedOnDefault.Events).Kind);
        Assert.True(failedOnDefault.Close);
    }

    [Fact]
    public void CancelledAndStaleChecksDoNotSucceedOrCloseTheDefaultBranch()
    {
        var cancelled = CiMachine.Step(Cursor(), Observation("sha-a", [Check("build", "cancelled")], "master", "master"), "acme/widget");
        var stale = CiMachine.Step(Cursor(), Observation("sha-a", [Check("build", "stale")], "master", "master"), "acme/widget");
        var neutral = CiMachine.Step(Cursor(), Observation("sha-a", [Check("build", "neutral"), Check("lint", "skipped")]), "acme/widget");
        var failedDespiteCancelled = CiMachine.Step(Cursor(), Observation("sha-a", [Check("build", "cancelled"), Check("lint", "failure")], "master", "master"), "acme/widget");

        Assert.Empty(cancelled.Events);
        Assert.False(cancelled.Close);
        Assert.Empty(stale.Events);
        Assert.False(stale.Close);
        Assert.Equal("ci_success", Assert.Single(neutral.Events).Kind);
        Assert.Equal("ci_failure", Assert.Single(failedDespiteCancelled.Events).Kind);
    }

    private static CiCursor Cursor() => new(null, null, null);

    private static CiCheck Check(string name, string conclusion) =>
        CiMachine.FromConclusion(name, "completed", conclusion, "https://example.test/" + name);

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
    public async Task CommentAndReviewPagesFollowTheNextLink()
    {
        var handler = new PageHandler();
        var api = new GitHubApi(new HttpClient(handler));

        var first = await api.GetPullAsync("acme/widget", 3, CancellationToken.None);
        var second = await api.GetPullAsync("acme/widget", 3, CancellationToken.None);

        Assert.Equal([1L, 2L], first.Observation.Comments.Select(item => item.Id).ToArray());
        Assert.Equal("one", first.Observation.Comments[0].Body);
        Assert.Equal("two", first.Observation.Comments[1].Body);
        Assert.True(first.Changed);
        Assert.False(second.Changed);
        Assert.Equal(2, handler.SecondPageCalls);
        Assert.Equal(10, handler.Calls);
    }

    [Fact]
    public void WatchCommandQuotesTheStateDirectoryLiterally()
    {
        Assert.Equal("'/tmp/gh$ub'\\''s dir;rm'", Rules.ShellQuote("/tmp/gh$ub's dir;rm"));
        Assert.Equal("'C:\\gh$ub''s dir'", Rules.PowerShellQuote("C:\\gh$ub's dir"));
        Assert.Equal("'C:\\it\u2019\u2019s \u2018\u2018a\u2018\u2018 \u201A\u201A \u201B\u201B'", Rules.PowerShellQuote("C:\\it\u2019s \u2018a\u2018 \u201A \u201B"));

        var command = WatchCommand.Format("Ses_One", "/tmp/gh$ub's dir;rm");
        var quoted = OperatingSystem.IsWindows()
            ? Rules.PowerShellQuote("/tmp/gh$ub's dir;rm")
            : Rules.ShellQuote("/tmp/gh$ub's dir;rm");

        Assert.Contains("watch --session ses_one --state ", command, StringComparison.Ordinal);
        Assert.Contains(quoted, command, StringComparison.Ordinal);
        if (OperatingSystem.IsWindows())
        {
            Assert.StartsWith("& ", command, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task ReviewsComeFromTheNewestPages()
    {
        var handler = new NewestReviewHandler();
        var api = new GitHubApi(new HttpClient(handler));

        var fetch = await api.GetPullAsync("acme/widget", 3, CancellationToken.None);

        Assert.Equal([5L, 6L, 7L, 8L], fetch.Observation.Reviews.Select(item => item.Id).ToArray());
        Assert.Equal(5, handler.ReviewRequests);
        Assert.DoesNotContain(handler.Pages, page => page is 2 or 3 or 4);
    }

    [Fact]
    public async Task CommentPagesStopAfterFive()
    {
        var handler = new EndlessCommentHandler();
        var api = new GitHubApi(new HttpClient(handler));

        var fetch = await api.GetPullAsync("acme/widget", 3, CancellationToken.None);

        Assert.Equal(5, handler.CommentPages);
        Assert.Equal(5, fetch.Observation.Comments.Count);
    }

    [Fact]
    public async Task CommitStatusAggregateBlocksAPartialSuccess()
    {
        var pending = new StatusHandler
        {
            ChecksJson = """{"check_runs":[]}""",
            StatusJson = """{"state":"pending","total_count":2,"statuses":[{"context":"ci","state":"success"}]}"""
        };
        var failure = new StatusHandler
        {
            ChecksJson = """{"check_runs":[]}""",
            StatusJson = """{"state":"failure","total_count":2,"statuses":[{"context":"ci","state":"success"}]}"""
        };
        var checksOnly = new StatusHandler();
        var cancelled = new StatusHandler
        {
            ChecksJson = """{"check_runs":[{"name":"build","status":"completed","conclusion":"cancelled"}]}""",
            StatusJson = """{"state":"pending","statuses":[]}"""
        };

        var pendingStep = await Ci("acme/widget", pending);
        var failureStep = await Ci("acme/widget", failure);
        var checksStep = await Ci("acme/widget", checksOnly);
        var cancelledStep = await Ci("acme/widget", cancelled);

        Assert.Empty(pendingStep.Events);
        Assert.False(pendingStep.Close);
        Assert.Equal("ci_failure", Assert.Single(failureStep.Events).Kind);
        Assert.Equal("ci_success", Assert.Single(checksStep.Events).Kind);
        Assert.True(checksStep.Close);
        Assert.Empty(cancelledStep.Events);
        Assert.False(cancelledStep.Close);
    }

    [Fact]
    public async Task TruncatedCheckRunsDoNotCountAsSuccess()
    {
        var byCount = new StatusHandler
        {
            ChecksJson = """{"total_count":101,"check_runs":[{"name":"build","status":"completed","conclusion":"success"}]}""",
            StatusJson = """{"state":"success","statuses":[]}"""
        };
        var byLink = new StatusHandler
        {
            ChecksJson = """{"check_runs":[{"name":"build","status":"completed","conclusion":"success"}]}""",
            StatusJson = """{"state":"success","statuses":[]}""",
            ChecksLink = "<https://api.github.com/repos/acme/widget/commits/abc123/check-runs?per_page=100&page=2>; rel=\"next\""
        };
        var failed = new StatusHandler
        {
            ChecksJson = """{"total_count":101,"check_runs":[{"name":"build","status":"completed","conclusion":"failure"}]}""",
            StatusJson = """{"state":"success","statuses":[]}"""
        };

        var countStep = await Ci("acme/widget", byCount);
        var linkStep = await Ci("acme/widget", byLink);
        var failedStep = await Ci("acme/widget", failed);

        Assert.Empty(countStep.Events);
        Assert.False(countStep.Close);
        Assert.Empty(linkStep.Events);
        Assert.False(linkStep.Close);
        Assert.Equal("ci_failure", Assert.Single(failedStep.Events).Kind);
    }

    private static async Task<CiStep> Ci(string repo, HttpMessageHandler handler)
    {
        var api = new GitHubApi(new HttpClient(handler));
        var fetch = await api.GetCiAsync(repo, "master", CancellationToken.None);
        return CiMachine.Step(new CiCursor(null, null, null), fetch.Observation, repo);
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

    private sealed class PageHandler : HttpMessageHandler
    {
        public int Calls { get; private set; }

        public int SecondPageCalls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            var url = request.RequestUri?.AbsoluteUri ?? "";
            if (url.Contains("page=2", StringComparison.Ordinal))
            {
                SecondPageCalls++;
            }

            if (request.Headers.IfNoneMatch.Count > 0)
            {
                var cached = new HttpResponseMessage(HttpStatusCode.NotModified);
                if (url.Contains("/issues/", StringComparison.Ordinal) && !url.Contains("page=2", StringComparison.Ordinal))
                {
                    cached.Headers.TryAddWithoutValidation("Link", "<https://api.github.com/repos/acme/widget/issues/3/comments?per_page=100&page=2>; rel=\"next\"");
                }

                return Task.FromResult(cached);
            }

            var path = request.RequestUri?.AbsolutePath ?? "";
            string body;
            if (url.Contains("page=2", StringComparison.Ordinal))
            {
                body = """[{"id":2,"user":{"login":"octocat"},"body":"two"}]""";
            }
            else if (path.Contains("/issues/", StringComparison.Ordinal))
            {
                body = """[{"id":1,"user":{"login":"octocat"},"body":"one"}]""";
            }
            else if (path.Contains("comments", StringComparison.Ordinal) || path.EndsWith("/reviews", StringComparison.Ordinal))
            {
                body = "[]";
            }
            else
            {
                body = """{"state":"open","merged":false,"title":"Fan","html_url":"https://github.com/acme/widget/pull/3","head":{"sha":"abc123"}}""";
            }

            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
            response.Headers.ETag = new System.Net.Http.Headers.EntityTagHeaderValue("\"page\"");
            if (path.Contains("/issues/", StringComparison.Ordinal) && !url.Contains("page=2", StringComparison.Ordinal))
            {
                response.Headers.TryAddWithoutValidation("Link", "<https://api.github.com/repos/acme/widget/issues/3/comments?per_page=100&page=2>; rel=\"next\"");
            }

            return Task.FromResult(response);
        }
    }

    private sealed class NewestReviewHandler : HttpMessageHandler
    {
        public int ReviewRequests { get; private set; }

        public List<int> Pages { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath ?? "";
            var query = request.RequestUri?.Query ?? "";
            var page = 1;
            foreach (var part in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                if (part.StartsWith("page=", StringComparison.Ordinal))
                {
                    page = int.Parse(part["page=".Length..], System.Globalization.CultureInfo.InvariantCulture);
                }
            }

            string body;
            if (path.EndsWith("/reviews", StringComparison.Ordinal))
            {
                ReviewRequests++;
                Pages.Add(page);
                body = $$"""[{"id":{{page}},"user":{"login":"octocat"},"state":"COMMENTED","body":"review"}]""";
            }
            else if (path.Contains("comments", StringComparison.Ordinal))
            {
                body = "[]";
            }
            else
            {
                body = """{"state":"open","merged":false,"title":"Fan","html_url":"https://github.com/acme/widget/pull/3","head":{"sha":"abc123"}}""";
            }

            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
            if (path.EndsWith("/reviews", StringComparison.Ordinal) && page == 1)
            {
                response.Headers.TryAddWithoutValidation(
                    "Link",
                    "<https://api.github.com/repos/acme/widget/pulls/3/reviews?per_page=100&page=2>; rel=\"next\", <https://api.github.com/repos/acme/widget/pulls/3/reviews?per_page=100&page=8>; rel=\"last\"");
            }

            return Task.FromResult(response);
        }
    }

    private sealed class EndlessCommentHandler : HttpMessageHandler
    {
        public int CommentPages { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath ?? "";
            string body;
            if (path.Contains("/issues/", StringComparison.Ordinal))
            {
                CommentPages++;
                body = $$"""[{"id":{{CommentPages}},"user":{"login":"octocat"},"body":"page"}]""";
            }
            else if (path.Contains("comments", StringComparison.Ordinal) || path.EndsWith("/reviews", StringComparison.Ordinal))
            {
                body = "[]";
            }
            else
            {
                body = """{"state":"open","merged":false,"title":"Fan","html_url":"https://github.com/acme/widget/pull/3","head":{"sha":"abc123"}}""";
            }

            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
            if (path.Contains("/issues/", StringComparison.Ordinal))
            {
                var next = CommentPages + 1;
                response.Headers.TryAddWithoutValidation("Link", $"<https://api.github.com/repos/acme/widget/issues/3/comments?per_page=100&page={next.ToString(System.Globalization.CultureInfo.InvariantCulture)}>; rel=\"next\"");
            }

            return Task.FromResult(response);
        }
    }

    private sealed class StatusHandler : HttpMessageHandler
    {
        public string ChecksJson { get; set; } = """{"check_runs":[{"name":"build","status":"completed","conclusion":"success"}]}""";

        public string StatusJson { get; set; } = """{"state":"pending","statuses":[]}""";

        public string? ChecksLink { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath ?? "";
            var checks = path.Contains("check-runs", StringComparison.Ordinal);
            var body = path.EndsWith("/status", StringComparison.Ordinal)
                ? StatusJson
                : checks
                    ? ChecksJson
                    : path.Contains("/branches/", StringComparison.Ordinal)
                        ? """{"commit":{"sha":"abc123"}}"""
                        : """{"default_branch":"master"}""";
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
            if (checks && ChecksLink is not null)
            {
                response.Headers.TryAddWithoutValidation("Link", ChecksLink);
            }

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
            Assert.Contains(Rules.ShellQuote(store.Root), created.WatchCommand, StringComparison.Ordinal);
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

    [Fact]
    public async Task RequestTimeoutStaysPendingAndCallerCancellationPropagates()
    {
        var root = Temp();
        try
        {
            var store = new StateStore(root);
            var api = new FakeGitHub { Error = new OperationCanceledException() };
            var poller = new Poller(store, api);
            var host = new AppHost(store, poller);
            var created = await host.SubscribeCiAsync(new CiSubscribeInput("acme/widget", "feature", "ses_time", null, 20), CancellationToken.None);

            Assert.Equal("pending", created.Baseline);
            Assert.Equal("GitHub request timed out.", created.Warning);
            Assert.Equal("active", store.Find(created.SubscriptionId)?.Status);

            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                host.SubscribeCiAsync(new CiSubscribeInput("acme/widget", "other", "ses_stop", null, 20), cancellation.Token));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task DueFailureDoesNotStopTheLoop()
    {
        var root = Temp();
        try
        {
            var store = new StateStore(root);
            File.WriteAllText(Path.Combine(root, "subscriptions.json"), "{");
            var poller = new Poller(store, new FakeGitHub());
            using var cancellation = new CancellationTokenSource();
            var loop = poller.LoopAsync(cancellation.Token);
            await Task.Delay(50);
            cancellation.Cancel();
            await loop;
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task OmittedSessionExpiresUntilTheWatcherConfirmsIt()
    {
        var root = Temp();
        try
        {
            var store = new StateStore(root);
            var poller = new Poller(store, new FakeGitHub
            {
                Pull = new PrObservation("open", false, "sha", "Fan", "https://example.test", [], [], [])
            });
            var host = new AppHost(store, poller);
            var created = await host.SubscribePrAsync(new PrSubscribeInput(null, "acme/widget", 8, null, null, false, 20), CancellationToken.None);
            var stored = store.Find(created.SubscriptionId);

            Assert.True(stored?.PendingConfirmation);
            Assert.True(stored?.ExpiresAt > DateTimeOffset.UtcNow.AddMinutes(20));
            store.ConfirmSession(created.SessionId);
            var confirmed = store.Find(created.SubscriptionId);
            Assert.False(confirmed?.PendingConfirmation);
            Assert.Null(confirmed?.ExpiresAt);
            Assert.False(store.Expire(created.SubscriptionId));
            Assert.Equal("active", store.Find(created.SubscriptionId)?.Status);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task StricterReuseKeepsTheEarlierDeadline()
    {
        var root = Temp();
        try
        {
            var store = new StateStore(root);
            var poller = new Poller(store, new FakeGitHub
            {
                Pull = new PrObservation("open", false, "sha", "Fan", "https://example.test", [], [], [])
            });
            var host = new AppHost(store, poller);
            var created = await host.SubscribePrAsync(new PrSubscribeInput(null, "acme/widget", 9, "ses_bound", null, false, 20), CancellationToken.None);
            var again = await host.SubscribePrAsync(new PrSubscribeInput(null, "acme/widget", 9, "ses_bound", 60, false, 20), CancellationToken.None);
            var longer = await host.SubscribePrAsync(new PrSubscribeInput(null, "acme/widget", 9, "ses_bound", 3600, false, 20), CancellationToken.None);
            var stored = store.Find(created.SubscriptionId);

            Assert.Null(created.ExpiresAt);
            Assert.False(again.Created);
            Assert.Equal(created.SubscriptionId, again.SubscriptionId);
            Assert.NotNull(again.ExpiresAt);
            Assert.True(again.ExpiresAt <= DateTimeOffset.UtcNow.AddSeconds(60));
            Assert.True(again.ExpiresAt > DateTimeOffset.UtcNow.AddSeconds(30));
            Assert.Equal(again.ExpiresAt, stored?.ExpiresAt);
            Assert.Equal(again.ExpiresAt, longer.ExpiresAt);
            store.ConfirmSession(created.SessionId);
            Assert.Equal(again.ExpiresAt, store.Find(created.SubscriptionId)?.ExpiresAt);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void LaterRequestedDeadlineStillEndsConfirmationAndStaleNotFoundIsIgnored()
    {
        var root = Temp();
        try
        {
            var store = new StateStore(root);
            var polled = DateTimeOffset.UtcNow;
            store.AddOrGet(new StoredSubscription
            {
                Id = "sub_pend",
                SessionId = "ses_pend",
                Kind = "ci",
                Repo = "acme/widget",
                Branch = "main",
                Status = "active",
                PendingConfirmation = true,
                ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5),
                LastPollAt = polled,
                CreatedAt = DateTimeOffset.UtcNow,
                PollIntervalSeconds = 20
            }, _ => false);
            var earlier = store.Find("sub_pend")?.ExpiresAt;

            store.TightenExpiry("sub_pend", DateTimeOffset.UtcNow.AddHours(1));
            store.ConfirmSession("ses_pend");
            var stored = store.Find("sub_pend");

            Assert.False(stored?.PendingConfirmation);
            Assert.Equal(earlier, stored?.ExpiresAt);
            Assert.False(store.CloseIfUnchanged("sub_pend", polled.AddSeconds(-30), "not-found"));
            Assert.Equal("active", store.Find("sub_pend")?.Status);
            Assert.True(store.CloseIfUnchanged("sub_pend", polled, "not-found"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task UnsubscribeOnlyClosesTheCallersOwnSubscription()
    {
        var root = Temp();
        try
        {
            var store = new StateStore(root);
            var poller = new Poller(store, new FakeGitHub
            {
                Pull = new PrObservation("open", false, "sha", "Fan", "https://example.test", [], [], [])
            });
            var host = new AppHost(store, poller);
            var created = await host.SubscribePrAsync(new PrSubscribeInput(null, "acme/widget", 11, "ses_owner", null, false, 20), CancellationToken.None);

            Assert.False(host.Unsubscribe("ses_other", created.SubscriptionId).Removed);
            Assert.Equal("active", store.Find(created.SubscriptionId)?.Status);
            Assert.True(host.Unsubscribe("SES_OWNER", created.SubscriptionId).Removed);
            Assert.Equal("closed", store.Find(created.SubscriptionId)?.Status);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task CancelledWatcherStartupKeepsTheGeneratedDeadline()
    {
        var root = Temp();
        try
        {
            var store = new StateStore(root);
            store.AddOrGet(new StoredSubscription
            {
                Id = "sub_gen",
                SessionId = "ses_gen",
                Kind = "ci",
                Repo = "acme/widget",
                Branch = "main",
                Status = "active",
                PendingConfirmation = true,
                ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(30),
                CreatedAt = DateTimeOffset.UtcNow,
                PollIntervalSeconds = 20
            }, _ => false);
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();

            var code = await WatchRunner.RunAsync(root, "ses_gen", new StringWriter(), new StringWriter(), TimeSpan.FromMilliseconds(50), cancellation.Token);
            var stored = store.Find("sub_gen");

            Assert.Equal(0, code);
            Assert.True(stored?.PendingConfirmation);
            Assert.NotNull(stored?.ExpiresAt);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void LinkAliasesShareOneStateIdentity()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var root = Temp();
        var alias = root + "-alias";
        try
        {
            Directory.CreateSymbolicLink(alias, root);

            Assert.Equal(StateStore.CanonicalDirectory(root), StateStore.CanonicalDirectory(alias));
        }
        finally
        {
            if (Directory.Exists(alias))
            {
                Directory.Delete(alias);
            }

            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task NotFoundAfterABaselineQueuesAClosingEvent()
    {
        var root = Temp();
        try
        {
            var store = new StateStore(root);
            var polled = DateTimeOffset.UtcNow;
            store.AddOrGet(new StoredSubscription
            {
                Id = "sub_gone",
                SessionId = "ses_gone",
                Kind = "pr",
                Repo = "acme/widget",
                PullNumber = 4,
                Status = "active",
                BaselineCaptured = true,
                LastPollAt = polled.AddMinutes(-1),
                CreatedAt = polled,
                PollIntervalSeconds = 20
            }, _ => false);
            var poller = new Poller(store, new FakeGitHub { Error = new GitHubNotFoundException("https://api.github.com/missing") });

            await poller.PollAsync("sub_gone", CancellationToken.None);
            var events = store.ReadEvents("ses_gone", acknowledge: false, 10);

            Assert.Equal("closed", store.Find("sub_gone")?.Status);
            Assert.Equal("subscription_closed", Assert.Single(events).Kind);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void NotFoundAfterTheDeadlineIsDiscardedAsExpired()
    {
        var root = Temp();
        try
        {
            var store = new StateStore(root);
            var polled = DateTimeOffset.UtcNow;
            store.AddOrGet(new StoredSubscription
            {
                Id = "sub_late404",
                SessionId = "ses_late404",
                Kind = "ci",
                Repo = "acme/widget",
                Branch = "main",
                Status = "active",
                BaselineCaptured = true,
                ExpiresAt = polled.AddSeconds(-5),
                LastPollAt = polled.AddMinutes(-1),
                CreatedAt = polled,
                PollIntervalSeconds = 20
            }, _ => false);

            var closed = store.CloseIfUnchanged("sub_late404", polled.AddMinutes(-1), "not-found", "gone");

            Assert.False(closed);
            Assert.Equal("expired", store.Find("sub_late404")?.CloseReason);
            Assert.Empty(store.ReadEvents("ses_late404", acknowledge: false, 10));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ConfirmSessionLeavesAnExpiredDeadlineForThePoller()
    {
        var root = Temp();
        try
        {
            var store = new StateStore(root);
            store.AddOrGet(new StoredSubscription
            {
                Id = "sub_due",
                SessionId = "ses_due",
                Kind = "ci",
                Repo = "acme/widget",
                Branch = "main",
                Status = "active",
                PendingConfirmation = true,
                ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1),
                CreatedAt = DateTimeOffset.UtcNow,
                PollIntervalSeconds = 20
            }, _ => false);

            store.ConfirmSession("ses_due");
            var stored = store.Find("sub_due");

            Assert.True(stored?.PendingConfirmation);
            Assert.NotNull(stored?.ExpiresAt);
            Assert.True(store.Expire("sub_due"));
            Assert.Equal("expired", store.Find("sub_due")?.CloseReason);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void SessionIdentityIgnoresCase()
    {
        var root = Temp();
        try
        {
            var store = new StateStore(root);
            store.AddOrGet(new StoredSubscription
            {
                Id = "sub_case",
                SessionId = "Ses_Case",
                Kind = "pr",
                Repo = "acme/widget",
                PullNumber = 3,
                Status = "active",
                CreatedAt = DateTimeOffset.UtcNow,
                PollIntervalSeconds = 20
            }, _ => false);
            store.ApplyPull(
                "sub_case",
                null,
                new PrStep(new PrCursor(true, false, "open", false, "sha", [1], [], []), [], false, null),
                DateTimeOffset.UtcNow,
                [new StoredEvent
                {
                    Id = "evt_case",
                    SessionId = "Ses_Case",
                    SubscriptionId = "sub_case",
                    Kind = "pr_comment",
                    Summary = "case",
                    PayloadJson = "{}",
                    CreatedAt = DateTimeOffset.UtcNow
                }]);

            Assert.Equal(store.EventsPath("Ses_Case"), store.EventsPath("ses_case"));
            Assert.True(store.HasActive("ses_case", DateTimeOffset.UtcNow));
            Assert.Equal("evt_case", Assert.Single(store.ReadEvents("ses_case", false, 10)).Id);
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
        PrivateDirectory(path);
        return path;
    }

    private static void PrivateDirectory(string path)
    {
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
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

public sealed class StateStoreTests
{
    [Fact]
    public void ExpiredSubscriptionIsNotReused()
    {
        var root = Temp();
        try
        {
            var store = new StateStore(root);
            store.AddOrGet(new StoredSubscription
            {
                Id = "sub_old",
                SessionId = "ses_exp",
                Kind = "ci",
                Repo = "acme/widget",
                Branch = "main",
                Status = "active",
                ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1),
                CreatedAt = DateTimeOffset.UtcNow,
                PollIntervalSeconds = 20
            }, _ => false);
            var again = store.AddOrGet(new StoredSubscription
            {
                Id = "sub_new",
                SessionId = "ses_exp",
                Kind = "ci",
                Repo = "acme/widget",
                Branch = "main",
                Status = "active",
                CreatedAt = DateTimeOffset.UtcNow,
                PollIntervalSeconds = 20
            }, item => item.Repo == "acme/widget" && item.Branch == "main");

            Assert.Equal("sub_new", again.Id);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void JournalRecoveryPublishesMissingEventsOnce()
    {
        var root = Temp();
        try
        {
            var sessions = Path.Combine(root, "sessions");
            Directory.CreateDirectory(sessions);
            PrivateDirectory(sessions);
            File.WriteAllText(
                Path.Combine(sessions, "ses_journal.jsonl"),
                """{"id":"evt_old","sessionId":"ses_journal","subscriptionId":"sub_journal","kind":"ci_success","summary":"done","payloadJson":"{}","createdAt":"2026-12-07T00:00:00Z"}""" + "\n");
            File.WriteAllText(
                Path.Combine(root, "journal-1.json"),
                """
                {"state":{"version":1,"subscriptions":[{"id":"sub_journal","sessionId":"ses_journal","kind":"ci","repo":"acme/widget","branch":"master","status":"closed","closeReason":"default-branch","pollIntervalSeconds":20,"baselineCaptured":true}]},"events":[{"id":"evt_old","sessionId":"ses_journal","subscriptionId":"sub_journal","kind":"ci_success","summary":"done","payloadJson":"{}","createdAt":"2026-12-07T00:00:00Z"},{"id":"evt_new","sessionId":"ses_journal","subscriptionId":"sub_journal","kind":"ci_success","summary":"again","payloadJson":"{}","createdAt":"2026-12-07T00:00:01Z"}]}
                """);

            var store = new StateStore(root);
            var events = store.ReadEvents("ses_journal", false, 10);

            Assert.Equal("closed", store.Find("sub_journal")?.Status);
            Assert.Equal(["evt_old", "evt_new"], events.Select(item => item.Id).ToArray());
            Assert.Empty(Directory.EnumerateFiles(root, "journal-*.json"));

            var again = new StateStore(root);
            Assert.Equal(2, again.ReadEvents("ses_journal", false, 10).Count);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void TornEventTailDoesNotBlockRecoveryOrUnsubscribe()
    {
        var root = Temp();
        try
        {
            var sessions = Path.Combine(root, "sessions");
            Directory.CreateDirectory(sessions);
            PrivateDirectory(sessions);
            File.WriteAllText(
                Path.Combine(sessions, "ses_journal.jsonl"),
                """{"id":"evt_old","sessionId":"ses_journal","subscriptionId":"sub_journal","kind":"ci_success","summary":"done","payloadJson":"{}","createdAt":"2026-12-07T00:00:00Z"}"""
                + "\n{\"id\":\"evt_torn\"");
            File.WriteAllText(
                Path.Combine(sessions, "ses_other.jsonl"),
                """{"id":"evt_keep","sessionId":"ses_other","subscriptionId":"sub_other","kind":"pr_comment","summary":"keep","payloadJson":"{}","createdAt":"2026-12-07T00:00:00Z"}"""
                + "\n{not-json}\n");
            File.WriteAllText(
                Path.Combine(root, "journal-1.json"),
                """
                {"state":{"version":1,"subscriptions":[{"id":"sub_journal","sessionId":"ses_journal","kind":"ci","repo":"acme/widget","branch":"master","status":"closed","closeReason":"default-branch","pollIntervalSeconds":20,"baselineCaptured":true},{"id":"sub_other","sessionId":"ses_other","kind":"pr","repo":"acme/widget","pullNumber":4,"status":"active","pollIntervalSeconds":20}]},"events":[{"id":"evt_new","sessionId":"ses_journal","subscriptionId":"sub_journal","kind":"ci_success","summary":"again","payloadJson":"{}","createdAt":"2026-12-07T00:00:01Z"}]}
                """);

            var store = new StateStore(root);

            Assert.Equal(["evt_old", "evt_new"], store.ReadEvents("ses_journal", false, 10).Select(item => item.Id).ToArray());
            Assert.Equal("evt_keep", Assert.Single(store.ReadEvents("ses_other", false, 10)).Id);
            Assert.True(store.Close("sub_other", "unsubscribed"));
            Assert.Equal("closed", store.Find("sub_other")?.Status);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ExpiredResultIsDiscarded()
    {
        var root = Temp();
        try
        {
            var store = new StateStore(root);
            store.AddOrGet(new StoredSubscription
            {
                Id = "sub_late",
                SessionId = "ses_late",
                Kind = "pr",
                Repo = "acme/widget",
                PullNumber = 3,
                Status = "active",
                ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1),
                CreatedAt = DateTimeOffset.UtcNow,
                PollIntervalSeconds = 20
            }, _ => false);
            store.ApplyPull(
                "sub_late",
                null,
                new PrStep(new PrCursor(true, false, "open", false, "sha", [9], [], []), [new PendingEvent("pr_comment", "late", "{}")], false, null),
                DateTimeOffset.UtcNow,
                [new StoredEvent
                {
                    Id = "evt_late",
                    SessionId = "ses_late",
                    SubscriptionId = "sub_late",
                    Kind = "pr_comment",
                    Summary = "late",
                    PayloadJson = "{}",
                    CreatedAt = DateTimeOffset.UtcNow
                }]);

            Assert.Equal("expired", store.Find("sub_late")?.CloseReason);
            Assert.Empty(store.ReadEvents("ses_late", false, 10));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void AcknowledgeIdsConsumesOnlyThoseEvents()
    {
        var root = Temp();
        try
        {
            var store = new StateStore(root);
            store.AddOrGet(new StoredSubscription
            {
                Id = "sub_ack",
                SessionId = "ses_ack",
                Kind = "pr",
                Repo = "acme/widget",
                PullNumber = 3,
                Status = "active",
                CreatedAt = DateTimeOffset.UtcNow,
                PollIntervalSeconds = 20
            }, _ => false);
            store.ApplyPull(
                "sub_ack",
                null,
                new PrStep(new PrCursor(true, false, "open", false, "sha", [1, 2], [], []), [], false, null),
                DateTimeOffset.UtcNow,
                [
                    Event("evt_a"),
                    Event("evt_b")
                ]);

            var first = store.ReadEvents("ses_ack", false, 1);
            var second = store.ReadEvents("ses_ack", false, 10, [first[0].Id]);

            Assert.Equal("evt_a", Assert.Single(first).Id);
            Assert.Equal("evt_b", Assert.Single(second).Id);
            Assert.Empty(store.ReadEvents("ses_ack", false, 10, ["evt_b"]));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static StoredEvent Event(string id) => new()
    {
        Id = id,
        SessionId = "ses_ack",
        SubscriptionId = "sub_ack",
        Kind = "pr_comment",
        Summary = id,
        PayloadJson = "{}",
        CreatedAt = DateTimeOffset.UtcNow
    };

    private static string Temp()
    {
        var path = Path.Combine(Path.GetTempPath(), "ghsub-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        PrivateDirectory(path);
        return path;
    }

    private static void PrivateDirectory(string path)
    {
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Fact]
    public void ExistingSharedDirectoryIsLeftUnchanged()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            return;
        }

        var root = Path.Combine(Path.GetTempPath(), "ghsub-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var shared = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
            | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;
        File.SetUnixFileMode(root, shared);
        try
        {
            Assert.Throws<InvalidOperationException>(() => new StateStore(root));
            Assert.Equal(shared, File.GetUnixFileMode(root));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}

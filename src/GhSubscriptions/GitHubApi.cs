using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace GhSubscriptions;

public sealed class GitHubRequestException : Exception
{
    public GitHubRequestException(int status, string message)
        : base(message)
    {
        Status = status;
    }

    public int Status { get; }
}

public sealed class GitHubNotFoundException : Exception
{
    public GitHubNotFoundException(string url)
        : base($"GitHub resource was not found: {url}")
    {
    }
}

public sealed class GitHubRateLimitException : Exception
{
    public GitHubRateLimitException(DateTimeOffset retryAt, string message)
        : base(message)
    {
        RetryAt = retryAt;
    }

    public DateTimeOffset RetryAt { get; }
}

public interface IGitHubApi
{
    Task<PullFetch> GetPullAsync(string repo, int number, CancellationToken cancellationToken);

    Task<CiFetch> GetCiAsync(string repo, string branch, CancellationToken cancellationToken);
}

public sealed class ConditionalGet
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);
    private readonly HttpClient _http;
    private readonly TokenProvider? _tokens;
    private readonly Dictionary<string, (string Etag, string Body, string? NextUrl, string? LastUrl)> _cache = new(StringComparer.Ordinal);

    public ConditionalGet(HttpClient http, TokenProvider? tokens = null)
    {
        _http = http;
        _tokens = tokens;
    }

    public async Task<ConditionalBody> GetAsync(string url, CancellationToken cancellationToken)
    {
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.ParseAdd("ghsub/0.1");
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            request.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");
            if (_tokens is not null)
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _tokens.GetToken(refresh: false));
            }

            if (_cache.TryGetValue(url, out var cached))
            {
                request.Headers.TryAddWithoutValidation("If-None-Match", cached.Etag);
            }

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(RequestTimeout);
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (response.StatusCode == HttpStatusCode.Unauthorized && attempt == 1 && _tokens is not null)
            {
                _tokens.Invalidate();
                continue;
            }

            var nextUrl = LinkUrl(response, "next");
            var lastUrl = LinkUrl(response, "last");
            if (response.StatusCode == HttpStatusCode.NotModified)
            {
                if (!_cache.TryGetValue(url, out cached))
                {
                    throw new GitHubRequestException(304, "GitHub returned 304 without a cached body.");
                }

                return new ConditionalBody(true, cached.Body, nextUrl ?? cached.NextUrl, lastUrl ?? cached.LastUrl);
            }

            var body = await response.Content.ReadAsStringAsync(deadline.Token);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                throw new GitHubNotFoundException(url);
            }

            if ((int)response.StatusCode is 403 or 429 && body.Contains("rate limit", StringComparison.OrdinalIgnoreCase))
            {
                throw new GitHubRateLimitException(RetryAt(response), "GitHub rate limit reached.");
            }

            if (!response.IsSuccessStatusCode)
            {
                throw new GitHubRequestException((int)response.StatusCode, Rules.OneLine(body, 300));
            }

            var etag = response.Headers.ETag?.Tag;
            if (!string.IsNullOrEmpty(etag))
            {
                _cache[url] = (etag, body, nextUrl, lastUrl);
            }

            return new ConditionalBody(false, body, nextUrl, lastUrl);
        }

        throw new GitHubRequestException(401, "GitHub rejected the token.");
    }

    private static DateTimeOffset RetryAt(HttpResponseMessage response)
    {
        if (response.Headers.TryGetValues("Retry-After", out var retry)
            && int.TryParse(retry.FirstOrDefault(), out var seconds))
        {
            return DateTimeOffset.UtcNow.AddSeconds(Math.Clamp(seconds, 1, 3600));
        }

        if (response.Headers.TryGetValues("X-RateLimit-Reset", out var reset)
            && long.TryParse(reset.FirstOrDefault(), out var unix))
        {
            return DateTimeOffset.FromUnixTimeSeconds(unix);
        }

        return DateTimeOffset.UtcNow.AddMinutes(1);
    }

    private static string? LinkUrl(HttpResponseMessage response, string rel)
    {
        if (!response.Headers.TryGetValues("Link", out var values))
        {
            return null;
        }

        foreach (var value in values)
        {
            foreach (var part in value.Split(','))
            {
                var pieces = part.Split(';');
                if (pieces.Length < 2)
                {
                    continue;
                }

                var matched = false;
                for (var index = 1; index < pieces.Length; index++)
                {
                    var parameter = pieces[index].Trim();
                    if (parameter.Equals("rel=\"" + rel + "\"", StringComparison.OrdinalIgnoreCase)
                        || parameter.Equals("rel=" + rel, StringComparison.OrdinalIgnoreCase))
                    {
                        matched = true;
                        break;
                    }
                }

                if (!matched)
                {
                    continue;
                }

                var url = pieces[0].Trim();
                if (url.Length >= 2 && url[0] == '<' && url[^1] == '>')
                {
                    url = url[1..^1];
                }

                if (Uri.TryCreate(url, UriKind.Absolute, out var uri)
                    && uri.Scheme == Uri.UriSchemeHttps
                    && uri.Host.Equals("api.github.com", StringComparison.OrdinalIgnoreCase))
                {
                    return uri.AbsoluteUri;
                }
            }
        }

        return null;
    }
}

public sealed class GitHubApi : IGitHubApi
{
    private const int MaxListPages = 5;
    private static readonly TimeSpan PullBudget = TimeSpan.FromSeconds(30);
    private readonly ConditionalGet _get;

    public GitHubApi(HttpClient http, TokenProvider? tokens = null)
        : this(new ConditionalGet(http, tokens))
    {
    }

    public GitHubApi(ConditionalGet get) => _get = get;

    public async Task<PullFetch> GetPullAsync(string repo, int number, CancellationToken cancellationToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(PullBudget);
        var token = budget.Token;
        var root = RepoRoot(repo);
        var pull = await _get.GetAsync($"{root}/pulls/{number.ToString(CultureInfo.InvariantCulture)}", token);
        var comments = await GetPagesAsync($"{root}/issues/{number.ToString(CultureInfo.InvariantCulture)}/comments?per_page=100&sort=created&direction=desc", token, cancellationToken);
        var reviews = await GetReviewPagesAsync($"{root}/pulls/{number.ToString(CultureInfo.InvariantCulture)}/reviews?per_page=100", token, cancellationToken);
        var reviewComments = await _get.GetAsync($"{root}/pulls/{number.ToString(CultureInfo.InvariantCulture)}/comments?per_page=100&sort=created&direction=desc", token);
        var parsed = Require(pull.Body, AppJsonContext.Default.GhPull);
        var observation = new PrObservation(
            parsed.State ?? "open",
            parsed.Merged,
            parsed.Head?.Sha ?? "",
            parsed.Title ?? "",
            parsed.HtmlUrl ?? "",
            Map(Require(comments.Body, AppJsonContext.Default.ListGhComment)),
            Map(Require(reviews.Body, AppJsonContext.Default.ListGhReview)),
            Map(Require(reviewComments.Body, AppJsonContext.Default.ListGhReviewComment)));
        var changed = !pull.NotModified || comments.Changed || reviews.Changed || !reviewComments.NotModified;
        return new PullFetch(observation, changed);
    }

    public async Task<CiFetch> GetCiAsync(string repo, string branch, CancellationToken cancellationToken)
    {
        var root = RepoRoot(repo);
        var repoBody = await _get.GetAsync(root, cancellationToken);
        var branchBody = await _get.GetAsync($"{root}/branches/{EncodeBranch(branch)}", cancellationToken);
        var parsedRepo = Require(repoBody.Body, AppJsonContext.Default.GhRepo);
        var parsedBranch = Require(branchBody.Body, AppJsonContext.Default.GhBranch);
        var sha = parsedBranch.Commit?.Sha ?? "";
        var checks = sha.Length == 0
            ? new ConditionalBody(false, """{"check_runs":[]}""")
            : await _get.GetAsync($"{root}/commits/{Uri.EscapeDataString(sha)}/check-runs?per_page=100", cancellationToken);
        var status = sha.Length == 0
            ? new ConditionalBody(false, """{"statuses":[]}""")
            : await _get.GetAsync($"{root}/commits/{Uri.EscapeDataString(sha)}/status", cancellationToken);
        var parsedChecks = Require(checks.Body, AppJsonContext.Default.GhCheckRuns);
        var checkRuns = parsedChecks.CheckRuns ?? [];
        var parsedStatus = Require(status.Body, AppJsonContext.Default.GhCommitStatus);
        var statuses = parsedStatus.Statuses ?? [];
        var combined = new List<CiCheck>(checkRuns.Count + statuses.Count + 1);
        foreach (var run in checkRuns)
        {
            combined.Add(CiMachine.FromConclusion(run.Name ?? "check", run.Status, run.Conclusion, run.HtmlUrl));
        }

        foreach (var item in statuses)
        {
            var state = item.State ?? "pending";
            var terminal = state is "success" or "failure" or "error";
            combined.Add(new CiCheck(item.Context ?? "status", terminal, state is "failure" or "error", item.TargetUrl));
        }

        ApplyStatusAggregate(combined, parsedStatus);
        if (CheckRunsAreTruncated(checks.NextUrl, parsedChecks.TotalCount, checkRuns.Count)
            && !combined.Any(check => check.Failed))
        {
            combined.Add(new CiCheck("check-runs", false, false, null));
        }

        var changed = !repoBody.NotModified || !branchBody.NotModified || !checks.NotModified || !status.NotModified;
        return new CiFetch(
            new CiObservation(sha, branch, parsedRepo.DefaultBranch ?? "", combined),
            changed);
    }

    private async Task<(string Body, bool Changed)> GetPagesAsync(string url, CancellationToken cancellationToken, CancellationToken callerToken)
    {
        var pages = new List<string>();
        var changed = false;
        string? next = url;
        while (next is not null && pages.Count < MaxListPages)
        {
            ConditionalBody page;
            try
            {
                page = await _get.GetAsync(next, cancellationToken);
            }
            catch (OperationCanceledException) when (!callerToken.IsCancellationRequested && pages.Count > 0)
            {
                break;
            }

            pages.Add(page.Body);
            changed |= !page.NotModified;
            next = page.NextUrl;
        }

        return (pages.Count == 1 ? pages[0] : CombineArrays(pages), changed);
    }

    private async Task<(string Body, bool Changed)> GetReviewPagesAsync(string url, CancellationToken cancellationToken, CancellationToken callerToken)
    {
        var first = await _get.GetAsync(url, cancellationToken);
        var lastPage = PageNumber(first.LastUrl);
        if (lastPage is null or <= 1)
        {
            return (first.Body, !first.NotModified);
        }

        if (lastPage <= MaxListPages)
        {
            if (first.NextUrl is null)
            {
                return (first.Body, !first.NotModified);
            }

            var rest = await GetPagesAsync(first.NextUrl, cancellationToken, callerToken);
            return (CombineArrays([first.Body, rest.Body]), !first.NotModified || rest.Changed);
        }

        var start = lastPage.Value - (MaxListPages - 1) + 1;
        var pages = new List<string>();
        var changed = false;
        for (var page = start; page <= lastPage.Value; page++)
        {
            ConditionalBody body;
            try
            {
                body = await _get.GetAsync(WithPage(first.LastUrl!, page), cancellationToken);
            }
            catch (OperationCanceledException) when (!callerToken.IsCancellationRequested && pages.Count > 0)
            {
                break;
            }

            pages.Add(body.Body);
            changed |= !body.NotModified;
        }

        if (pages.Count == 0)
        {
            return (first.Body, !first.NotModified);
        }

        return (pages.Count == 1 ? pages[0] : CombineArrays(pages), changed);
    }

    private static int? PageNumber(string? url)
    {
        if (string.IsNullOrEmpty(url))
        {
            return null;
        }

        var query = url.IndexOf('?');
        if (query < 0)
        {
            return null;
        }

        foreach (var part in url[(query + 1)..].Split('&'))
        {
            if (part.StartsWith("page=", StringComparison.Ordinal)
                && int.TryParse(part["page=".Length..], NumberStyles.None, CultureInfo.InvariantCulture, out var page)
                && page > 0)
            {
                return page;
            }
        }

        return null;
    }

    private static string WithPage(string url, int page)
    {
        var query = url.IndexOf('?');
        var pageText = "page=" + page.ToString(CultureInfo.InvariantCulture);
        if (query < 0)
        {
            return url + "?" + pageText;
        }

        var parts = url[(query + 1)..].Split('&');
        var replaced = false;
        for (var index = 0; index < parts.Length; index++)
        {
            if (parts[index].StartsWith("page=", StringComparison.Ordinal))
            {
                parts[index] = pageText;
                replaced = true;
            }
        }

        if (!replaced)
        {
            parts = [..parts, pageText];
        }

        return url[..(query + 1)] + string.Join('&', parts);
    }

    private static bool CheckRunsAreTruncated(string? nextUrl, int? totalCount, int returned) =>
        !string.IsNullOrEmpty(nextUrl) || (totalCount is int total && total > returned);

    private static void ApplyStatusAggregate(List<CiCheck> combined, GhCommitStatus status)
    {
        var listed = status.Statuses?.Count ?? 0;
        if (listed == 0 && (status.TotalCount ?? 0) == 0)
        {
            return;
        }

        switch (status.State)
        {
            case "failure":
            case "error":
                if (!combined.Any(check => check.Failed))
                {
                    combined.Add(new CiCheck("status", true, true, null));
                }

                break;
            case "success":
                break;
            default:
                if (combined.All(check => check.Terminal))
                {
                    combined.Add(new CiCheck("status", false, false, null));
                }

                break;
        }
    }

    private static string CombineArrays(IReadOnlyList<string> pages)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartArray();
            foreach (var page in pages)
            {
                using var document = JsonDocument.Parse(page);
                if (document.RootElement.ValueKind != JsonValueKind.Array)
                {
                    throw new GitHubRequestException(200, "Expected a JSON array.");
                }

                foreach (var item in document.RootElement.EnumerateArray())
                {
                    item.WriteTo(writer);
                }
            }

            writer.WriteEndArray();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static string RepoRoot(string repo)
    {
        var slash = repo.IndexOf('/');
        var owner = Uri.EscapeDataString(repo[..slash]);
        var name = Uri.EscapeDataString(repo[(slash + 1)..]);
        return $"https://api.github.com/repos/{owner}/{name}";
    }

    private static string EncodeBranch(string branch) =>
        string.Join('/', branch.Split('/').Select(Uri.EscapeDataString));

    private static T Require<T>(string json, JsonTypeInfo<T> info) =>
        JsonSerializer.Deserialize(json, info) ?? throw new GitHubRequestException(200, "Empty GitHub response.");

    private static IReadOnlyList<PrComment> Map(List<GhComment> comments) =>
        comments.Select(item => new PrComment(item.Id, item.User?.Login, item.HtmlUrl, item.Body)).ToArray();

    private static IReadOnlyList<PrReview> Map(List<GhReview> reviews) =>
        reviews.Select(item => new PrReview(item.Id, item.User?.Login, item.HtmlUrl, item.State, item.Body)).ToArray();

    private static IReadOnlyList<PrReviewComment> Map(List<GhReviewComment> comments) =>
        comments.Select(item => new PrReviewComment(item.Id, item.User?.Login, item.HtmlUrl, item.Body, item.Path, item.Line)).ToArray();
}

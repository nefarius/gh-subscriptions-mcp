using System.Text.Json.Serialization;

namespace GhSubscriptions;

public sealed class GhRepo
{
    [JsonPropertyName("default_branch")]
    public string? DefaultBranch { get; set; }
}

public sealed class GhCommitRef
{
    [JsonPropertyName("sha")]
    public string? Sha { get; set; }
}

public sealed class GhBranch
{
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("commit")]
    public GhCommitRef? Commit { get; set; }
}

public sealed class GhHead
{
    [JsonPropertyName("sha")]
    public string? Sha { get; set; }

    [JsonPropertyName("ref")]
    public string? Ref { get; set; }
}

public sealed class GhUser
{
    [JsonPropertyName("login")]
    public string? Login { get; set; }
}

public sealed class GhPull
{
    [JsonPropertyName("state")]
    public string? State { get; set; }

    [JsonPropertyName("merged")]
    public bool Merged { get; set; }

    [JsonPropertyName("title")]
    public string? Title { get; set; }

    [JsonPropertyName("html_url")]
    public string? HtmlUrl { get; set; }

    [JsonPropertyName("head")]
    public GhHead? Head { get; set; }
}

public sealed class GhComment
{
    [JsonPropertyName("id")]
    public long Id { get; set; }

    [JsonPropertyName("body")]
    public string? Body { get; set; }

    [JsonPropertyName("html_url")]
    public string? HtmlUrl { get; set; }

    [JsonPropertyName("user")]
    public GhUser? User { get; set; }
}

public sealed class GhReview
{
    [JsonPropertyName("id")]
    public long Id { get; set; }

    [JsonPropertyName("body")]
    public string? Body { get; set; }

    [JsonPropertyName("state")]
    public string? State { get; set; }

    [JsonPropertyName("html_url")]
    public string? HtmlUrl { get; set; }

    [JsonPropertyName("user")]
    public GhUser? User { get; set; }
}

public sealed class GhReviewComment
{
    [JsonPropertyName("id")]
    public long Id { get; set; }

    [JsonPropertyName("body")]
    public string? Body { get; set; }

    [JsonPropertyName("html_url")]
    public string? HtmlUrl { get; set; }

    [JsonPropertyName("path")]
    public string? Path { get; set; }

    [JsonPropertyName("line")]
    public int? Line { get; set; }

    [JsonPropertyName("user")]
    public GhUser? User { get; set; }
}

public sealed class GhCheckRun
{
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("status")]
    public string? Status { get; set; }

    [JsonPropertyName("conclusion")]
    public string? Conclusion { get; set; }

    [JsonPropertyName("html_url")]
    public string? HtmlUrl { get; set; }
}

public sealed class GhCheckRuns
{
    [JsonPropertyName("total_count")]
    public int? TotalCount { get; set; }

    [JsonPropertyName("check_runs")]
    public List<GhCheckRun>? CheckRuns { get; set; }
}

public sealed class GhStatusItem
{
    [JsonPropertyName("context")]
    public string? Context { get; set; }

    [JsonPropertyName("state")]
    public string? State { get; set; }

    [JsonPropertyName("target_url")]
    public string? TargetUrl { get; set; }
}

public sealed class GhCommitStatus
{
    [JsonPropertyName("state")]
    public string? State { get; set; }

    [JsonPropertyName("total_count")]
    public int? TotalCount { get; set; }

    [JsonPropertyName("statuses")]
    public List<GhStatusItem>? Statuses { get; set; }
}

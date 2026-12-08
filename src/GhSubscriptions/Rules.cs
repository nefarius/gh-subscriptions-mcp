using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace GhSubscriptions;

public static class Ids
{
    public static string New(string prefix)
    {
        Span<byte> bytes = stackalloc byte[8];
        RandomNumberGenerator.Fill(bytes);
        return prefix + Convert.ToHexString(bytes).ToLowerInvariant();
    }
}

public static class Rules
{
    public static bool IsRepo(string repo)
    {
        var parts = repo.Split('/');
        return parts.Length == 2 && IsName(parts[0]) && IsName(parts[1]);
    }

    public static bool IsBranch(string branch)
    {
        if (branch.Length is 0 or > 255)
        {
            return false;
        }

        if (branch.Contains('\\')
            || branch.Contains("..", StringComparison.Ordinal)
            || branch.StartsWith('/')
            || branch.EndsWith('/')
            || branch.Contains(' '))
        {
            return false;
        }

        foreach (var ch in branch)
        {
            if (ch is '?' or '#' or ':' or '\0')
            {
                return false;
            }
        }

        return true;
    }

    public static bool IsSession(string id)
    {
        if (id.Length is < 3 or > 64)
        {
            return false;
        }

        foreach (var ch in id)
        {
            if (!char.IsAsciiLetterOrDigit(ch) && ch is not '_' and not '-')
            {
                return false;
            }
        }

        return true;
    }

    public static string CanonicalSession(string id) => id.ToLowerInvariant();

    public static bool SameSession(string left, string right) =>
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    public static bool TryParsePullUrl(string url, out string repo, out int number)
    {
        repo = "";
        number = 0;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return false;
        }

        if (!uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var parts = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 4 || !parts[2].Equals("pull", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!int.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out number) || number <= 0)
        {
            return false;
        }

        repo = parts[0] + "/" + parts[1];
        return IsRepo(repo);
    }

    public static string OneLine(string? text, int max)
    {
        if (string.IsNullOrWhiteSpace(text) || max <= 0)
        {
            return "";
        }

        var builder = new StringBuilder(Math.Min(text.Length, max));
        foreach (var ch in text)
        {
            if (builder.Length >= max)
            {
                break;
            }

            if (ch is '\r' or '\n' or '\t')
            {
                if (builder.Length > 0 && builder[^1] != ' ')
                {
                    builder.Append(' ');
                }
            }
            else
            {
                builder.Append(ch);
            }
        }

        return builder.ToString().Trim();
    }

    public static string Quote(string value)
    {
        if (value.IndexOfAny([' ', '"']) < 0)
        {
            return value;
        }

        return "\"" + value.Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";
    }

    public static string ShellQuote(string value) =>
        "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    // PowerShell ends a single-quoted string at U+0027 and also at the typographic single quotes U+2018 to U+201B.
    // Doubling any of them keeps it as data.
    public static string PowerShellQuote(string value)
    {
        var builder = new StringBuilder(value.Length + 2);
        builder.Append('\'');
        foreach (var ch in value)
        {
            builder.Append(ch);
            if (ch is '\'' or '\u2018' or '\u2019' or '\u201A' or '\u201B')
            {
                builder.Append(ch);
            }
        }

        return builder.Append('\'').ToString();
    }

    public static int DefaultPollSeconds()
    {
        var raw = Environment.GetEnvironmentVariable("GHSUB_POLL_SECONDS");
        if (int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
            && seconds is >= 5 and <= 3600)
        {
            return seconds;
        }

        return 20;
    }

    public static int ClampPollSeconds(int? requested)
    {
        var seconds = requested ?? DefaultPollSeconds();
        if (seconds is < 5 or > 3600)
        {
            throw new ArgumentException("pollIntervalSeconds must be between 5 and 3600.");
        }

        return seconds;
    }

    private static bool IsName(string value)
    {
        if (value.Length is 0 or > 100 || value is "." or "..")
        {
            return false;
        }

        foreach (var ch in value)
        {
            if (!char.IsAsciiLetterOrDigit(ch) && ch is not '.' and not '-' and not '_')
            {
                return false;
            }
        }

        return true;
    }
}

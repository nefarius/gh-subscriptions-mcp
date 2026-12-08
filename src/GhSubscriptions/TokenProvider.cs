using System.Diagnostics;

namespace GhSubscriptions;

public sealed class TokenProvider
{
    private string? _cached;
    private string? _source;

    public string? Source => _source;

    public void Invalidate() => _cached = null;

    public bool TryResolve(out string? source, out string? error)
    {
        try
        {
            GetToken(refresh: false);
            source = _source;
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            source = null;
            error = ex.Message;
            return false;
        }
    }

    public string GetToken(bool refresh)
    {
        if (!refresh && _cached is not null)
        {
            return _cached;
        }

        var github = Environment.GetEnvironmentVariable("GITHUB_TOKEN");
        if (!string.IsNullOrWhiteSpace(github))
        {
            _cached = github.Trim();
            _source = "GITHUB_TOKEN";
            return _cached;
        }

        var gh = Environment.GetEnvironmentVariable("GH_TOKEN");
        if (!string.IsNullOrWhiteSpace(gh))
        {
            _cached = gh.Trim();
            _source = "GH_TOKEN";
            return _cached;
        }

        _cached = ReadGhAuthToken();
        _source = "gh auth token";
        return _cached;
    }

    private static string ReadGhAuthToken()
    {
        using var process = new Process();
        process.StartInfo = new ProcessStartInfo
        {
            FileName = "gh",
            Arguments = "auth token",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };

        try
        {
            if (!process.Start())
            {
                throw new InvalidOperationException("Could not start gh.");
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            throw new InvalidOperationException("No GitHub token. Set GITHUB_TOKEN or GH_TOKEN, or install and log in with gh.", ex);
        }

        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(10000))
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (Exception)
            {
                // The process is already gone.
            }

            throw new InvalidOperationException("gh auth token timed out.");
        }

        var token = stdout.GetAwaiter().GetResult().Trim();
        if (process.ExitCode != 0 || token.Length == 0)
        {
            var detail = stderr.GetAwaiter().GetResult().Trim();
            var suffix = detail.Length == 0 ? "" : " " + detail;
            throw new InvalidOperationException("No GitHub token. Set GITHUB_TOKEN or GH_TOKEN, or run gh auth login." + suffix);
        }

        return token;
    }
}

namespace GhSubscriptions;

public static class WatchCommand
{
    public static string Format(string sessionId, string stateRoot)
    {
        var path = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(path))
        {
            path = OperatingSystem.IsWindows() ? "ghsub.exe" : "ghsub";
        }

        var session = Rules.CanonicalSession(sessionId);
        if (OperatingSystem.IsWindows())
        {
            return "& " + Rules.PowerShellQuote(path) + " watch --session " + session + " --state " + Rules.PowerShellQuote(stateRoot);
        }

        return Rules.ShellQuote(path) + " watch --session " + session + " --state " + Rules.ShellQuote(stateRoot);
    }
}

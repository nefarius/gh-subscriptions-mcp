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

        return Rules.Quote(path) + " watch --session " + Rules.CanonicalSession(sessionId) + " --state " + Rules.ShellQuote(stateRoot);
    }
}

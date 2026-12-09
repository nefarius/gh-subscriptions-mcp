namespace GhSubscriptions.Tests;

internal static class TestDirectories
{
    public static string CreatePrivateTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "ghsub-" + Guid.NewGuid().ToString("N"));
        CreatePrivateDirectory(path);
        return path;
    }

    public static void CreatePrivateDirectory(string path)
    {
        Directory.CreateDirectory(path);
        MakePrivate(path);
    }

    public static void MakePrivate(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            ProtectWindowsDirectory(path);
            return;
        }

        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void ProtectWindowsDirectory(string path)
    {
        var user = System.Security.Principal.WindowsIdentity.GetCurrent().User
            ?? throw new InvalidOperationException("Cannot determine the current Windows user.");
        var system = new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.LocalSystemSid, null);
        var inherit = System.Security.AccessControl.InheritanceFlags.ContainerInherit | System.Security.AccessControl.InheritanceFlags.ObjectInherit;
        var security = new System.Security.AccessControl.DirectorySecurity();
        security.SetAccessRuleProtection(true, false);
        foreach (var identity in new[] { user, system })
        {
            security.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
                identity,
                System.Security.AccessControl.FileSystemRights.FullControl,
                inherit,
                System.Security.AccessControl.PropagationFlags.None,
                System.Security.AccessControl.AccessControlType.Allow));
        }

        new DirectoryInfo(path).SetAccessControl(security);
    }
}

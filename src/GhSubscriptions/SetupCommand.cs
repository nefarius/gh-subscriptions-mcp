using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace GhSubscriptions;

public static class SetupCommand
{
    public const string ServerName = "gh-subscriptions";

    public static int Run(string[] args, TextWriter output, TextWriter error)
    {
        string? configPath = null;
        string? skillDir = null;
        var dryRun = false;
        for (var index = 1; index < args.Length; index++)
        {
            switch (args[index])
            {
                case "--mcp-config" when index + 1 < args.Length:
                    configPath = Path.GetFullPath(args[++index]);
                    break;
                case "--skill-dir" when index + 1 < args.Length:
                    skillDir = Path.GetFullPath(args[++index]);
                    break;
                case "--dry-run":
                    dryRun = true;
                    break;
                default:
                    error.WriteLine("ghsub setup [--mcp-config <file>] [--skill-dir <dir>] [--dry-run]");
                    return 64;
            }
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        configPath ??= Path.Combine(home, ".cursor", "mcp.json");
        skillDir ??= Path.Combine(home, ".cursor", "skills", "github-subscriptions");
        var binary = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(binary))
        {
            error.WriteLine("Cannot determine the path of this executable.");
            return 1;
        }

        return Apply(binary, configPath, skillDir, dryRun, output, error);
    }

    public static int Apply(string binary, string configPath, string skillDir, bool dryRun, TextWriter output, TextWriter error)
    {
        var skill = ReadSkill();
        if (skill is null)
        {
            error.WriteLine("This build does not contain the agent skill.");
            return 1;
        }

        JsonObject root;
        string? original = null;
        if (File.Exists(configPath))
        {
            original = File.ReadAllText(configPath);
            try
            {
                root = JsonNode.Parse(original, documentOptions: new JsonDocumentOptions
                {
                    CommentHandling = JsonCommentHandling.Skip,
                    AllowTrailingCommas = true
                }) as JsonObject
                    ?? throw new JsonException("The top level is not an object.");
            }
            catch (JsonException ex)
            {
                // Leave a file we cannot read exactly as it is. It may hold credentials.
                error.WriteLine("Not changing " + configPath + ": " + ex.Message);
                return 1;
            }
        }
        else
        {
            root = new JsonObject();
        }

        if (root["mcpServers"] is not JsonObject servers)
        {
            if (root["mcpServers"] is not null)
            {
                error.WriteLine("Not changing " + configPath + ": mcpServers is not an object.");
                return 1;
            }

            servers = new JsonObject();
            root["mcpServers"] = servers;
        }

        var configured = IsConfigured(servers[ServerName], binary);
        if (!configured)
        {
            // Keep the rest of an existing entry, such as its env block and options. Only the launch changes.
            var existing = servers[ServerName] as JsonObject;
            var entry = existing ?? new JsonObject();
            var arguments = new JsonArray();
            arguments.Add((JsonNode?)JsonValue.Create("mcp"));
            entry["command"] = JsonValue.Create(binary);
            entry["args"] = arguments;
            if (existing is null)
            {
                servers[ServerName] = entry;
            }
        }

        var skillPath = Path.Combine(skillDir, "SKILL.md");
        var skillCurrent = File.Exists(skillPath) && File.ReadAllText(skillPath) == skill;
        if (dryRun)
        {
            output.WriteLine((configured ? "MCP server already registered in " : "Would register the MCP server in ") + configPath);
            output.WriteLine((skillCurrent ? "Skill already installed in " : "Would install the skill in ") + skillDir);
            return 0;
        }

        if (!configured)
        {
            try
            {
                WriteConfig(configPath, root, original);
            }
            catch (IOException ex)
            {
                error.WriteLine(ex.Message);
                return 1;
            }

            output.WriteLine("Registered the MCP server in " + configPath);
        }
        else
        {
            output.WriteLine("MCP server already registered in " + configPath);
        }

        if (!skillCurrent)
        {
            Directory.CreateDirectory(skillDir);
            File.WriteAllText(skillPath, skill, new UTF8Encoding(false));
            output.WriteLine("Installed the skill in " + skillDir);
        }
        else
        {
            output.WriteLine("Skill already installed in " + skillDir);
        }

        output.WriteLine("Reload MCP servers, then run: " + binary + " doctor");
        return 0;
    }

    private static bool IsConfigured(JsonNode? entry, string binary)
    {
        if (entry is not JsonObject item
            || item["command"] is not JsonValue command
            || !command.TryGetValue<string>(out var value)
            || !string.Equals(value, binary, StringComparison.Ordinal)
            || item["args"] is not JsonArray args
            || args.Count != 1
            || args[0] is not JsonValue first
            || !first.TryGetValue<string>(out var arg))
        {
            return false;
        }

        return arg == "mcp";
    }

    private static void WriteConfig(string path, JsonObject root, string? original)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
        {
            root.WriteTo(writer);
        }

        var text = Encoding.UTF8.GetString(stream.ToArray()) + "\n";
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        using (var file = CreatePrivateTemporary(temporary, path))
        using (var writerOut = new StreamWriter(file, new UTF8Encoding(false)))
        {
            writerOut.Write(text);
        }

        try
        {
            // Another program may have edited the file since it was read. Do not replace it with stale contents.
            var current = File.Exists(path) ? File.ReadAllText(path) : null;
            if (!string.Equals(current, original, StringComparison.Ordinal))
            {
                throw new IOException(path + " changed while ghsub setup was running. Nothing was replaced; run setup again.");
            }

            if (File.Exists(path))
            {
                File.Copy(path, path + ".ghsub.bak", overwrite: true);
            }

            File.Move(temporary, path, overwrite: true);
        }
        catch
        {
            File.Delete(temporary);
            throw;
        }
    }

    // The file can hold credentials, so it is created with its final access from the start and never widened later.
    private static FileStream CreatePrivateTemporary(string temporary, string path)
    {
        if (OperatingSystem.IsWindows())
        {
            return CreateWindowsTemporary(temporary, path);
        }

        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            options.UnixCreateMode = File.Exists(path)
                ? File.GetUnixFileMode(path)
                : UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        return new FileStream(temporary, options);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static FileStream CreateWindowsTemporary(string temporary, string path)
    {
        System.Security.AccessControl.FileSecurity security;
        if (File.Exists(path))
        {
            // Carry the original's access rules, including whether it blocks inheritance.
            security = new FileInfo(path).GetAccessControl(System.Security.AccessControl.AccessControlSections.Access);
        }
        else
        {
            var user = System.Security.Principal.WindowsIdentity.GetCurrent().User
                ?? throw new InvalidOperationException("Cannot determine the current Windows user.");
            var system = new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.LocalSystemSid, null);
            security = new System.Security.AccessControl.FileSecurity();
            security.SetAccessRuleProtection(true, false);
            foreach (var identity in new[] { user, system })
            {
                security.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
                    identity,
                    System.Security.AccessControl.FileSystemRights.FullControl,
                    System.Security.AccessControl.AccessControlType.Allow));
            }
        }

        return new FileInfo(temporary).Create(
            FileMode.CreateNew,
            System.Security.AccessControl.FileSystemRights.WriteData | System.Security.AccessControl.FileSystemRights.AppendData,
            FileShare.None,
            4096,
            FileOptions.None,
            security);
    }

    private static string? ReadSkill()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("SKILL.md");
        if (stream is null)
        {
            return null;
        }

        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }
}

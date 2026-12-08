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
        if (File.Exists(configPath))
        {
            try
            {
                root = JsonNode.Parse(File.ReadAllText(configPath), documentOptions: new JsonDocumentOptions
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
            WriteConfig(configPath, root);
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

    private static void WriteConfig(string path, JsonObject root)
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
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            // The file can hold credentials: it is created with its final mode, never wider and never chmodded later.
            options.UnixCreateMode = File.Exists(path)
                ? File.GetUnixFileMode(path)
                : UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        using (var file = new FileStream(temporary, options))
        using (var writerOut = new StreamWriter(file, new UTF8Encoding(false)))
        {
            writerOut.Write(text);
        }

        if (File.Exists(path))
        {
            File.Copy(path, path + ".ghsub.bak", overwrite: true);
        }

        File.Move(temporary, path, overwrite: true);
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

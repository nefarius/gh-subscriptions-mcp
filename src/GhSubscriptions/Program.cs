using System.Globalization;
using System.Text.Json;

namespace GhSubscriptions;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        try
        {
            return await RunAsync(args);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    private static async Task<int> RunAsync(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            return Usage(error: args.Length == 0);
        }

        return args[0] switch
        {
            "mcp" => args.Length == 1 ? await RunMcpAsync() : Usage(error: true),
            "watch" => await RunWatchAsync(args),
            "status" => args.Length == 1 ? Status() : Usage(error: true),
            "doctor" => args.Length == 1 ? Doctor() : Usage(error: true),
            "setup" => SetupCommand.Run(args, Console.Out, Console.Error),
            _ => Usage(error: true)
        };
    }

    private static async Task<int> RunMcpAsync()
    {
        var store = new StateStore(StatePaths.Resolve());
        var poller = new Poller(store, new GitHubApi(new HttpClient(), new TokenProvider()));
        using var cancellation = new CancellationTokenSource();
        Console.CancelKeyPress += (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            cancellation.Cancel();
        };
        var loop = Task.Run(() => poller.LoopAsync(cancellation.Token), cancellation.Token);
        var code = await RunTransportAsync(new AppHost(store, poller), cancellation.Token);
        cancellation.Cancel();
        try
        {
            await loop;
        }
        catch (OperationCanceledException)
        {
            // The poll loop stops when stdin closes.
        }

        return code;
    }

    private static async Task<int> RunTransportAsync(IMcpHost host, CancellationToken cancellationToken)
    {
        var reader = new McpFrameReader();
        var input = Console.OpenStandardInput();
        var output = Console.OpenStandardOutput();
        try
        {
            await foreach (var message in reader.ReadAllAsync(input, cancellationToken))
            {
                var response = await McpDispatcher.HandleAsync(message, host, cancellationToken);
                if (response is not null)
                {
                    McpFrameReader.Write(output, response, reader.Framing);
                }
            }
        }
        catch (OperationCanceledException)
        {
            return 0;
        }
        catch (InvalidDataException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }

        return 0;
    }

    private static async Task<int> RunWatchAsync(string[] args)
    {
        string? sessionId = null;
        string? stateRoot = null;
        string? codexThread = null;
        string? codexBin = null;
        var noCodexWake = false;
        for (var i = 1; i < args.Length; i++)
        {
            if (args[i] == "--no-codex-wake")
            {
                noCodexWake = true;
                continue;
            }

            if (args[i] == "--codex-thread" && i + 1 < args.Length)
            {
                codexThread = args[++i];
                continue;
            }

            if (args[i] == "--codex-bin" && i + 1 < args.Length)
            {
                codexBin = args[++i];
                continue;
            }

            if (args[i] is "-h" or "--help")
            {
                return Usage(error: false);
            }

            if (args[i] == "--session" && i + 1 < args.Length)
            {
                sessionId = args[++i];
                continue;
            }

            if (args[i].StartsWith("--session=", StringComparison.Ordinal))
            {
                sessionId = args[i]["--session=".Length..];
                continue;
            }

            if (args[i] == "--state" && i + 1 < args.Length)
            {
                stateRoot = args[++i];
                continue;
            }

            if (args[i].StartsWith("--state=", StringComparison.Ordinal))
            {
                stateRoot = args[i]["--state=".Length..];
                continue;
            }

            return Usage(error: true);
        }

        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return Usage(error: true);
        }

        IWakeupSink? wakeup = null;
        if (!noCodexWake)
        {
            var thread = string.IsNullOrWhiteSpace(codexThread)
                ? Environment.GetEnvironmentVariable(CodexWakeup.ThreadEnvironmentVariable)
                : codexThread;
            if (!string.IsNullOrWhiteSpace(thread) || !string.IsNullOrWhiteSpace(codexBin))
            {
                // Only the inherited environment activated it: stay a plain stdout watcher if setup is unusable.
                var explicitRequest = !string.IsNullOrWhiteSpace(codexThread) || !string.IsNullOrWhiteSpace(codexBin);
                var valid = CodexWakeup.IsValidThreadId(thread);
                if (!valid)
                {
                    Console.Error.WriteLine("ghsub: codex wake needs a valid thread id (--codex-thread or CODEX_THREAD_ID).");
                    if (explicitRequest)
                    {
                        return 1;
                    }
                }

                var binary = valid
                    ? CodexWakeup.ResolveBinary(
                        codexBin,
                        Environment.GetEnvironmentVariable(CodexWakeup.BinaryEnvironmentVariable),
                        Environment.GetEnvironmentVariable("PATH"))
                    : null;
                if (valid && binary is null)
                {
                    Console.Error.WriteLine("ghsub: cannot find the codex binary; pass --codex-bin, set GHSUB_CODEX_BIN, or use --no-codex-wake.");
                    if (explicitRequest)
                    {
                        return 1;
                    }
                }

                if (binary is not null)
                {
                    var candidate = new CodexWakeup(thread!, binary);
                    var problem = await candidate.VerifyAsync(CancellationToken.None);
                    if (problem is null)
                    {
                        wakeup = candidate;
                        Console.Error.WriteLine("ghsub: codex wake enabled for thread " + thread + " via " + binary);
                    }
                    else
                    {
                        Console.Error.WriteLine("ghsub: codex wake unavailable: " + problem + "; use --no-codex-wake or --codex-bin.");
                        if (explicitRequest)
                        {
                            return 1;
                        }
                    }
                }
            }
        }

        using var cancellation = new CancellationTokenSource();
        Console.CancelKeyPress += (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            cancellation.Cancel();
        };
        return await WatchRunner.RunAsync(
            string.IsNullOrWhiteSpace(stateRoot) ? StatePaths.Resolve() : Path.GetFullPath(stateRoot),
            sessionId,
            Console.Out,
            Console.Error,
            TimeSpan.FromSeconds(1),
            cancellation.Token,
            wakeup);
    }

    private static int Status()
    {
        var store = new StateStore(StatePaths.Resolve());
        var host = new AppHost(store, new Poller(store, new UnavailableApi()));
        Console.WriteLine(JsonSerializer.Serialize(host.List(null), AppJsonContext.Default.ListResponse));
        return 0;
    }

    private static int Doctor()
    {
        var root = StatePaths.Resolve();
        var store = new StateStore(root);
        var tokens = new TokenProvider();
        var active = store.List().Count(item => item.Status == "active");
        Console.WriteLine("state: " + root);
        Console.WriteLine("subscriptions: " + active.ToString(CultureInfo.InvariantCulture) + " active");
        if (!tokens.TryResolve(out var source, out var error))
        {
            Console.Error.WriteLine("token: " + error);
            return 1;
        }

        Console.WriteLine("token: " + source);
        return 0;
    }

    private static int Usage(bool error)
    {
        var writer = error ? Console.Error : Console.Out;
        writer.WriteLine("ghsub mcp");
        writer.WriteLine("ghsub watch --session <id> [--state <dir>] [--codex-thread <id>] [--codex-bin <path>] [--no-codex-wake]");
        writer.WriteLine("ghsub status");
        writer.WriteLine("ghsub doctor");
        writer.WriteLine("ghsub setup [--mcp-config <file>] [--skill-dir <dir>] [--dry-run]");
        return error ? 64 : 0;
    }

    private sealed class UnavailableApi : IGitHubApi
    {
        public Task<PullFetch> GetPullAsync(string repo, int number, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("status does not call GitHub.");

        public Task<CiFetch> GetCiAsync(string repo, string branch, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("status does not call GitHub.");
    }
}

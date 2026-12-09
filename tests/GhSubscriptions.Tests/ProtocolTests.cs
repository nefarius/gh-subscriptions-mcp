using System.Text;

namespace GhSubscriptions.Tests;

public sealed class ProtocolTests
{
    [Fact]
    public async Task NewlineAndContentLengthFramesRoundTrip()
    {
        var newline = await RoundTrip("{\"jsonrpc\":\"2.0\",\"id\":7,\"method\":\"ping\"}\n", McpFraming.Newline);
        var body = "{\"jsonrpc\":\"2.0\",\"id\":8,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2025-06-18\"}}";
        var header = Encoding.ASCII.GetBytes($"Content-Length: {Encoding.UTF8.GetByteCount(body)}\r\n\r\n");
        var framed = header.Concat(Encoding.UTF8.GetBytes(body)).ToArray();
        var contentLength = await RoundTrip(framed, McpFraming.ContentLength);

        Assert.Contains("\"id\":7", newline, StringComparison.Ordinal);
        Assert.Contains("2025-06-18", contentLength, StringComparison.Ordinal);
        Assert.Contains("gh-subscriptions", contentLength, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SplitContentLengthFrameIsReassembled()
    {
        var body = "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/list\"}";
        var bytes = Encoding.ASCII.GetBytes($"Content-Length: {Encoding.UTF8.GetByteCount(body)}\r\n\r\n")
            .Concat(Encoding.UTF8.GetBytes(body))
            .ToArray();
        var reader = new McpFrameReader();
        var messages = new List<string>();
        await foreach (var message in reader.ReadAllAsync(new ChunkStream(bytes, 5), CancellationToken.None))
        {
            messages.Add(message);
        }

        Assert.Equal(body, Assert.Single(messages));
        Assert.Equal(McpFraming.ContentLength, reader.Framing);
    }

    [Fact]
    public async Task PartialUtf8BomStaysBufferedUntilItIsComplete()
    {
        var body = "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"ping\"}\n";
        var bytes = new byte[] { 0xEF, 0xBB, 0xBF }.Concat(Encoding.UTF8.GetBytes(body)).ToArray();
        var reader = new McpFrameReader();
        var messages = new List<string>();
        await foreach (var message in reader.ReadAllAsync(new ChunkStream(bytes, 1), CancellationToken.None))
        {
            messages.Add(message);
        }

        Assert.Equal(body.Trim(), Assert.Single(messages));
        Assert.Equal(McpFraming.Newline, reader.Framing);
    }

    [Fact]
    public async Task NonObjectRequestIsInvalid()
    {
        var response = await McpDispatcher.HandleAsync("[1,2]", new FakeHost(), CancellationToken.None);

        Assert.NotNull(response);
        Assert.Contains("-32600", response, StringComparison.Ordinal);
        Assert.Contains("\"id\":null", response, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ToolCallReturnsTheHostPayload()
    {
        var response = await McpDispatcher.HandleAsync(
            """{"jsonrpc":"2.0","id":"abc","method":"tools/call","params":{"name":"subscribe_github_pr","arguments":{"repo":"acme/widget","pullNumber":3,"sessionId":"ses_one"}}}""",
            new FakeHost(),
            CancellationToken.None);

        Assert.NotNull(response);
        Assert.Contains("sub_one", response, StringComparison.Ordinal);
        Assert.Contains("ses_one", response, StringComparison.Ordinal);
        Assert.Contains("\"isError\":false", response, StringComparison.Ordinal);
    }

    private static async Task<string> RoundTrip(string text, McpFraming expected) =>
        await RoundTrip(Encoding.UTF8.GetBytes(text), expected);

    private static async Task<string> RoundTrip(byte[] inputBytes, McpFraming expected)
    {
        var reader = new McpFrameReader();
        var output = new MemoryStream();
        await foreach (var message in reader.ReadAllAsync(new MemoryStream(inputBytes), CancellationToken.None))
        {
            var response = await McpDispatcher.HandleAsync(message, new FakeHost(), CancellationToken.None);
            Assert.NotNull(response);
            McpFrameReader.Write(output, response, reader.Framing);
        }

        Assert.Equal(expected, reader.Framing);
        return Encoding.UTF8.GetString(output.ToArray());
    }

    private sealed class FakeHost : IMcpHost
    {
        public Task<SubscribeResponse> SubscribePrAsync(PrSubscribeInput input, CancellationToken cancellationToken) =>
            Task.FromResult(new SubscribeResponse("sub_one", input.SessionId ?? "ses_one", true, "captured", "ghsub watch --session ses_one", null));

        public Task<SubscribeResponse> SubscribeCiAsync(CiSubscribeInput input, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public ListResponse List(string? sessionId) => new();

        public UnsubscribeResponse Unsubscribe(string sessionId, string subscriptionId) => new(true);

        public string ReadEvents(string sessionId, bool acknowledge, int limit, IReadOnlyList<string>? acknowledgeIds = null) => """{"sessionId":"ses_one","events":[]}""";
    }

    private sealed class ChunkStream : Stream
    {
        private readonly byte[] _data;
        private readonly int _chunk;
        private int _position;

        public ChunkStream(byte[] data, int chunk)
        {
            _data = data;
            _chunk = chunk;
        }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => _data.Length;

        public override long Position
        {
            get => _position;
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_position >= _data.Length)
            {
                return 0;
            }

            var amount = Math.Min(_chunk, Math.Min(count, _data.Length - _position));
            Buffer.BlockCopy(_data, _position, buffer, offset, amount);
            _position += amount;
            return amount;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

public sealed class WatchTests
{
    [Fact]
    public async Task WatchEmitsASentinelThenExitsWhenIdle()
    {
        var root = Path.Combine(Path.GetTempPath(), "ghsub-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new StateStore(root);
            store.AddOrGet(new StoredSubscription
            {
                Id = "sub_watch",
                SessionId = "ses_watch",
                Kind = "pr",
                Repo = "acme/widget",
                PullNumber = 3,
                Status = "active",
                CreatedAt = DateTimeOffset.UtcNow,
                PollIntervalSeconds = 20
            }, _ => false);
            var stdout = new StringWriter();
            var stderr = new StringWriter();
            using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var watch = WatchRunner.RunAsync(root, "ses_watch", stdout, stderr, TimeSpan.FromMilliseconds(20), cancellation.Token);
            var ready = DateTimeOffset.UtcNow.AddSeconds(2);
            while (!File.Exists(store.OffsetPath("ses_watch")) && DateTimeOffset.UtcNow < ready)
            {
                await Task.Delay(10);
            }

            store.ApplyPull(
                "sub_watch",
                null,
                new PrStep(new PrCursor(true, false, "open", false, "sha", [1], [], []), [new PendingEvent("pr_comment", "Comment by octocat", "{}")], false, null),
                DateTimeOffset.UtcNow,
                [new StoredEvent
                {
                    Id = "evt_watch",
                    SessionId = "ses_watch",
                    SubscriptionId = "sub_watch",
                    Kind = "pr_comment",
                    Summary = "Comment by octocat",
                    PayloadJson = "{}",
                    CreatedAt = DateTimeOffset.UtcNow
                }]);

            while (!stdout.ToString().Contains("GHSUB_EVENT ses_watch", StringComparison.Ordinal) && !cancellation.IsCancellationRequested)
            {
                await Task.Delay(20);
            }

            Assert.True(store.Close("sub_watch", "unsubscribed"));
            var code = await watch;
            Assert.Equal(0, code);
            Assert.Contains("evt_watch", stdout.ToString(), StringComparison.Ordinal);
            Assert.Contains("pr_comment", stdout.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task FirstWatchReadsEventsWrittenBeforeItStarts()
    {
        var root = Path.Combine(Path.GetTempPath(), "ghsub-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new StateStore(root);
            store.AddOrGet(new StoredSubscription
            {
                Id = "sub_early",
                SessionId = "ses_early",
                Kind = "ci",
                Repo = "acme/widget",
                Branch = "master",
                Status = "active",
                CreatedAt = DateTimeOffset.UtcNow,
                PollIntervalSeconds = 20
            }, _ => false);
            store.ApplyCi(
                "sub_early",
                null,
                new CiStep(new CiCursor("sha", "success", "sha", true), [new PendingEvent("ci_success", "CI succeeded", "{}")], true, "default-branch"),
                "master",
                DateTimeOffset.UtcNow,
                [new StoredEvent
                {
                    Id = "evt_early",
                    SessionId = "ses_early",
                    SubscriptionId = "sub_early",
                    Kind = "ci_success",
                    Summary = "CI succeeded",
                    PayloadJson = "{}",
                    CreatedAt = DateTimeOffset.UtcNow
                }]);

            var stdout = new StringWriter();
            var code = await WatchRunner.RunAsync(root, "ses_early", stdout, new StringWriter(), TimeSpan.FromMilliseconds(20), CancellationToken.None);

            Assert.Equal(0, code);
            Assert.Contains("evt_early", stdout.ToString(), StringComparison.Ordinal);
            Assert.True(long.Parse(File.ReadAllText(store.OffsetPath("ses_early")).Trim()) > 0);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task SecondWatcherExitsWithoutStealingTheLock()
    {
        var root = Path.Combine(Path.GetTempPath(), "ghsub-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new StateStore(root);
            store.AddOrGet(new StoredSubscription
            {
                Id = "sub_lock",
                SessionId = "ses_lock",
                Kind = "ci",
                Repo = "acme/widget",
                Branch = "feature",
                Status = "active",
                CreatedAt = DateTimeOffset.UtcNow,
                PollIntervalSeconds = 20
            }, _ => false);
            using var cancellation = new CancellationTokenSource();
            var first = WatchRunner.RunAsync(root, "ses_lock", new StringWriter(), new StringWriter(), TimeSpan.FromMilliseconds(50), cancellation.Token);
            var ready = DateTimeOffset.UtcNow.AddSeconds(2);
            while (!File.Exists(store.OffsetPath("ses_lock")) && DateTimeOffset.UtcNow < ready)
            {
                await Task.Delay(10);
            }
            var stderr = new StringWriter();
            var code = await WatchRunner.RunAsync(root, "ses_lock", new StringWriter(), stderr, TimeSpan.FromMilliseconds(20), CancellationToken.None);

            cancellation.Cancel();
            await first;
            Assert.Equal(3, code);
            Assert.Contains("already running", stderr.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task StaleLockFileDoesNotBlockANewWatcher()
    {
        var root = Path.Combine(Path.GetTempPath(), "ghsub-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new StateStore(root);
            store.AddOrGet(new StoredSubscription
            {
                Id = "sub_stale",
                SessionId = "ses_stale",
                Kind = "ci",
                Repo = "acme/widget",
                Branch = "feature",
                Status = "active",
                CreatedAt = DateTimeOffset.UtcNow,
                PollIntervalSeconds = 20
            }, _ => false);
            // A dead process leaves its lock file and retiring marker behind, but nobody holds the lock.
            File.WriteAllText(store.LockPath("ses_stale"), "12345");
            File.WriteAllText(store.RetiringPath("ses_stale"), "");
            var stderr = new StringWriter();
            using var cancellation = new CancellationTokenSource();
            var watch = WatchRunner.RunAsync(root, "ses_stale", new StringWriter(), stderr, TimeSpan.FromMilliseconds(20), cancellation.Token);
            var ready = DateTimeOffset.UtcNow.AddSeconds(2);
            while (!File.Exists(store.OffsetPath("ses_stale")) && DateTimeOffset.UtcNow < ready)
            {
                await Task.Delay(10);
            }

            Assert.False(watch.IsCompleted);
            cancellation.Cancel();
            Assert.Equal(0, await watch);
            Assert.DoesNotContain("already running", stderr.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ReadOnlyForOthersStateDirectoryFromAnEarlierBuildIsTightened()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var root = Path.Combine(Path.GetTempPath(), "ghsub-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "sessions"));
            File.SetUnixFileMode(root, (UnixFileMode)Convert.ToInt32("755", 8));
            File.SetUnixFileMode(Path.Combine(root, "sessions"), (UnixFileMode)Convert.ToInt32("755", 8));

            _ = new StateStore(root);

            Assert.Equal((UnixFileMode)Convert.ToInt32("700", 8), File.GetUnixFileMode(root));
            Assert.Equal((UnixFileMode)Convert.ToInt32("700", 8), File.GetUnixFileMode(Path.Combine(root, "sessions")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void StateDirectoryOthersCouldWriteIsRefusedAndLeftUnchanged()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var root = Path.Combine(Path.GetTempPath(), "ghsub-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(root);
            var groupWritable = (UnixFileMode)Convert.ToInt32("775", 8);
            File.SetUnixFileMode(root, groupWritable);

            var error = Assert.Throws<InvalidOperationException>(() => new StateStore(root));

            Assert.Contains("chmod 700", error.Message, StringComparison.Ordinal);
            Assert.Equal(groupWritable, File.GetUnixFileMode(root));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void WindowsStateDirectoryWithOtherAllowRuleIsRefusedUntilProtected()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var root = TestDirectories.CreatePrivateTempDirectory();
        try
        {
            var info = new DirectoryInfo(root);
            var security = info.GetAccessControl();
            security.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
                new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.BuiltinUsersSid, null),
                System.Security.AccessControl.FileSystemRights.ReadAndExecute,
                System.Security.AccessControl.InheritanceFlags.ContainerInherit | System.Security.AccessControl.InheritanceFlags.ObjectInherit,
                System.Security.AccessControl.PropagationFlags.None,
                System.Security.AccessControl.AccessControlType.Allow));
            info.SetAccessControl(security);

            var error = Assert.Throws<InvalidOperationException>(() => new StateStore(root));
            Assert.Contains("State directory is not private", error.Message, StringComparison.Ordinal);

            TestDirectories.MakePrivate(root);
            _ = new StateStore(root);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ExitingWatcherAsksForAnotherStart()
    {
        var root = Path.Combine(Path.GetTempPath(), "ghsub-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new StateStore(root);
            using var hold = new FileStream(store.LockPath("ses_exit"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            File.WriteAllText(store.RetiringPath("ses_exit"), "");
            var stderr = new StringWriter();
            var code = await WatchRunner.RunAsync(root, "ses_exit", new StringWriter(), stderr, TimeSpan.FromMilliseconds(20), CancellationToken.None);

            Assert.Equal(2, code);
            Assert.Contains("start it again", stderr.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}

# ghsub

Local GitHub pull request and CI subscriptions for Cursor and Grok Build agents on Windows and Linux.

## About

Local agents lost the built-in `cursor-subscriptions` MCP namespace when accounts moved into the rewritten Grok Build Agents Window (Molten, rolled out via the `molten_agents_window` flag starting in late November / early December 2026). It worked in the previous default Agents Window up through `3.32.25`, broke immediately upon switching to the new Agents Window (confirmed on `3.32.25`, `3.33.7`, `3.33.24`, and `3.33.38`), and remains missing as of `3.33.38` (2026-12-09). Cloud Agents were not affected. According to [forum thread #179857](https://forum.cursor.com/t/beta-agents-window-grok-build-regression-local-agents-lost-subscriptions-cursor-subscriptions-that-worked-in-the-default-window/179857), an internal fix has landed and is expected in `3.34` or `3.35`, neither of which has shipped yet.

`ghsub` is a single-file NativeAOT tool that polls GitHub for one session and wakes that chat through a monitored shell. The MCP server stores subscriptions and appends events. `ghsub watch` prints one line per event. The agent host turns that line into a new turn.

## Features

- `subscribe_github_pr` for new comments, reviews, review comments, and merge or close transitions
- `subscribe_github_ci` for a terminal check-run and commit-status result on one branch
- `list_subscriptions`, `unsubscribe`, and `read_events`
- ETag polling, so an unchanged GitHub response does not spend a rate-limit request
- One `watch` process per session on Windows and Linux

## Limitations

- The wake process is a child of the chat. Restarting Cursor or Grok Build stops it. Subscriptions and unread events stay on disk. Start `ghsub watch` again after the restart.
- Delivery is polled. The default interval is 20 seconds.
- GitHub.com only. GitHub Enterprise Server is not supported.
- Each poll reads at most 5 pages of 100 comments, 5 pages of 100 reviews, 100 review comments, and 100 check runs, and a pull-request poll stops after 30 seconds. Reviews are taken from the newest pages. A check list that does not fit in that page is left unfinished, so it is not reported as a success.
- A success on a non-default branch is delivered for the first result and when CI recovers from a failure. Later green results on that subscription are not delivered.
- A subscription to the repository default branch closes after one terminal result.
- An already-open comment is not delivered. The first poll records the current ids.

## Supported systems

| Target | Publish RID | Host |
| --- | --- | --- |
| Linux x64 | `linux-x64` | glibc 2.34 or newer; Linux ABI 3.2.0 |
| Windows x64 | `win-x64` | Windows x64 |

Other architectures are not published or tested. The published `linux-x64` binary's highest glibc symbol is `GLIBC_2.34`, from a link on Ubuntu glibc 2.39. Its ELF ABI tag, read from the binary, is Linux 3.2.0.

## Requirements

- .NET SDK 10.0.401 or a later 10.0 SDK. The project publishes with runtime 10.0.14.
- GitHub credentials in `GITHUB_TOKEN`, `GH_TOKEN`, or an authenticated `gh` CLI.
- Linux NativeAOT publish: `clang` and `zlib1g-dev`.
- Windows NativeAOT publish: Visual Studio Build Tools with the C++ workload.

## Install

An agent can set this up from [AGENTS.md](AGENTS.md). After publishing the binary, `ghsub setup` registers it in `~/.cursor/mcp.json` and installs the skill, so the manual steps below are only needed for another host. Use `--dry-run` to preview, and `--mcp-config` or `--skill-dir` for other paths.

Prebuilt `linux-x64` and `win-x64` binaries are attached to each [release](https://github.com/nefarius/gh-subscriptions-mcp/releases), with a `SHA256SUMS` file. Unpack `ghsub` somewhere stable and run `ghsub setup`. Pushing a SemVer tag `vX.Y.Z` builds, tests, and publishes a release with that version (derived via MinVer).

To build it yourself, publish the binary, then point Cursor at it.

Linux:

```bash
sudo apt-get install -y clang zlib1g-dev
dotnet publish src/GhSubscriptions/GhSubscriptions.csproj -c Release -r linux-x64 --self-contained true -o artifacts/linux-x64
```

Windows, from a Developer shell that has the C++ tools:

```powershell
dotnet publish src/GhSubscriptions/GhSubscriptions.csproj -c Release -r win-x64 --self-contained true -o artifacts/win-x64
```

Add this server to `~/.cursor/mcp.json` on Linux. Use the published `ghsub.exe` path on Windows.

```json
{
  "mcpServers": {
    "gh-subscriptions": {
      "command": "/absolute/path/artifacts/linux-x64/ghsub",
      "args": ["mcp"]
    }
  }
}
```

Reload MCP servers after saving the file.

Copy the agent skill so a local chat uses this server when `cursor-subscriptions` is absent:

```bash
mkdir -p ~/.cursor/skills/github-subscriptions
cp skill/github-subscriptions/SKILL.md ~/.cursor/skills/github-subscriptions/SKILL.md
```

Check the token without printing it:

```bash
./artifacts/linux-x64/ghsub doctor
./artifacts/linux-x64/ghsub status
```

State is stored in `%LOCALAPPDATA%\ghsub` on Windows and in `$XDG_STATE_HOME/ghsub` or `~/.local/state/ghsub` on Linux. `GHSUB_STATE_DIR` overrides that directory. The watch command returned by a subscription includes the directory that server is using. `GHSUB_POLL_SECONDS` sets the default interval from 5 to 3600. The default is 20.

## Upgrading and rolling back

The binary and the installed skill form one contract: the watcher exit codes (0 no work, 1 cannot start, 2 start again, 3 another watcher owns the session) are read by the skill. A build before exit 3 exits 0 for a duplicate, which the newer skill reads as "no active subscription". Stop the MCP server and watchers, copy the installed folder to a backup next to it (for example `ghsub.previous`), replace the binary, then run `ghsub setup` from it so the skill is refreshed, and reload MCP servers. To roll back, stop the same processes, restore the backed-up folder to the original location, and run its `ghsub setup` for the same reason. Without a backup there is no known binary to restore, so a build from an earlier tag or release is needed. Mixing a new binary with an old skill, or the reverse, can leave a subscription without a wake-up.

## Setup limits

`ghsub setup` rewrites `mcp.json` by replacing the file, after it re-reads the file and finds it unchanged. A program that edits the file in the few milliseconds between that check and the replacement can lose its edit, because other programs do not honour a lock. Do not run `setup` while another tool is writing the file. The `.ghsub.bak` copy is the previous file as setup last saw it.

## Trust model

- One state root is one trust domain. Every MCP process that shares a root polls all of its subscriptions with that process's own GitHub credential. Use a separate root (`GHSUB_STATE_DIR`) for each GitHub credential or user, and never share a root between people.
- The state root and its `sessions` directory must be private to the current user. ghsub creates them that way and refuses a pre-existing one that is open to others. On Linux and macOS a directory with group or other mode bits is tightened to owner-only when you own it and no one else could write to it (earlier builds created it with the default umask). If group or others can write to it, ghsub refuses it and prints the `chmod 700` command to run after you check the contents, because it cannot tell who wrote there. On Windows it refuses an allow rule for anyone except the current user, SYSTEM, and local Administrators, and, on Windows, an allow rule for anyone except the current user, SYSTEM, and local Administrators. A directory ghsub creates on Windows is limited to the current user and SYSTEM. Deny rules are not evaluated.
- Session ids are routing labels, not secrets or accounts. `list_subscriptions`, `unsubscribe`, and `read_events` all require a session id, but anyone who can call the tools on a shared root can use any session id they know.
- A captured baseline shows that polling works. It does not show that a watcher is running. Unsubscribe a session that you cannot watch.

## Build

From a clean tree, with the SDK selected by `global.json`:

```bash
dotnet test GhSubscriptions.slnx -c Release
dotnet publish src/GhSubscriptions/GhSubscriptions.csproj -c Release -r linux-x64 --self-contained true -o artifacts/linux-x64
```

CI runs the same test command on `ubuntu-latest` and `windows-latest`, and publishes `linux-x64` and `win-x64`.

## Commands

```text
ghsub mcp
ghsub watch --session <id> [--state <dir>]
ghsub status
ghsub doctor
ghsub setup [--mcp-config <file>] [--skill-dir <dir>] [--dry-run]
```

### Codex Desktop

Codex Desktop cannot match background output, so `ghsub watch` wakes the chat itself. When `CODEX_THREAD_ID` is set (or `--codex-thread <id>` is given), it runs `codex queue --thread <id> --message <text>` for each batch of unacknowledged events. The message holds only the session id, event kinds, and `evt_` ids, never GitHub text. The watcher advances past events only after the queue call succeeds, retrying with backoff (2s to 10s), and skips events already acknowledged. Find the binary with `--codex-bin`, `GHSUB_CODEX_BIN`, the parent Codex process, `PATH`, or the Desktop install; use `--no-codex-wake` to turn this off. The watcher needs write access to `$CODEX_HOME`.

`subscribe` returns `watchCommand` for the host shell: bash on Linux, PowerShell on Windows. Command Prompt does not parse the Windows command. `ghsub mcp` speaks newline-delimited JSON-RPC and Content-Length framing. Logs go to stderr. `ghsub watch` prints:

```text
GHSUB_EVENT <sessionId> {"id":"...","subscriptionId":"...","kind":"...","summary":"..."}
```

It exits 0 when that session has no active subscription, 2 when a previous watcher is exiting (start it again), 3 when another watcher already owns the session, and 1 when it cannot start, for example when a sandboxed shell cannot write the state directory.

## Support

This is a local tool. The issue tracker is for defects in `ghsub`, not for GitHub or Cursor outages.

## License

MIT. See [LICENSE](LICENSE).

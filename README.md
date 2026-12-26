# Claude Code Auto-Resume for VS Code

A Windows tray app. When a Claude Code session in VS Code stops on a usage limit (the 5-hour or weekly limit), it waits until the limit resets and sends that session a message to continue. The session picks the message up in its own panel and carries on, whether or not you're at the PC.

It doesn't touch any windows and doesn't type anything. It only handles sessions from the VS Code extension: the Claude Code CLI already resumes itself.

## Setup for Bypass permissions sessions

If a session runs in **Bypass permissions** mode, Claude Code holds messages from other sessions for your approval ("Held message from another session"), so the resume waits until you click **Deliver**. Other modes, such as Auto, get the message right away.

To let it through unattended, add this to `%USERPROFILE%\.claude\settings.json`:

```json
{ "crossSessionInbound": "accept" }
```

This delivers messages from any of your local sessions without review, not just this app's.

## How it works

1. **Detect.** Every 3 seconds it reads new lines in `%USERPROFILE%\.claude\projects\<folder>\<session id>.jsonl`. When a session hits a limit, Claude Code writes an assistant line like this (trimmed):

   ```json
   {"type":"assistant","apiError":"usage_limit_reached",
    "apiErrorParams":{"rate_limit_info":{"status":"rejected","resetsAt":1796931000,"rateLimitType":"five_hour"}},
    "entrypoint":"claude-vscode","cwd":"c:\\code\\aherrick\\AllTimeQB","sessionId":"2f3e259e-..."}
   ```

   `resetsAt` is the exact reset time (Unix seconds). Any later message in that session, yours or Claude's, means it has moved on. This only reads files: no API calls, no usage.

2. **Wait.** It waits until 60 seconds after `resetsAt`.

3. **Resume.** It calls `SendSessionMessageAsync` from the [ClaudeCode.Cli](https://www.nuget.org/packages/ClaudeCode.Cli) package with the stuck session's id. That finds the session in `%USERPROFILE%\.claude\sessions`, where every running Claude Code session registers, and runs a short background `claude -p` on Haiku whose only tool is SendMessage, the way Claude Code sessions message each other. The message shows up in the session's panel as a message from another session, and Claude continues.

Each resume costs one short Haiku call, about $0.001 at API prices. It runs the `claude` on your PATH, or else the copy that comes with the VS Code extension.

## Run it

Download `ClaudeAutoResume.exe` from [Releases](https://github.com/aherrick/ClaudeCode.VSCodeAutoResume/releases) and run it. It's a single file with .NET included, so there's nothing to install. Every push to `main` builds and publishes a new release.

Or run it from source:

```powershell
dotnet run -c Release
```

Or build it and run `bin\Release\net11.0-windows\ClaudeAutoResume.exe`. Right-click the tray icon and tick **Start with Windows** to keep it running.

The icon is green while watching and orange while a session is waiting for a reset. Hover over it to see the countdown.

## What it resumes, and what it doesn't

- It only auto-resumes a session it saw stop on a limit while it was running, before the reset. A session it finds at startup whose reset has already passed is listed in the menu with **Resume now**, but it isn't sent anything unless you click it.
- It makes one try per limit message. If the message can't be sent, or nothing new shows up in the session within 5 minutes, it tells you and leaves the session in the menu with **Resume now**. If the session hits a limit again, for example the weekly one, it waits for that reset too.
- To keep chats from resuming, choose **Exit**. Nothing is sent while the app is closed.

## Limits

- The session has to still be open in VS Code at the reset. A closed session isn't running, so there's nothing to send the message to. The app drops a session from the list once it's closed (it checks `%USERPROFILE%\.claude\sessions`, where running sessions register), and picks it up again if you reopen it.
- The PC has to be awake. If it's asleep at the reset, the app resumes the session once it wakes.
- It relies on how Claude Code sessions message each other, which an update could change. If that happens, the app tells you each time a resume fails.

## Settings

The settings are at the top of [Program.cs](Program.cs): the message, the wait after the reset, and how often it checks. The log is at `%LOCALAPPDATA%\ClaudeCodeAutoResume\log.txt`, and **Open log** in the menu opens it.

## Files

| File | What it does |
|---|---|
| [Program.cs](Program.cs) | Settings, startup (one copy at a time), the log, and Start with Windows |
| [TrayApp.cs](TrayApp.cs) | Tray icon, menu, and when to resume |
| [TranscriptWatcher.cs](TranscriptWatcher.cs) | Reads the transcripts and finds sessions stopped on a limit |

Sending the message is [ClaudeCode.Cli](https://www.nuget.org/packages/ClaudeCode.Cli)'s `SendSessionMessageAsync`.

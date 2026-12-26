using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ClaudeCode.VSCodeAutoResume;

/// <summary>
/// A Claude Code session in VS Code that stopped on a usage limit and hasn't moved on since.
/// Two are equal when they come from the same limit message, so a session that hits a limit again is new.
/// </summary>
/// <param name="Folder">The folder the session started in: the one VS Code has open.</param>
sealed record BlockedSession(string SessionId, string Folder, DateTimeOffset HitAt, DateTimeOffset ResetsAt, string LimitType)
{
    public string Project => Path.GetFileName(Folder.TrimEnd('\\', '/'));

    public string LimitName =>
        LimitType == "five_hour" ? "5-hour limit"
        : LimitType.StartsWith("seven_day", StringComparison.Ordinal) ? "weekly limit"
        : "usage limit";
}

/// <summary>
/// Follows Claude Code's session transcripts (~/.claude/projects/&lt;folder&gt;/&lt;session id&gt;.jsonl) as they grow.
/// When a session hits a usage limit, Claude Code writes an assistant message with "apiError":"usage_limit_reached"
/// and the reset time in apiErrorParams.rate_limit_info.resetsAt. Any later message in the session, yours or
/// Claude's, means it has moved on.
/// </summary>
sealed class TranscriptWatcher(string projectsDir)
{
    public static readonly string DefaultProjectsDir =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", "projects");

    // The first time a transcript is seen only its end matters, and some are tens of megabytes.
    const int FirstReadBytes = 512 * 1024;

    // A weekly limit can be days away, so follow transcripts that changed in the last week or so.
    static readonly TimeSpan MaxAge = TimeSpan.FromDays(8);

    sealed class FileState(string projectDir, long start)
    {
        public string ProjectDir { get; } = projectDir;
        public long Offset = start;
        public bool SkipPartialLine = start > 0; // it starts mid-file, so its first line is a fragment
        public BlockedSession? Blocked;
    }

    readonly Dictionary<string, FileState> files = [with(StringComparer.OrdinalIgnoreCase)];

    // Each running session registers in ~/.claude/sessions next to ~/.claude/projects.
    readonly string sessionsDir = Path.Combine(Path.GetDirectoryName(projectsDir.TrimEnd('\\', '/'))!, "sessions");

    /// <summary>
    /// The sessions stopped on a limit that are still open. A closed one can't be sent anything, so it isn't listed
    /// (a chat that hit the weekly limit and was closed would otherwise wait for days). If it's opened again, it's back.
    /// </summary>
    public List<BlockedSession> Blocked
    {
        get
        {
            List<BlockedSession> blocked = [.. files.Values.Select(f => f.Blocked).OfType<BlockedSession>()];
            if (blocked.Count == 0) return blocked;
            var running = RunningSessionIds();
            return [.. blocked.Where(s => running.Contains(s.SessionId))];
        }
    }

    public void Poll()
    {
        if (!Directory.Exists(projectsDir)) return;
        var oldest = DateTime.UtcNow - MaxAge;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Top level only: subagents' transcripts are in subfolders.
        foreach (var dir in Directory.EnumerateDirectories(projectsDir))
        foreach (var path in Directory.EnumerateFiles(dir, "*.jsonl"))
        {
            seen.Add(path);
            try { Read(path, oldest); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // try again next time
        }

        foreach (var gone in files.Keys.Where(path => !seen.Contains(path)).ToList())
            files.Remove(gone);
    }

    void Read(string path, DateTime oldest)
    {
        var info = new FileInfo(path);
        if (!files.TryGetValue(path, out var state))
        {
            if (info.LastWriteTimeUtc < oldest) return;
            files[path] = state = new FileState(info.Directory!.Name, Math.Max(0, info.Length - FirstReadBytes));
        }
        else if (info.Length < state.Offset)
        {
            files[path] = state = new FileState(info.Directory!.Name, 0); // rewritten: start over
        }
        if (info.Length == state.Offset) return;

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        stream.Position = state.Offset;
        var bytes = new byte[stream.Length - state.Offset];
        stream.ReadExactly(bytes);

        // Whole lines only: the last one may still be being written.
        int end = Array.LastIndexOf(bytes, (byte)'\n') + 1;
        if (end == 0) return;
        int start = state.SkipPartialLine ? Array.IndexOf(bytes, (byte)'\n') + 1 : 0;
        state.SkipPartialLine = false;
        state.Offset += end;

        foreach (var line in Encoding.UTF8.GetString(bytes, start, end - start).Split('\n'))
            Apply(line, state);
    }

    static void Apply(string line, FileState state)
    {
        // Only messages matter: skip the many other kinds of line without parsing them.
        if (!line.Contains("\"type\":\"user\"") && !line.Contains("\"type\":\"assistant\"")) return;
        try
        {
            using var doc = JsonDocument.Parse(line);
            var message = doc.RootElement;
            if (Text(message, "type") is not ("user" or "assistant") || Flag(message, "isSidechain") || Flag(message, "isMeta")) return;
            state.Blocked = AsLimitHit(message, state.ProjectDir); // any other message means the session moved on
        }
        catch (JsonException) { }
    }

    static BlockedSession? AsLimitHit(JsonElement message, string projectDir)
    {
        if (Text(message, "apiError") != "usage_limit_reached") return null;
        if (Text(message, "entrypoint") != "claude-vscode") return null; // the CLI resumes itself
        var info = Child(Child(message, "apiErrorParams"), "rate_limit_info");
        if (Child(info, "resetsAt") is not { ValueKind: JsonValueKind.Number } resetsAt || !resetsAt.TryGetInt64(out long resetSeconds)) return null;
        if (Text(message, "sessionId") is not { } sessionId || Text(message, "cwd") is not { } cwd) return null;

        var hitAt = DateTimeOffset.TryParse(Text(message, "timestamp"), out var t) ? t : DateTimeOffset.Now;
        return new BlockedSession(sessionId, StartFolder(cwd, projectDir), hitAt.ToLocalTime(),
            DateTimeOffset.FromUnixTimeSeconds(resetSeconds).ToLocalTime(), Text(info, "rateLimitType") ?? "");
    }

    /// <summary>
    /// The transcript's folder is named after the folder the session started in, with every character other than
    /// letters and digits turned into '-' (c:\code\GeistLife is c--code-GeistLife). The session may have moved into
    /// a subfolder since (cwd c:\code\GeistLife\simulator), so walk up from cwd to the folder with that name.
    /// </summary>
    static string StartFolder(string cwd, string projectDir)
    {
        for (var dir = cwd.TrimEnd('\\', '/'); !string.IsNullOrEmpty(dir); dir = Path.GetDirectoryName(dir))
            if (Regex.Replace(dir, "[^a-zA-Z0-9]", "-").Equals(projectDir, StringComparison.OrdinalIgnoreCase))
                return dir;
        return cwd;
    }

    /// <summary>
    /// The ids of the Claude Code sessions running now. While a session runs, Claude Code keeps a file for it in
    /// ~/.claude/sessions/&lt;pid&gt;.json with its "sessionId" and "pid". A session that crashed can leave its file
    /// behind, so its process has to be alive too.
    /// </summary>
    HashSet<string> RunningSessionIds()
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!Directory.Exists(sessionsDir)) return ids;
        foreach (var path in Directory.EnumerateFiles(sessionsDir, "*.json"))
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var doc = JsonDocument.Parse(stream);
                if (Text(doc.RootElement, "sessionId") is { } id
                    && Child(doc.RootElement, "pid") is { ValueKind: JsonValueKind.Number } pid && pid.TryGetInt32(out int p)
                    && IsRunning(p))
                    ids.Add(id);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { } // try again next time
        }
        return ids;
    }

    static bool IsRunning(int pid)
    {
        try { using var _ = System.Diagnostics.Process.GetProcessById(pid); return true; }
        catch (ArgumentException) { return false; } // no process with that id
    }

    static JsonElement? Child(JsonElement? e, string name) =>
        e is { ValueKind: JsonValueKind.Object } o && o.TryGetProperty(name, out var v) ? v : null;

    static string? Text(JsonElement? e, string name) =>
        Child(e, name) is { ValueKind: JsonValueKind.String } v ? v.GetString() : null;

    static bool Flag(JsonElement e, string name) => Child(e, name) is { ValueKind: JsonValueKind.True };
}

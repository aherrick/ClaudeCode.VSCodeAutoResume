using System.Drawing.Drawing2D;
using ClaudeCode.Cli;

namespace ClaudeCode.VSCodeAutoResume;

/// <summary>
/// The tray icon. Every few seconds it reads the transcripts. When a session it saw stop on a limit is past
/// its reset time, it sends the session a message to carry on.
/// </summary>
sealed class TrayApp : ApplicationContext
{
    readonly TranscriptWatcher watcher = new(TranscriptWatcher.DefaultProjectsDir);
    readonly ClaudeClient claude = new(new ClaudeOptions { Timeout = TimeSpan.FromMinutes(2) });
    readonly NotifyIcon tray = new();
    readonly ContextMenuStrip menu = new();
    readonly System.Windows.Forms.Timer timer = new();
    readonly Icon watchingIcon = MakeIcon(Color.FromArgb(46, 160, 67));
    readonly Icon waitingIcon = MakeIcon(Color.FromArgb(217, 119, 87));

    // Limit hits seen before their reset: the ones to resume. A hit found after its reset, at startup or
    // after a try that failed, is left to you, with "Resume now" in the menu.
    readonly HashSet<BlockedSession> armed = [];

    // When the message went, to check that the session moved on.
    readonly Dictionary<BlockedSession, DateTimeOffset> sent = [];

    public TrayApp()
    {
        tray.Icon = watchingIcon;
        tray.ContextMenuStrip = menu;
        tray.Visible = true;
        // The menu is built each time it opens. It starts out empty, and WinForms cancels opening an empty menu.
        menu.Opening += (_, e) => { BuildMenu(); e.Cancel = false; };
        timer.Interval = (int)Settings.PollEvery.TotalMilliseconds;
        timer.Tick += (_, _) => Tick();
        timer.Start();
        Log.Write($"Started. Watching {TranscriptWatcher.DefaultProjectsDir}");
        Tick();
    }

    void Tick()
    {
        try { watcher.Poll(); }
        catch (Exception ex) { Log.Write($"Reading the transcripts failed: {ex.Message}"); }

        var now = DateTimeOffset.Now;
        var blocked = watcher.Blocked;
        foreach (var s in blocked)
        {
            if (now < s.ResetsAt && armed.Add(s))
                Notify($"{s.Project} hit the {s.LimitName}", $"It'll be resumed at {When(s.ResetsAt)}.");

            if (sent.TryGetValue(s, out var at) && now - at > TimeSpan.FromMinutes(5))
                GiveUp(s, "Nothing new showed up in the session after the message. Check it in VS Code.");
            else if (IsWaiting(s) && now >= s.ResetsAt + Settings.AfterReset)
                _ = ResumeAsync(s);
        }
        UpdateTray(blocked, now);
    }

    bool IsWaiting(BlockedSession s) => armed.Contains(s) && !sent.ContainsKey(s);

    async Task ResumeAsync(BlockedSession s)
    {
        sent[s] = DateTimeOffset.Now;
        Log.Write($"{s.Project}: sending the resume message.");
        try
        {
            await claude.SendSessionMessageAsync(s.SessionId, Settings.ResumeMessage);
            Notify($"Resumed {s.Project}", "Sent it a message to continue.");
        }
        catch (Exception ex) // not running, not delivered, at a limit again, or timed out
        {
            GiveUp(s, ex.Message);
        }
    }

    // Hands the session back to you: it stays in the menu with "Resume now".
    void GiveUp(BlockedSession s, string problem)
    {
        armed.Remove(s);
        sent.Remove(s);
        Notify($"Couldn't resume {s.Project}", problem);
    }

    void BuildMenu()
    {
        foreach (var item in menu.Items.Cast<ToolStripItem>().ToList()) item.Dispose(); // also takes it out of the menu
        var now = DateTimeOffset.Now;

        menu.Items.Add(new ToolStripMenuItem("Claude Code Auto-Resume") { Enabled = false });
        menu.Items.Add(new ToolStripSeparator());

        var sessions = watcher.Blocked
            .Where(s => armed.Contains(s) || now - s.ResetsAt < TimeSpan.FromHours(12))
            .OrderBy(s => s.ResetsAt)
            .ToList();
        if (sessions.Count == 0) menu.Items.Add(new ToolStripMenuItem("No sessions are waiting on a limit") { Enabled = false });
        foreach (var s in sessions)
        {
            var item = new ToolStripMenuItem($"{s.Project}: {Status(s, now)}");
            item.DropDownItems.Add("Resume now", null, (_, _) => _ = ResumeAsync(s));
            menu.Items.Add(item);
        }

        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem("Start with Windows", null, (_, _) => Startup.Toggle()) { Checked = Startup.IsOn });
        menu.Items.Add("Open log", null, (_, _) => Log.Open());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => ExitThread());
    }

    string Status(BlockedSession s, DateTimeOffset now) =>
        sent.TryGetValue(s, out var at) ? $"resume sent at {at:t}"
        : !armed.Contains(s) ? $"reset at {When(s.ResetsAt)}, not resumed"
        : now < s.ResetsAt ? $"resumes at {When(s.ResetsAt)} (in {Until(s.ResetsAt, now)})"
        : "resuming";

    void UpdateTray(List<BlockedSession> blocked, DateTimeOffset now)
    {
        var waiting = blocked.Where(IsWaiting).OrderBy(s => s.ResetsAt).ToList();
        tray.Icon = waiting.Count > 0 ? waitingIcon : watchingIcon;
        var status = waiting.Count == 0 ? "Watching Claude Code in VS Code"
            : $"{waiting.Count} waiting. {waiting[0].Project} {Status(waiting[0], now)}";
        tray.Text = Clip($"Claude Code Auto-Resume\n{status}", 127);
    }

    // Shows a notification and logs it.
    void Notify(string title, string text)
    {
        Log.Write($"{title}: {text}");
        tray.ShowBalloonTip(8000, Clip(title, 63), Clip(text, 255), ToolTipIcon.Info);
    }

    protected override void ExitThreadCore()
    {
        timer.Stop();
        tray.Visible = false;
        tray.Dispose();
        Log.Write("Exited.");
        base.ExitThreadCore();
    }

    // In a custom format "t" is only the A or P of AM/PM, so the short time goes in on its own: "Wed 6:00 AM".
    static string When(DateTimeOffset t) => t.Date == DateTimeOffset.Now.Date ? t.ToString("t") : $"{t:ddd} {t:t}";

    static string Until(DateTimeOffset t, DateTimeOffset now)
    {
        var left = t - now;
        if (left <= TimeSpan.Zero) return "now";
        if (left.TotalDays >= 1) return $"{(int)left.TotalDays}d {left.Hours}h";
        if (left.TotalHours >= 1) return $"{(int)left.TotalHours}h {left.Minutes}m";
        return $"{(int)Math.Ceiling(left.TotalMinutes)}m";
    }

    static string Clip(string text, int max) => text.Length <= max ? text : text[..(max - 1)] + "…";

    static Icon MakeIcon(Color color)
    {
        using var bitmap = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using var fill = new SolidBrush(color);
            g.FillEllipse(fill, 1, 1, 30, 30);
            g.FillPolygon(Brushes.White, [new PointF(12, 8), new PointF(24, 16), new PointF(12, 24)]);
        }
        return Icon.FromHandle(bitmap.GetHicon());
    }
}

using System.Diagnostics;
using Microsoft.Win32;

namespace ClaudeCode.VSCodeAutoResume;

static class Settings
{
    // The message sent to a session once its limit has reset.
    public const string ResumeMessage =
        "Your usage limit has reset. Please continue where you left off. (Sent by your user's auto-resume tray app.)";

    // How long after the reset time to wait, so the new limit window has surely started.
    public static readonly TimeSpan AfterReset = TimeSpan.FromSeconds(60);

    // How often to check the transcripts for new lines.
    public static readonly TimeSpan PollEvery = TimeSpan.FromSeconds(3);
}

static class Program
{
    [STAThread]
    static void Main()
    {
        using var single = new Mutex(true, @"Local\ClaudeCode.VSCodeAutoResume", out bool firstInstance);
        if (!firstInstance) return; // already running in the tray

        ApplicationConfiguration.Initialize();
        Application.Run(new TrayApp());
    }
}

/// <summary>A plain text log of what it saw and did.</summary>
static class Log
{
    static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ClaudeCodeAutoResume", "log.txt");

    public static void Write(string message)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.AppendAllText(FilePath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {message}{Environment.NewLine}");
        }
        catch (IOException) { }
    }

    public static void Open()
    {
        Write("Opened the log."); // which also makes sure the file exists
        Process.Start(new ProcessStartInfo(FilePath) { UseShellExecute = true });
    }
}

/// <summary>"Start with Windows": a value under HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Run.</summary>
static class Startup
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string Name = "ClaudeCodeAutoResume";

    public static bool IsOn
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(Name) != null;
        }
    }

    public static void Toggle()
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (key.GetValue(Name) != null) key.DeleteValue(Name);
        else key.SetValue(Name, $"\"{Environment.ProcessPath}\"");
    }
}

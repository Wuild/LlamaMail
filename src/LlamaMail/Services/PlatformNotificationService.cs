using System.Diagnostics;
using Avalonia.Platform;

namespace LlamaMail.Services;

/// <summary>
/// Uses the desktop notification facility supplied by Linux and macOS.
/// Windows keeps its clickable notification-area implementation in the
/// Windows target because it can route a balloon click back to a message.
/// </summary>
public static class PlatformNotificationService
{
    public static bool Show(string title, string body)
    {
        try
        {
            if (OperatingSystem.IsLinux())
            {
                var startInfo = new ProcessStartInfo("notify-send")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                startInfo.ArgumentList.Add("--app-name=LlamaMail");
                startInfo.ArgumentList.Add(
                    $"--icon={GetLinuxNotificationIconPath()}");
                startInfo.ArgumentList.Add(title);
                startInfo.ArgumentList.Add(body);
                Process.Start(startInfo);
                return true;
            }

            if (OperatingSystem.IsMacOS())
            {
                var script =
                    $"display notification {ToAppleScriptString(body)} " +
                    $"with title {ToAppleScriptString(title)}";
                var startInfo = new ProcessStartInfo("osascript")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                startInfo.ArgumentList.Add("-e");
                startInfo.ArgumentList.Add(script);
                Process.Start(startInfo);
                return true;
            }
        }
        catch
        {
            // The desktop may not provide notify-send/osascript. Callers use
            // the return value to report that notifications are unavailable.
        }

        return false;
    }

    private static string GetLinuxNotificationIconPath()
    {
        var cacheDirectory = Path.Combine(
            Environment.GetFolderPath(
                Environment.SpecialFolder.LocalApplicationData),
            "LlamaMail",
            "notifications");
        Directory.CreateDirectory(cacheDirectory);
        var iconPath = Path.Combine(cacheDirectory, "llamamail.png");
        if (File.Exists(iconPath))
            return iconPath;

        using var source = AssetLoader.Open(
            new Uri("avares://LlamaMail/Assets/llama.png"));
        using var destination = File.Create(iconPath);
        source.CopyTo(destination);
        return iconPath;
    }

    private static string ToAppleScriptString(string value) =>
        $"\"{value
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal)
            .Replace("\r", "", StringComparison.Ordinal)
            .Replace("\n", "\\n", StringComparison.Ordinal)}\"";
}

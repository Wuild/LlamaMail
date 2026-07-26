using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security;
using LlamaMail.Infrastructure.Background;
using Microsoft.Win32;

namespace LlamaMail.Services;

public sealed class StartupRegistrationService(
    BackgroundJobRunner backgroundJobs,
    DebugLogService logs)
{
    private const string ApplicationName = "LlamaMail";
    private const string WindowsRunKey =
        @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string MacLaunchAgentName = "se.voracious.llamamail.plist";
    private readonly SemaphoreSlim _updateLock = new(1, 1);

    public Task SetEnabledAsync(
        bool enabled,
        CancellationToken cancellationToken = default) =>
        backgroundJobs.RunAsync(
            "startup-registration:update",
            async token =>
            {
                await _updateLock.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    if (OperatingSystem.IsWindows())
                        UpdateWindowsRegistration(enabled);
                    else if (OperatingSystem.IsMacOS())
                        UpdateMacRegistration(enabled);
                    else if (OperatingSystem.IsLinux())
                        UpdateLinuxRegistration(enabled);
                    else
                        throw new PlatformNotSupportedException(
                            "Starting automatically is not supported on this platform.");

                    logs.Write(
                        "APP",
                        "info",
                        "startup-registration",
                        enabled
                            ? "Enabled launch at sign in."
                            : "Disabled launch at sign in.");
                }
                finally
                {
                    _updateLock.Release();
                }
            },
            cancellationToken);

    [SupportedOSPlatform("windows")]
    private static void UpdateWindowsRegistration(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(WindowsRunKey);
        if (key is null)
            throw new InvalidOperationException(
                "Windows could not open the current user's startup settings.");

        if (enabled)
            key.SetValue(ApplicationName, BuildWindowsCommand());
        else
            key.DeleteValue(ApplicationName, throwOnMissingValue: false);
    }

    private static void UpdateLinuxRegistration(bool enabled)
    {
        var configurationDirectory =
            Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        if (string.IsNullOrWhiteSpace(configurationDirectory))
        {
            configurationDirectory = Path.Combine(
                Environment.GetFolderPath(
                    Environment.SpecialFolder.UserProfile),
                ".config");
        }

        var autostartDirectory = Path.Combine(
            configurationDirectory,
            "autostart");
        var registrationPath = Path.Combine(
            autostartDirectory,
            "llamamail.desktop");
        if (!enabled)
        {
            File.Delete(registrationPath);
            return;
        }

        Directory.CreateDirectory(autostartDirectory);
        // Inside an AppImage Environment.ProcessPath points at the temporary
        // mount. APPIMAGE is the stable path to the installed package.
        var executablePath =
            Environment.GetEnvironmentVariable("APPIMAGE") is
                { Length: > 0 } appImagePath
                ? appImagePath
                : GetExecutablePath();
        var escapedPath = executablePath
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal)
            .Replace("`", "\\`", StringComparison.Ordinal)
            .Replace("$", "\\$", StringComparison.Ordinal);
        File.WriteAllText(
            registrationPath,
            $"""
             [Desktop Entry]
             Type=Application
             Version=1.0
             Name=LlamaMail
             Comment=Start LlamaMail when signing in
             Exec="{escapedPath}"
             Terminal=false
             NoDisplay=true
             X-GNOME-Autostart-enabled=true
             
             """);
    }

    private static void UpdateMacRegistration(bool enabled)
    {
        var launchAgentsDirectory = Path.Combine(
            Environment.GetFolderPath(
                Environment.SpecialFolder.UserProfile),
            "Library",
            "LaunchAgents");
        var registrationPath = Path.Combine(
            launchAgentsDirectory,
            MacLaunchAgentName);
        if (!enabled)
        {
            File.Delete(registrationPath);
            return;
        }

        Directory.CreateDirectory(launchAgentsDirectory);
        var executablePath =
            SecurityElement.Escape(GetExecutablePath()) ??
            throw new InvalidOperationException(
                "The application path could not be encoded.");
        File.WriteAllText(
            registrationPath,
            $"""
             <?xml version="1.0" encoding="UTF-8"?>
             <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
             <plist version="1.0">
             <dict>
                 <key>Label</key>
                 <string>se.voracious.llamamail</string>
                 <key>ProgramArguments</key>
                 <array>
                     <string>{executablePath}</string>
                 </array>
                 <key>RunAtLoad</key>
                 <true/>
             </dict>
             </plist>
             
             """);
    }

    private static string BuildWindowsCommand()
    {
        var executablePath = GetExecutablePath();
        var assemblyPath =
            typeof(StartupRegistrationService).Assembly.Location;
        if (Path.GetExtension(executablePath)
                .Equals(".exe", StringComparison.OrdinalIgnoreCase) &&
            Path.GetFileNameWithoutExtension(executablePath)
                .Equals("dotnet", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(assemblyPath))
        {
            return $"{QuoteWindowsArgument(executablePath)} " +
                   QuoteWindowsArgument(assemblyPath);
        }

        return QuoteWindowsArgument(executablePath);
    }

    private static string GetExecutablePath() =>
        Environment.ProcessPath ??
        Process.GetCurrentProcess().MainModule?.FileName ??
        throw new InvalidOperationException(
            "The LlamaMail executable path could not be determined.");

    private static string QuoteWindowsArgument(string value) =>
        $"\"{value.Replace("\"", "\\\"", StringComparison.Ordinal)}\"";
}

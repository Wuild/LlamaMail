using System.Text.Json;
using LlamaMail.Infrastructure.Background;
using LlamaMail.Models;

namespace LlamaMail.Services;

public sealed class AppSettingsService(string settingsPath, BackgroundJobRunner backgroundJobs)
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    public AppSettings Current { get; private set; } = new();

    public Task<AppSettings> LoadAsync(CancellationToken cancellationToken = default) =>
        backgroundJobs.RunAsync(
            "settings:load",
            async token =>
            {
                if (!File.Exists(settingsPath))
                    return Current = new AppSettings();
                await using var stream = File.OpenRead(settingsPath);
                return Current = await JsonSerializer.DeserializeAsync<AppSettings>(stream, JsonOptions, token)
                                 ?? new AppSettings();
            },
            cancellationToken);

    public Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default) =>
        backgroundJobs.RunAsync(
            "settings:save",
            async token =>
            {
                Current = settings;
                var temporaryPath = settingsPath + ".tmp";
                await using (var stream = File.Create(temporaryPath))
                    await JsonSerializer.SerializeAsync(stream, settings, JsonOptions, token);
                File.Move(temporaryPath, settingsPath, true);
            },
            cancellationToken);
}

using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using LlamaMail.Models;

namespace LlamaMail.Views;

internal static class AttachmentActions
{
    public static async Task SaveAsAsync(
        Window owner,
        AppServices services,
        MailMessage message,
        MessageAttachment attachment)
    {
        var file = await owner.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Save attachment",
            SuggestedFileName = SanitizeFileName(attachment.FileNameDisplay)
        });
        if (file is null)
            return;

        await using var stream = await file.OpenWriteAsync();
        await services.MailSync.SaveAttachmentAsync(message.Id, attachment.Id, stream);
    }

    public static async Task OpenAsync(
        AppServices services,
        MailMessage message,
        MessageAttachment attachment)
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            "LlamaMail",
            "attachments",
            message.Id.ToString());
        Directory.CreateDirectory(directory);
        var path = Path.Combine(
            directory,
            $"{attachment.Id}-{SanitizeFileName(attachment.FileNameDisplay)}");
        await using (var stream = new FileStream(
                         path,
                         FileMode.Create,
                         FileAccess.Write,
                         FileShare.Read,
                         81920,
                         useAsync: true))
        {
            await services.MailSync.SaveAttachmentAsync(message.Id, attachment.Id, stream);
        }
        Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
    }

    private static string SanitizeFileName(string value)
    {
        foreach (var invalid in Path.GetInvalidFileNameChars())
            value = value.Replace(invalid, '_');
        return string.IsNullOrWhiteSpace(value) ? "attachment" : value;
    }
}

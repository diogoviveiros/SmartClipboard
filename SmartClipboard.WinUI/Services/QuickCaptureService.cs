using Microsoft.Extensions.DependencyInjection;
using SmartClipboard.Core;
using SmartClipboard.Core.Html;
using SmartClipboard.Core.Templates;

namespace SmartClipboard.WinUI.Services;

/// <summary>
/// Sequence-verified Quick-Capture (<c>Win + Alt + C</c>): copies the current
/// selection via synthetic <c>Ctrl + C</c>, confirms the clipboard actually
/// changed by polling <c>GetClipboardSequenceNumber()</c> (no blind sleeps),
/// inlines volatile local/temp images to base64, sanitizes the HTML, saves the
/// template, restores the user's prior clipboard, and reports via a floating
/// toast with Edit and Undo actions.
/// </summary>
public sealed class QuickCaptureService
{
    private const int SequencePollIntervalMs = 15;
    private const int SequenceTimeoutMs = 600;

    private readonly IServiceProvider _services;
    private readonly IWin32InputService _input;
    private readonly IClipboardSnapshotService _snapshots;
    private readonly ITemplateRepository _repository;
    private readonly HtmlSanitizationService _sanitizer;
    private readonly FloatingToastService _toasts;
    private readonly SettingsStore _settings;
    private readonly InlineImageInliner _inliner = new();
    private readonly CaptureClassificationService _classifier = new();

    public QuickCaptureService(
        IServiceProvider services,
        IWin32InputService input,
        IClipboardSnapshotService snapshots,
        ITemplateRepository repository,
        HtmlSanitizationService sanitizer,
        FloatingToastService toasts,
        SettingsStore settings)
    {
        _services = services;
        _input = input;
        _snapshots = snapshots;
        _repository = repository;
        _sanitizer = sanitizer;
        _toasts = toasts;
        _settings = settings;
    }

    /// <summary>Runs one full capture; safe to fire-and-forget from the hotkey handler.</summary>
    public async Task CaptureAsync(CancellationToken cancellationToken = default)
    {
        var settings = _settings.Load();
        var preserve = settings.ClipboardPreservationEnabled;
        var prior = preserve ? _snapshots.Capture() : null;

        var seqBefore = _input.GetClipboardSequenceNumber();
        await _input.SendCopyAsync(cancellationToken);

        var copiedFromSelection = false;
        var deadline = Environment.TickCount64 + SequenceTimeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (_input.GetClipboardSequenceNumber() != seqBefore)
            {
                copiedFromSelection = true;
                break;
            }

            await Task.Delay(SequencePollIntervalMs, cancellationToken);
        }

        var current = _snapshots.Capture();
        if (current is null || (string.IsNullOrWhiteSpace(current.Text) && string.IsNullOrWhiteSpace(current.Html)))
        {
            _toasts.Show("Nothing to capture", "Nothing was selected and the clipboard holds no text or HTML.");
            return;
        }

        var html = current.Html is { Length: > 0 } cfHtml ? CfHtmlFormatter.ExtractFragment(cfHtml) : null;
        if (!string.IsNullOrWhiteSpace(html))
        {
            // Outlook/Word signatures point at file:///.../Temp/ files that rot:
            // embed them as base64 data URIs, then strip active content.
            var inlined = _inliner.Inline(html);
            html = _sanitizer.Sanitize(inlined.Html);
        }

        var classification = _classifier.Classify(
            string.IsNullOrWhiteSpace(html) ? null : html,
            string.IsNullOrWhiteSpace(current.Text) ? null : current.Text);

        var record = new TemplateRecord
        {
            Title = classification.Title.Length > 0 ? classification.Title : "Quick capture",
            PasteMode = classification.Mode,
            HtmlBody = classification.Html,
            PlainTextBody = classification.PlainText,
            PlainTextPreview = FirstLine(classification.PlainText),
        };
        await _repository.UpsertAsync(record, cancellationToken);
        TemplateEditorWindow.NotifyTemplatesChanged(record);

        // The synthetic Ctrl + C overwrote the user's clipboard: give it back.
        // A "Saved from clipboard" fallback never modified it, so nothing to restore.
        if (copiedFromSelection && preserve)
        {
            _snapshots.RestoreNow(prior);
        }

        var id = record.Id;
        _toasts.Show(
            copiedFromSelection ? "Template captured" : "Saved from clipboard",
            $"\"{record.Title}\" was saved.",
            new ToastAction("Edit", () => _ = TemplateEditorWindow.EditTemplateAsync(_services, id)),
            new ToastAction("Undo", () => _ = UndoAsync(id)));
    }

    private async Task UndoAsync(string id)
    {
        await _repository.SoftDeleteAsync(id);
        _toasts.Show("Capture undone", "The captured template was deleted.");
    }

    private static string FirstLine(string text)
    {
        var line = text.Replace("\r", string.Empty).Split('\n').FirstOrDefault(l => l.Trim().Length > 0);
        return line?.Trim() ?? string.Empty;
    }
}

using SmartClipboard.Core;
using SmartClipboard.Core.Html;
using SmartClipboard.Core.Templates;
using SmartClipboard.Core.Variables;

namespace SmartClipboard.WinUI.Services;

/// <summary>
/// Full auto-paste pipeline invoked by the Template Picker / Fill Variables View:
/// snapshot the prior clipboard, write the multi-format payload
/// (<c>CF_HTML</c> + plain-text fallback, or plain text only for Plain Text
/// templates and <c>Shift + Enter</c>) excluded from Windows Clipboard History,
/// return focus to the recorded target window, inject <c>Ctrl + V</c>, and
/// schedule the delayed clipboard restoration.
/// </summary>
public sealed class AutoPasteService : IPasteExecutor
{
    private readonly IWin32InputService _input;
    private readonly IClipboardSnapshotService _snapshots;

    public AutoPasteService(IWin32InputService input, IClipboardSnapshotService snapshots)
    {
        _input = input;
        _snapshots = snapshots;
    }

    public async Task PasteAsync(
        nint targetHwnd,
        TemplateRecord template,
        SubstitutionResult resolved,
        bool forcePlainText,
        CancellationToken cancellationToken = default)
    {
        // Ensure no earlier delayed restore overwrites the newly selected template.
        _snapshots.CancelPendingRestore();

        var useHtml = !forcePlainText
            && template.PasteMode == PasteMode.RichTextHtml
            && !string.IsNullOrEmpty(resolved.ResolvedHtml);
        var cfHtml = useHtml ? CfHtmlFormatter.WrapFragment(resolved.ResolvedHtml) : null;

        // Win32 OpenClipboard/SetClipboardData works reliably even after the
        // Picker window hides (WinRT Clipboard.SetContentWithOptions silently
        // returns false when the calling app is not foreground).
        // The resolved selection stays on the clipboard so subsequent Ctrl + V
        // pastes also insert it.
        if (!Win32ClipboardWriter.WriteTemplate(cfHtml, resolved.ResolvedPlainText))
        {
            return;
        }

        await _input.SendPasteAsync(targetHwnd, cancellationToken).ConfigureAwait(false);
    }
}

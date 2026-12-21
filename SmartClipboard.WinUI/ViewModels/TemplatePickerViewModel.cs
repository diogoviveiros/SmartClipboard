using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Xaml;
using SmartClipboard.Core.Templates;
using SmartClipboard.Core.Variables;

namespace SmartClipboard.WinUI.ViewModels;

/// <summary>One Template Picker card: summary plus badge/badge/keycap/action display state.</summary>
public sealed partial class TemplateCardItem : ObservableObject
{
    public TemplateCardItem(TemplateSummary summary) => Summary = summary;

    public TemplateSummary Summary { get; }

    public string Id => Summary.Id;

    public string Title => Summary.Title;

    public string Preview => Summary.PlainTextPreview;

    public bool HasVariableBadge => Summary.EnableVariables && Summary.VariableCount > 0;

    public string VariableBadge => Summary.VariableCount.ToString();

    public Visibility VariableBadgeVisibility => HasVariableBadge ? Visibility.Visible : Visibility.Collapsed;

    public string ModeGlyph => Summary.PasteMode == PasteMode.PlainTextCode ? "\uE943" : "\uE77F";

    public string ModeTooltip => Summary.PasteMode == PasteMode.PlainTextCode ? "Plain Text" : "Rich Text";

    /// <summary>Revealed on hover or keyboard focus; hidden at rest (card spec).</summary>
    [ObservableProperty]
    private double actionsOpacity;

    /// <summary>Prevents hidden action buttons from intercepting card clicks.</summary>
    [ObservableProperty]
    private bool actionsHitTestVisible;

    /// <summary>1–9 keycap shown while Ctrl is held; maps to the visible top 9 cards.</summary>
    [ObservableProperty]
    private string keycapText = "";

    [ObservableProperty]
    private Visibility keycapVisibility = Visibility.Collapsed;
}

/// <summary>
/// All Template Picker list logic: fuzzy search + tag filtering through
/// <see cref="TemplateSearchService"/>, pinned/unpinned sections, activation
/// (paste vs. Fill Variables routing), pin/duplicate/delete with Undo, and
/// drag/keyboard reordering persisted through <see cref="ITemplateRepository"/>.
/// </summary>
public sealed partial class TemplatePickerViewModel : ObservableObject
{
    private readonly ITemplateRepository _repository;
    private readonly SystemMacroResolver _macroResolver;
    private List<TemplateSummary> _all = new();

    public ObservableCollection<TemplateCardItem> PinnedItems { get; } = new();

    public ObservableCollection<TemplateCardItem> UnpinnedItems { get; } = new();

    [ObservableProperty]
    private string query = "";

    [ObservableProperty]
    private string selectedTag = TemplateSearchService.AllTag;

    /// <summary>Template resolved with no user input; paste it now.</summary>
    public event Action<TemplateRecord, SubstitutionResult, bool>? PasteRequested;

    /// <summary>Template has user variables; slide to the Fill Variables View.</summary>
    public event Action<TemplateRecord, bool>? FillVariablesRequested;

    /// <summary>Open the Template Editor for this template id.</summary>
    public event Action<string>? EditRequested;

    /// <summary>Soft-deleted; the window shows the Undo toast and calls <see cref="RestoreAsync"/>.</summary>
    public event Action<string, string>? DeleteRequested;

    public TemplatePickerViewModel(ITemplateRepository repository, SystemMacroResolver? macroResolver = null)
    {
        _repository = repository;
        _macroResolver = macroResolver ?? new SystemMacroResolver();
    }

    /// <summary>Visible cards in activation order: pinned section first, then unpinned.</summary>
    public List<TemplateCardItem> VisibleCards => PinnedItems.Concat(UnpinnedItems).ToList();

    public IReadOnlyList<string> Tags { get; private set; } = new[] { TemplateSearchService.AllTag };

    public async Task LoadAsync()
    {
        _all = (await _repository.GetSummariesAsync()).ToList();
        Tags = new[] { TemplateSearchService.AllTag }
            .Concat(TemplateSearchService.CollectTags(_all))
            .ToList();
        Refresh();
    }

    public void Refresh()
    {
        var matches = TemplateSearchService.Search(_all, Query, SelectedTag);
        Rebuild(PinnedItems, matches.Where(t => t.IsPinned));
        Rebuild(UnpinnedItems, matches.Where(t => !t.IsPinned));
    }

    partial void OnQueryChanged(string value) => Refresh();

    partial void OnSelectedTagChanged(string value) => Refresh();

    /// <summary>
    /// Enter / Ctrl+1..9 activation: templates with user variables slide to the
    /// Fill Variables View; everything else resolves macros and pastes immediately.
    /// </summary>
    public async Task ActivateAsync(TemplateCardItem card, bool forcePlainText)
    {
        var record = await _repository.GetByIdAsync(card.Id);
        if (record is null)
        {
            await LoadAsync(); // deleted elsewhere: resync the list
            return;
        }

        if (VariableParser.ExtractVariables(record).RequiresUserInput
            || VariableSubstitutor.CountClipboardPlaceholders(record) > 0)
        {
            FillVariablesRequested?.Invoke(record, forcePlainText);
            return;
        }

        var resolved = VariableSubstitutor.Resolve(record, new Dictionary<string, string?>(), _macroResolver);
        PasteRequested?.Invoke(record, resolved, forcePlainText);
    }

    public async Task TogglePinAsync(TemplateCardItem card)
    {
        var record = await _repository.GetByIdAsync(card.Id);
        if (record is null)
        {
            return;
        }

        record.IsPinned = !record.IsPinned;
        await _repository.UpsertAsync(record);
        await LoadAsync();
    }

    public async Task<string?> DuplicateAsync(TemplateCardItem card)
    {
        var record = await _repository.GetByIdAsync(card.Id);
        if (record is null)
        {
            return null;
        }

        var copy = Clone(record);
        copy.Id = Guid.NewGuid().ToString("N");
        copy.Title = $"{record.Title} (copy)";
        copy.IsPinned = false;
        copy.SortOrder = _all.Count == 0 ? 0 : _all.Max(t => t.SortOrder) + 1;
        copy.CreatedUtc = DateTimeOffset.UtcNow;
        copy.UpdatedUtc = DateTimeOffset.UtcNow;
        await _repository.UpsertAsync(copy);
        await LoadAsync();
        return copy.Id;
    }

    public async Task DeleteAsync(TemplateCardItem card)
    {
        await _repository.SoftDeleteAsync(card.Id);
        _all.RemoveAll(t => t.Id == card.Id);
        Refresh();
        DeleteRequested?.Invoke(card.Id, card.Title);
    }

    /// <summary>Undo target for the delete toast.</summary>
    public async Task RestoreAsync(string id)
    {
        await _repository.RestoreAsync(id);
        await LoadAsync();
    }

    public async Task EditAsync(TemplateCardItem card) => EditRequested?.Invoke(card.Id);

    /// <summary>
    /// Alt + Up/Down: swap within the card's own section and persist the new
    /// order (ReorderAsync numbers pinned and unpinned groups independently).
    /// </summary>
    public async Task<bool> MoveWithinSectionAsync(TemplateCardItem card, bool up)
    {
        var section = card.Summary.IsPinned ? PinnedItems : UnpinnedItems;
        var index = section.IndexOf(card);
        var target = up ? index - 1 : index + 1;
        if (index < 0 || target < 0 || target >= section.Count)
        {
            return false;
        }

        section.Move(index, target);
        await PersistSectionOrderAsync(card.Summary.IsPinned);
        return true;
    }

    /// <summary>Persist the current visual order of one section after drag-drop.</summary>
    public async Task PersistSectionOrderAsync(bool pinnedSection)
    {
        var ids = (pinnedSection ? PinnedItems : UnpinnedItems).Select(c => c.Id).ToList();
        await _repository.ReorderAsync(ids);
        await LoadAsync();
    }

    /// <summary>Re-locate a card by id after a refresh (keyboard focus restore).</summary>
    public TemplateCardItem? FindCard(string id) =>
        PinnedItems.FirstOrDefault(c => c.Id == id) ?? UnpinnedItems.FirstOrDefault(c => c.Id == id);

    /// <summary>Show 1–9 keycaps on the visible top 9 cards while Ctrl is held.</summary>
    public void SetKeycapsVisible(bool visible)
    {
        var cards = VisibleCards;
        for (var i = 0; i < cards.Count; i++)
        {
            cards[i].KeycapVisibility = visible && i < 9 ? Visibility.Visible : Visibility.Collapsed;
            cards[i].KeycapText = i < 9 ? (i + 1).ToString() : "";
        }
    }

    private static void Rebuild(ObservableCollection<TemplateCardItem> target, IEnumerable<TemplateSummary> items)
    {
        target.Clear();
        foreach (var summary in items)
        {
            target.Add(new TemplateCardItem(summary));
        }
    }

    private static TemplateRecord Clone(TemplateRecord source) => new()
    {
        Title = source.Title,
        Tags = source.Tags.ToList(),
        PasteMode = source.PasteMode,
        EnableVariables = source.EnableVariables,
        PlainTextPreview = source.PlainTextPreview,
        PlainTextBody = source.PlainTextBody,
        HtmlBody = source.HtmlBody,
        Variables = source.Variables.Select(v => new VariableDefinition
        {
            Name = v.Name,
            Label = v.Label,
            DefaultValue = v.DefaultValue,
            FieldType = v.FieldType,
            Choices = v.Choices.ToList(),
            IsRequired = v.IsRequired,
        }).ToList(),
        IsPinned = source.IsPinned,
        SortOrder = source.SortOrder,
    };
}

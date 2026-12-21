using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;
using SmartClipboard.Core.Templates;
using SmartClipboard.WinUI.ViewModels;
using Windows.System;
using Windows.UI.Core;

namespace SmartClipboard.WinUI;

/// <summary>
/// Template Picker list view: auto-focused fuzzy search, single-select tag bar,
/// Pinned/Unpinned card sections (drag + Alt + ↑/↓ reordering), card actions
/// (Pin / Edit / More → Duplicate, Undo-backed Delete), utility footer, and the
/// keyboard-first accelerators (↑/↓, Enter, Shift + Enter, Ctrl + 1..9 with
/// Ctrl-hold keycaps, Ctrl + E).
/// </summary>
public sealed partial class PickerListPage : Page
{
    private IServiceProvider _services = null!;
    private TemplatePickerWindow _window = null!;
    private TemplatePickerViewModel _viewModel = null!;
    private bool _suppressTagEvents;

    public PickerListPage() => InitializeComponent();

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        var context = (PickerPageContext)e.Parameter;
        _services = context.Services;
        _window = context.Window;

        if (_viewModel is null)
        {
            // Built once per page instance: GoBack re-enters OnNavigatedTo and
            // must keep the live search query and tag selection intact.
            _viewModel = new TemplatePickerViewModel(_services.GetRequiredService<ITemplateRepository>());

            SearchBox.TextChanged += (_, _) => _viewModel.Query = SearchBox.Text;
            TagBar.SelectionChanged += OnTagBarSelectionChanged;
            WireList(PinnedList, pinned: true);
            WireList(UnpinnedList, pinned: false);

            _viewModel.PasteRequested += (record, resolved, forcePlainText) =>
                _window.PasteResolvedAsync(record, resolved, forcePlainText);
            _viewModel.FillVariablesRequested += (record, forcePlainText) =>
                _window.ShowFillVariables(record, forcePlainText);
            _viewModel.EditRequested += id => _ = TemplateEditorWindow.EditTemplateAsync(_services, id);
            _viewModel.DeleteRequested += (id, title) =>
                _window.ShowDeleteUndoToast(title, () => _ = _viewModel.RestoreAsync(id));

            NewTemplateButton.Click += (_, _) => TemplateEditorWindow.OpenNew(_services);
            SettingsButton.Click += (_, _) => SettingsWindow.OpenOrCreate(_services);
            PinFlyoutToggle.Checked += (_, _) => _window.IsFlyoutPinned = true;
            PinFlyoutToggle.Unchecked += (_, _) => _window.IsFlyoutPinned = false;

            PreviewKeyDown += OnPagePreviewKeyDown;
            KeyUp += OnPageKeyUp;

            _window.ListShown += OnWindowShown;
            TemplateEditorWindow.TemplatesChanged += OnTemplatesChanged;
            Unloaded += (_, _) =>
            {
                _window.ListShown -= OnWindowShown;
                TemplateEditorWindow.TemplatesChanged -= OnTemplatesChanged;
            };
        }

        PinFlyoutToggle.IsChecked = _window.IsFlyoutPinned;
        _ = RefreshKeepSelectionAsync();
    }

    public void FocusSearch() => SearchBox.Focus(FocusState.Pointer);

    private async void OnWindowShown()
    {
        var selectedId = SelectedCard?.Id;
        await _viewModel.LoadAsync();
        RebuildTagBar();
        RestoreSelection(selectedId);
        FocusSearch();
    }

    private async void OnTemplatesChanged(TemplateRecord _) => await RefreshKeepSelectionAsync();

    private async Task RefreshKeepSelectionAsync()
    {
        var selectedId = SelectedCard?.Id;
        await _viewModel.LoadAsync();
        RestoreSelection(selectedId);
    }

    // ------------------------------------------------------------------
    // Sections, tags, selection
    // ------------------------------------------------------------------

    private TemplateCardItem? SelectedCard =>
        (PinnedList.SelectedItem ?? UnpinnedList.SelectedItem) as TemplateCardItem;

    private void WireList(ListView list, bool pinned)
    {
        list.ItemsSource = pinned ? _viewModel.PinnedItems : _viewModel.UnpinnedItems;
        list.ItemClick += (_, e) =>
        {
            if (e.ClickedItem is TemplateCardItem card)
            {
                _ = _viewModel.ActivateAsync(card, forcePlainText: false);
            }
        };
        list.SelectionChanged += (_, _) => UpdateActionsVisibility();
    }

    private void RebuildTagBar()
    {
        _suppressTagEvents = true;
        TagBar.Items.Clear();
        foreach (var tag in _viewModel.Tags)
        {
            TagBar.Items.Add(new SelectorBarItem { Text = tag });
        }

        var selected = TagBar.Items
            .OfType<SelectorBarItem>()
            .FirstOrDefault(item => string.Equals(item.Text, _viewModel.SelectedTag, StringComparison.OrdinalIgnoreCase))
            ?? TagBar.Items.FirstOrDefault();
        if (selected is not null)
        {
            selected.IsSelected = true;
        }

        _suppressTagEvents = false;
    }

    private void OnTagBarSelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (_suppressTagEvents)
        {
            return;
        }

        _viewModel.SelectedTag = sender.SelectedItem?.Text
            ?? TemplateSearchService.AllTag;
    }

    private void RestoreSelection(string? id)
    {
        var card = (id is null ? null : _viewModel.FindCard(id))
            ?? _viewModel.VisibleCards.FirstOrDefault(); // top match pre-selected for Enter
        if (card is null)
        {
            PinnedList.SelectedItem = null;
            UnpinnedList.SelectedItem = null;
            return;
        }

        var list = card.Summary.IsPinned ? PinnedList : UnpinnedList;
        (list == PinnedList ? UnpinnedList : PinnedList).SelectedItem = null;
        list.SelectedItem = card;
        list.ScrollIntoView(card);
        UpdateActionsVisibility();
    }

    private void MoveSelection(bool up)
    {
        var cards = _viewModel.VisibleCards;
        if (cards.Count == 0)
        {
            return;
        }

        var current = SelectedCard;
        var index = current is null ? -1 : cards.IndexOf(current);
        index = up ? Math.Max(index - 1, 0) : Math.Min(index + 1, cards.Count - 1);

        var card = cards[index];
        var list = card.Summary.IsPinned ? PinnedList : UnpinnedList;
        (list == PinnedList ? UnpinnedList : PinnedList).SelectedItem = null;
        list.SelectedItem = card;
        list.ScrollIntoView(card);
        UpdateActionsVisibility();
    }

    private void UpdateActionsVisibility()
    {
        var selected = SelectedCard;
        foreach (var card in _viewModel.VisibleCards)
        {
            card.ActionsOpacity = ReferenceEquals(card, selected) ? 1 : 0;
        }
    }

    // ------------------------------------------------------------------
    // Card actions
    // ------------------------------------------------------------------

    private static TemplateCardItem? CardOf(object sender) =>
        (sender as FrameworkElement)?.DataContext as TemplateCardItem;

    private void OnPinClick(object sender, RoutedEventArgs e)
    {
        if (CardOf(sender) is { } card)
        {
            _ = _viewModel.TogglePinAsync(card);
        }
    }

    private void OnEditClick(object sender, RoutedEventArgs e)
    {
        if (CardOf(sender) is { } card)
        {
            _ = _viewModel.EditAsync(card);
        }
    }

    private void OnDuplicateClick(object sender, RoutedEventArgs e)
    {
        if (CardOf(sender) is { } card)
        {
            _ = _viewModel.DuplicateAsync(card);
        }
    }

    private void OnDeleteClick(object sender, RoutedEventArgs e)
    {
        if (CardOf(sender) is { } card)
        {
            _ = _viewModel.DeleteAsync(card);
        }
    }

    // ------------------------------------------------------------------
    // Keyboard accelerators
    // ------------------------------------------------------------------

    private async void OnPagePreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        switch (e.Key)
        {
            case VirtualKey.Control:
                _viewModel.SetKeycapsVisible(true);
                return;

            case VirtualKey.Up:
            case VirtualKey.Down:
                e.Handled = true;
                if (IsKeyDown(VirtualKey.Menu))
                {
                    if (SelectedCard is { } moved)
                    {
                        var up = e.Key == VirtualKey.Up;
                        if (await _viewModel.MoveWithinSectionAsync(moved, up))
                        {
                            RestoreSelection(moved.Id);
                        }
                    }
                }
                else
                {
                    MoveSelection(e.Key == VirtualKey.Up);
                }

                return;

            case VirtualKey.Enter:
                if (SelectedCard is { } activated)
                {
                    e.Handled = true;
                    await _viewModel.ActivateAsync(activated, IsKeyDown(VirtualKey.Shift));
                }

                return;

            case VirtualKey.E:
                if (IsKeyDown(VirtualKey.Control) && SelectedCard is { } edited)
                {
                    e.Handled = true;
                    await _viewModel.EditAsync(edited);
                }

                return;

            default:
                var slot = DigitSlot(e.Key);
                if (slot is not null && IsKeyDown(VirtualKey.Control))
                {
                    var cards = _viewModel.VisibleCards;
                    if (slot.Value < cards.Count)
                    {
                        e.Handled = true;
                        await _viewModel.ActivateAsync(cards[slot.Value], forcePlainText: false);
                    }
                }

                return;
        }
    }

    private static bool IsKeyDown(VirtualKey key) =>
        (InputKeyboardSource.GetKeyStateForCurrentThread(key) & CoreVirtualKeyStates.Down) == CoreVirtualKeyStates.Down;

    private void OnPageKeyUp(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Control)
        {
            _viewModel.SetKeycapsVisible(false);
        }
    }

    /// <summary>0-based slot for Ctrl + 1..9 (main row or numpad), null for other keys.</summary>
    private static int? DigitSlot(VirtualKey key) => key switch
    {
        >= VirtualKey.Number1 and <= VirtualKey.Number9 => key - VirtualKey.Number1,
        >= VirtualKey.NumberPad1 and <= VirtualKey.NumberPad9 => key - VirtualKey.NumberPad1,
        _ => null,
    };
}

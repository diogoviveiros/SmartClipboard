using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using SmartClipboard.Core.Variables;
using SmartClipboard.WinUI.ViewModels;
using Windows.System;
using Windows.UI;
using Windows.UI.Core;

namespace SmartClipboard.WinUI;

/// <summary>
/// In-place Fill Variables View (replaces the legacy modal dialog): typed inputs
/// per variable pre-filled with defaults, inline Required validation, Tab /
/// Enter / Ctrl + Enter submission honoring the plain-text force flag, and a
/// collapsible native Live Preview with highlighted substituted runs.
/// </summary>
public sealed partial class FillVariablesPage : Page
{
    private readonly Dictionary<VariableFieldViewModel, TextBlock> _errorLabels = new();
    private readonly Dictionary<VariableFieldViewModel, Control> _controls = new();

    private TemplatePickerWindow _window = null!;
    private FillVariablesViewModel _viewModel = null!;
    private TextBox? _lastSingleLineBox;
    private SolidColorBrush? _accentBrush;

    public FillVariablesPage() => InitializeComponent();

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        var nav = (TemplatePickerWindow.PairNavArg)e.Parameter;
        _window = nav.Context.Window;
        _viewModel = new FillVariablesViewModel(
            nav.Fill.Record,
            nav.Fill.ForcePlainText,
            nav.Context.Services.GetRequiredService<SystemMacroResolver>());

        PageTitle.Text = _viewModel.Title;
        _accentBrush = new SolidColorBrush((Color)Application.Current.Resources["SystemAccentColor"]);

        BuildFields();

        BackButton.Click += (_, _) => _window.ShowList();
        PreviewKeyDown += OnPagePreviewKeyDown;

        // First field auto-focused per the inline-fill-variables spec.
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_controls.Values.FirstOrDefault() is TextBox firstBox)
            {
                firstBox.Focus(FocusState.Programmatic);
                firstBox.SelectAll();
            }
            else if (_controls.Values.FirstOrDefault() is ComboBox firstCombo)
            {
                firstCombo.Focus(FocusState.Programmatic);
            }
        });
    }

    // ------------------------------------------------------------------
    // Field generation
    // ------------------------------------------------------------------

    private void BuildFields()
    {
        FieldsPanel.Children.Clear();
        _errorLabels.Clear();
        _controls.Clear();
        _lastSingleLineBox = null;

        foreach (var field in _viewModel.Fields)
        {
            Control control = field.IsDropdown
                ? BuildDropdown(field)
                : field.IsMultiLine
                    ? BuildMultiLine(field)
                    : BuildSingleLine(field);

            var error = new TextBlock
            {
                Text = field.ErrorText,
                FontSize = 12,
                Visibility = Visibility.Collapsed,
                Foreground = (SolidColorBrush)Application.Current.Resources[
                    "SystemControlErrorTextForegroundBrush"],
            };
            field.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(VariableFieldViewModel.HasError))
                {
                    error.Visibility = field.HasError ? Visibility.Visible : Visibility.Collapsed;
                }
            };

            _errorLabels[field] = error;
            _controls[field] = control;
            FieldsPanel.Children.Add(control);
            FieldsPanel.Children.Add(error);
        }
    }

    private TextBox BuildSingleLine(VariableFieldViewModel field)
    {
        var box = new TextBox
        {
            Header = field.IsRequired ? $"{field.Label} (Required)" : field.Label,
            Text = field.DefaultValue,
        };
        box.GotFocus += (_, _) => box.SelectAll();
        box.TextChanged += (_, _) =>
        {
            field.Text = box.Text;
            _viewModel.ClearError(field);
            UpdatePreviewIfOpen();
        };
        box.PreviewKeyDown += (_, e) =>
        {
            // Enter submits only from the final single-line field; Ctrl + Enter
            // submits from anywhere (handled at page level).
            if (ReferenceEquals(box, _lastSingleLineBox)
                && e.Key == VirtualKey.Enter
                && !IsKeyDown(VirtualKey.Control)
                && !IsKeyDown(VirtualKey.Shift))
            {
                e.Handled = true;
                Submit();
            }
        };
        _lastSingleLineBox = box;
        return box;
    }

    private TextBox BuildMultiLine(VariableFieldViewModel field)
    {
        var box = new TextBox
        {
            Header = field.IsRequired ? $"{field.Label} (Required)" : field.Label,
            Text = field.DefaultValue,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MinHeight = 72,
        };
        box.TextChanged += (_, _) =>
        {
            field.Text = box.Text;
            _viewModel.ClearError(field);
            UpdatePreviewIfOpen();
        };
        return box;
    }

    private ComboBox BuildDropdown(VariableFieldViewModel field)
    {
        var combo = new ComboBox
        {
            Header = field.IsRequired ? $"{field.Label} (Required)" : field.Label,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = field.Choices,
            SelectedIndex = field.SelectedChoiceIndex,
        };
        combo.SelectionChanged += (_, _) =>
        {
            field.SelectedChoiceIndex = combo.SelectedIndex;
            _viewModel.ClearError(field);
            UpdatePreviewIfOpen();
        };
        return combo;
    }

    // ------------------------------------------------------------------
    // Submission
    // ------------------------------------------------------------------

    private static bool IsKeyDown(VirtualKey key) =>
        (InputKeyboardSource.GetKeyStateForCurrentThread(key) & CoreVirtualKeyStates.Down) == CoreVirtualKeyStates.Down;

    private void OnPagePreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter && IsKeyDown(VirtualKey.Control))
        {
            e.Handled = true;
            Submit();
        }
    }

    private void OnPasteClick(object sender, RoutedEventArgs e) => Submit();

    private void Submit()
    {
        if (!_viewModel.Validate())
        {
            var firstInvalid = _viewModel.Fields.FirstOrDefault(f => f.HasError);
            if (firstInvalid is not null && _controls.TryGetValue(firstInvalid, out var control))
            {
                (control as TextBox)?.Focus(FocusState.Programmatic);
                (control as ComboBox)?.Focus(FocusState.Programmatic);
            }

            return;
        }

        _window.PasteResolvedAsync(_viewModel.Record, _viewModel.Resolve(), _viewModel.ForcePlainText);
    }

    // ------------------------------------------------------------------
    // Live preview
    // ------------------------------------------------------------------

    private void OnPreviewExpanded(Expander sender, ExpanderExpandingEventArgs e) => UpdatePreview();

    private void UpdatePreviewIfOpen()
    {
        if (PreviewExpander.IsExpanded)
        {
            UpdatePreview();
        }
    }

    private void UpdatePreview()
    {
        var paragraph = new Paragraph();
        foreach (var segment in _viewModel.BuildLivePreviewSegments())
        {
            var substituted = segment.Kind == PreviewSegmentKind.Substituted;
            var lines = segment.Text.Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                if (i > 0)
                {
                    paragraph.Inlines.Add(new LineBreak());
                }

                var run = new Run { Text = lines[i].TrimEnd('\r') };
                if (substituted)
                {
                    run.FontWeight = FontWeights.SemiBold;
                    run.Foreground = _accentBrush;
                }

                paragraph.Inlines.Add(run);
            }
        }

        PreviewBox.Blocks.Clear();
        PreviewBox.Blocks.Add(paragraph);
    }
}

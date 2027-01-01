using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.TranscriptTab.ViewModels;
using Beutl.Editor.Services;
using Beutl.Language;
using Beutl.Speech;
using Beutl.Speech.Editing;
using FluentAvalonia.UI.Controls;
using FluentIcons.Avalonia.Fluent;
using Microsoft.Extensions.DependencyInjection;
using Icon = FluentIcons.Common.Icon;

namespace Beutl.Editor.Components.TranscriptTab.Views;

public sealed partial class TranscriptTabView : UserControl
{
    private const double Megabyte = 1000 * 1000;
    private TranscriptTabViewModel? _viewModel;
    private readonly CaptionTemplateChooser _templates = new();
    private bool _isSelecting;
    private bool _isCorrecting;

    public TranscriptTabView()
    {
        InitializeComponent();
        TextList.ItemTemplate = new FuncDataTemplate<TranscriptParagraph>(
            (_, _) => _viewModel == null ? null : new TranscriptParagraphView { ViewModel = _viewModel });
        TextPanel.AddHandler(PointerPressedEvent, OnTextPressed, RoutingStrategies.Bubble);
        TextPanel.AddHandler(PointerMovedEvent, OnTextMoved, RoutingStrategies.Bubble);
        TextPanel.AddHandler(PointerReleasedEvent, (_, _) => _isSelecting = false, RoutingStrategies.Bubble);
        // Before the scroll viewer, which scrolls with the arrow keys.
        Scroll.AddHandler(KeyDownEvent, OnTextKeyDown, RoutingStrategies.Tunnel);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        Follow(IsAttachedToVisualTree() ? DataContext as TranscriptTabViewModel : null);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Follow(DataContext as TranscriptTabViewModel);
    }

    // The tab makes another view when it is shown again, and its view model outlives this one.
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        EndCorrection(keeps: true, returnsFocus: false);
        Follow(null);
        base.OnDetachedFromVisualTree(e);
    }

    private bool IsAttachedToVisualTree() => TopLevel.GetTopLevel(this) != null;

    private void Follow(TranscriptTabViewModel? model)
    {
        if (_viewModel == model)
            return;
        if (_viewModel != null)
        {
            _viewModel.TextChanged -= UpdateText;
            _viewModel.MarksChanged -= UpdateMarks;
            _viewModel.StateChanged -= UpdateState;
        }

        _viewModel = model;
        if (_viewModel == null)
            return;
        _viewModel.TextChanged += UpdateText;
        _viewModel.MarksChanged += UpdateMarks;
        _viewModel.StateChanged += UpdateState;
        SearchBox.Text = _viewModel.SearchText;
        UpdateText();
        UpdateState();
    }

    private void UpdateText()
    {
        // The words that are being corrected may still be there, as when only more text has come in.
        if (_isCorrecting && !_viewModel!.CanCorrect)
            EndCorrection(keeps: false, returnsFocus: true);
        TextList.ItemsSource = _viewModel!.Paragraphs;
        UpdateMarks();
    }

    private void UpdateMarks()
    {
        if (_viewModel is not { } model)
            return;
        SetGroup(FillersButton, FillersCount, Strings.Transcript_Fillers, model.Fillers.Count(), TranscriptGroup.Fillers);
        SetGroup(SilencesButton, SilencesCount, Strings.Transcript_Silences, model.Silences.Count(), TranscriptGroup.Silences);
        ToolTip.SetTip(SilencesButton, string.Format(Strings.Transcript_Silences_Tip, (model.Breath * 2).ToString("0.##")));
        UpdateFoot();
        if (model.Playing is { } playing && model.GetService<IPreviewPlayer>()?.IsPlaying.Value == true)
            BringIntoView(playing);

        void SetGroup(ToggleButton button, TextBlock number, string name, int count, TranscriptGroup group)
        {
            number.Text = count.ToString();
            AutomationProperties.SetName(button, $"{name} {count}");
            button.IsChecked = model.SelectedGroup == group;
            button.IsEnabled = count > 0;
        }
    }

    private void UpdateState()
    {
        if (_viewModel is not { } model)
            return;
        bool hasText = model.State == TranscriptTabState.Text;
        Bar.IsVisible = Scroll.IsVisible = Foot.IsVisible = hasText;
        Empty.IsVisible = !hasText && model.State != TranscriptTabState.Loading;
        bool hasFailed = model.HasFailedDownload;
        Missing.IsVisible = hasText && (model.HasMissing || hasFailed);
        MissingText.Text = hasFailed ? Strings.Transcript_DownloadFailed
            : string.Format(Strings.Transcript_NotHeard, TranscriptParagraphView.Format(model.Timeline.MissingSeconds));
        MissingButton.IsVisible = !hasFailed;
        RetryButton.IsVisible = hasFailed;
        string language = SpeechLanguages.GetName(model.Language);
        MissingButton.Content = string.Format(Strings.Transcript_TranscribeIn, language);
        SpeechModelStatus download = model.ModelStatus;
        double megabytes = Math.Round(download.BytesTotal / Megabyte);
        DownloadBar.IsVisible = model.State == TranscriptTabState.Downloading;
        DownloadBar.Value = download.BytesTotal > 0 ? (double)download.BytesDone / download.BytesTotal : 0;
        (EmptyText.Title, EmptyText.Description) = model.State switch
        {
            TranscriptTabState.Unavailable => (Strings.Transcript_Unavailable, Strings.Transcript_Unavailable_Description),
            TranscriptTabState.NoSound => (Strings.Transcript_NoSound, Strings.Transcript_NoSound_Description),
            TranscriptTabState.Downloading => (Strings.Transcript_Downloading, $"{Math.Round(download.BytesDone / Megabyte)} / {megabytes} MB"),
            TranscriptTabState.Failed => (Strings.Transcript_DownloadFailed, Strings.Transcript_DownloadFailed_Description),
            _ => (Strings.Transcript_Empty, download.State == SpeechModelState.Ready
                ? Strings.Transcript_Empty_Description
                : $"{Strings.Transcript_Empty_Description}\n{string.Format(Strings.Transcript_ModelSize, Math.Round(megabytes / 10) * 10)}"),
        };
        bool isFirst = model.State == TranscriptTabState.Empty;
        TargetText.IsVisible = FirstButton.IsVisible = isFirst;
        if (isFirst)
            UpdateOptions(model, language);
        else
            FirstButton.Flyout?.Hide();
        EmptyButton.IsVisible = model.State == TranscriptTabState.Failed || (model.State == TranscriptTabState.Downloading && model.IsDownloading);
        EmptyButton.Classes.Set("accent", model.State != TranscriptTabState.Downloading);
        EmptyButton.Content = model.State == TranscriptTabState.Downloading ? Strings.Cancel : ComponentStrings.Retry;
        UpdateFoot();
    }

    private void UpdateOptions(TranscriptTabViewModel model, string language)
    {
        LanguageText.Text = language;
        // With sound on one layer there is only the language to choose.
        LayerOptions.IsVisible = model.SoundLayers.Count > 1;
        if (!LayerOptions.IsVisible)
        {
            TargetText.Text = string.Format(Strings.Transcript_TargetLanguage, language);
            FirstButton.Classes.Set("primaryDisabled", false);
            return;
        }

        string[] wanted = [.. model.SoundLayers.Where(model.IsWanted).Select(model.GetLayerLabel)];
        TargetText.Text = string.Format(Strings.Transcript_Target, wanted.Length == model.SoundLayers.Count ? Strings.Transcript_AllLayers : wanted switch
        {
            [] => Strings.Transcript_NoLayer,
            [var one] => one,
            [var one, var two] => string.Format(Strings.Transcript_TwoLayers, one, two),
            [var one, var two, ..] => string.Format(Strings.Transcript_MoreLayers, one, two, wanted.Length - 2),
        }) + $" ・ {language}";
        FirstButton.Classes.Set("primaryDisabled", wanted.Length == 0);
        AllLayersBox.IsChecked = wanted.Length == model.SoundLayers.Count ? true : wanted.Length == 0 ? false : null;
        foreach (CheckBox box in LayerBoxes.Children.OfType<CheckBox>())
            box.IsChecked = model.IsWanted((int)box.Tag!);
    }

    private void OnOptionsOpening(object? sender, EventArgs e)
    {
        ShowLanguages(false);
        LayerBoxes.Children.Clear();
        if (_viewModel is not { } model)
            return;
        foreach (int layer in model.SoundLayers)
        {
            var box = new CheckBox
            {
                Tag = layer,
                IsChecked = model.IsWanted(layer),
                Content = new TextBlock { Text = model.GetLayerLabel(layer), MaxWidth = 240, TextTrimming = TextTrimming.CharacterEllipsis },
            };
            box.Click += (_, _) => _viewModel?.ChooseLayer(layer);
            LayerBoxes.Children.Add(box);
        }
    }

    private void OnAllLayersClick(object? sender, RoutedEventArgs e) => _viewModel?.ChooseLayer(null);

    private void OnLanguageButtonClick(object? sender, RoutedEventArgs e) => ShowLanguages(true);

    // In the place of the other options. The one that is chosen closes them all.
    private void ShowLanguages(bool shows)
    {
        Options.IsVisible = !shows;
        Languages.IsVisible = shows;
        LanguageList.Children.Clear();
        if (!shows || _viewModel is not { } model)
            return;
        foreach (string language in SpeechLanguages.Offered)
        {
            bool isChosen = language == model.Language;
            string name = SpeechLanguages.GetName(language);
            var button = new Button
            {
                Tag = language,
                Theme = (ControlTheme)this.FindResource("CompactFlyoutItemButtonTheme")!,
                Padding = new Thickness(12, 0),
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 8,
                    Children =
                    {
                        new FluentIcon { Icon = Icon.Checkmark, FontSize = 16, Opacity = isChosen ? 1 : 0 },
                        new TextBlock { Text = name, VerticalAlignment = VerticalAlignment.Center },
                    },
                },
            };
            AutomationProperties.SetName(button, name);
            button.Click += (_, _) =>
            {
                FirstButton.Flyout?.Hide();
                _viewModel?.ChooseLanguage(language);
            };
            LanguageList.Children.Add(button);
            // The keys go on from the one that was chosen.
            if (isChosen)
                Dispatcher.UIThread.Post(() => button.Focus());
        }
    }

    private void OnMissingLanguagesOpening(object? sender, EventArgs e)
    {
        if (sender is FAMenuFlyout menu && _viewModel is { } model)
            FillLanguages(menu.Items, language => language == model.Language, model.ChooseLanguage);
    }

    private static void FillLanguages(System.Collections.IList items, Func<string, bool> isChecked, Action<string> choose)
    {
        items.Clear();
        foreach (string language in SpeechLanguages.Offered)
        {
            var item = new FAToggleMenuFlyoutItem { Text = SpeechLanguages.GetName(language), IsChecked = isChecked(language), Tag = language };
            item.Click += (_, _) => choose(language);
            items.Add(item);
        }
    }

    private void UpdateFoot()
    {
        if (_viewModel is not { } model)
            return;
        SpeechModelStatus download = model.ModelStatus;
        ListenBar.IsVisible = model.IsListening || model.IsDownloading;
        ListenBar.Value = !model.IsDownloading ? model.Progress : download.BytesTotal > 0 ? (double)download.BytesDone / download.BytesTotal : 0;
        bool hasSelection = model.Selection.Count > 0;
        bool isLocked = model.Selection.Any(static item => item.Clip.IsLocked);
        int places = model.SelectedPlaces;
        string seconds = string.Format(Strings.Transcript_Seconds, model.SelectedSeconds);
        StatusText.Text = isLocked ? Strings.Transcript_Locked
            : hasSelection ? places > 1 ? $"{string.Format(Strings.Transcript_Places, places)} ・ {seconds}" : seconds
            : model.IsListening ? string.Format(Strings.Transcript_Listening, Math.Round(model.Progress * 100))
            : model.IsDownloading ? string.Format(
                Strings.Transcript_DownloadProgress, Math.Round(download.BytesDone / Megabyte), Math.Round(download.BytesTotal / Megabyte))
            : TranscriptParagraphView.Format(model.Timeline.End);
        CorrectButton.IsVisible = hasSelection && !model.CanRestore;
        CorrectButton.IsEnabled = model.CanCorrect;
        bool offersSubtitles = !hasSelection && !model.IsListening && !model.IsDownloading;
        MainButton.IsVisible = !offersSubtitles || model.CanAddSubtitles || model.HasSubtitles;
        MainButton.IsEnabled = !hasSelection || model.CanCut || model.CanRestore;
        MainButton.Classes.Set("accent", offersSubtitles && model.CanAddSubtitles);
        MainButton.Content = model.CanRestore ? Strings.Transcript_Restore
            : hasSelection ? Strings.Delete
            : model.IsListening ? Strings.Stop
            : model.IsDownloading ? Strings.Cancel
            : model.CanAddSubtitles ? Strings.Transcript_AddSubtitles : Strings.Transcript_SubtitleTemplate;
        ToolTip.SetTip(MainButton, offersSubtitles && model.CanAddSubtitles ? Strings.Transcript_AddSubtitles_Tip
            : hasSelection && !model.CanRestore ? Strings.Transcript_Cut_Tip : null);
    }

    private void OnTextPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_viewModel is not { } model || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || e.Source is Visual visual
            && visual.FindAncestorOfType<TextBox>(includeSelf: true) != null)
        {
            return;
        }

        Scroll.Focus();
        if (FindParagraph(e) is not { } paragraph)
        {
            model.ClearSelection();
            return;
        }

        Point point = e.GetPosition(paragraph);
        if (paragraph.IsOnTime(point))
        {
            model.Select(paragraph.Paragraph.Items.Where(static item => !item.IsCut));
        }
        else if (paragraph.Find(point, nearest: false) is { } item)
        {
            model.Press(item, e.KeyModifiers.HasFlag(KeyModifiers.Shift));
            _isSelecting = model.SelectedGroup == null;
            if (e.ClickCount == 2)
                BeginCorrection();
            else
                e.Pointer.Capture(TextPanel);
        }
        else
        {
            model.ClearSelection();
        }

        e.Handled = true;
    }

    private void OnTextMoved(object? sender, PointerEventArgs e)
    {
        if (!_isSelecting || _viewModel is not { } model || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;
        if (FindParagraph(e) is { } paragraph && paragraph.Find(e.GetPosition(paragraph), nearest: true) is { } item)
            model.ExtendTo(item);
        // The text goes on below the edge while one selects.
        Point point = e.GetPosition(Scroll);
        if (point.Y < 0 || point.Y > Scroll.Bounds.Height)
            Scroll.Offset = Scroll.Offset.WithY(Math.Max(0, Scroll.Offset.Y + (point.Y < 0 ? -14 : 14)));
    }

    private TranscriptParagraphView? FindParagraph(PointerEventArgs e)
        => TextList.Children.OfType<TranscriptParagraphView>()
            .Where(static view => view.IsVisible)
            .FirstOrDefault(view => e.GetPosition(view) is var point && point.Y >= 0 && point.Y < view.Bounds.Height
                && TextList.GetElementIndex(view) >= 0);

    private async void OnTextKeyDown(object? sender, KeyEventArgs e)
    {
        if (_viewModel is not { } model || e.Source is TextBox)
            return;
        bool isShift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        switch (e.Key)
        {
            case Key.Delete or Key.Back when model.CanCut:
                e.Handled = true;
                model.CutSelection();
                break;
            case Key.Enter when model.CanCorrect:
                e.Handled = true;
                BeginCorrection();
                break;
            case Key.Escape when model.Selection.Count > 0:
                e.Handled = true;
                model.ClearSelection();
                break;
            case Key.Left or Key.Right when (e.KeyModifiers & ~KeyModifiers.Shift) == 0 && model.Selection.Count > 0:
                e.Handled = true;
                if (model.Move(e.Key == Key.Right ? 1 : -1, isShift) is { } item)
                    BringIntoView(item);
                break;
            case Key.C when model.Selection.Count > 0 && e.KeyModifiers == KeyGestureHelper.GetCommandModifier():
                e.Handled = true;
                await CopyAsync(model.SelectedText);
                break;
        }
    }

    private void BringIntoView(TranscriptItem item)
    {
        int index = _viewModel!.Paragraphs.ToList().FindIndex(paragraph => paragraph.Items.Contains(item));
        if (index < 0)
            return;
        Control element = TextList.GetOrCreateElement(index);
        element.UpdateLayout();
        if (element is TranscriptParagraphView view && view.GetBounds(item, item) is { } bounds)
            view.BringIntoView(bounds.Inflate(new Thickness(0, 24)));
    }

    // A box over the words, as wide as they are.
    private void BeginCorrection()
    {
        if (_viewModel is not { CanCorrect: true } model)
            return;
        TranscriptItem[] items = [.. model.Selection.OrderBy(static item => item.SceneStart)];
        // The words may be scrolled away, where there is no view of them.
        BringIntoView(items[0]);
        Scroll.UpdateLayout();
        TranscriptParagraphView? view = TextList.Children.OfType<TranscriptParagraphView>()
            .FirstOrDefault(view => view.Paragraph.Items.Contains(items[0]));
        TranscriptItem? last = items.LastOrDefault(item => view?.Paragraph.Items.Contains(item) == true);
        if (view == null || last == null || view.GetBounds(items[0], last) is not { } bounds || view.TranslatePoint(bounds.TopLeft, TextPanel) is not { } place)
            return;
        _isCorrecting = true;
        CorrectionBox.Text = string.Concat(items.Select(static item => item.Text)).TrimEnd();
        CorrectionBox.Width = Math.Clamp(bounds.Width + 28, 64, Math.Max(64, TextPanel.Bounds.Width - 48));
        Canvas.SetLeft(CorrectionFrame, Math.Clamp(place.X - 6, 0, Math.Max(0, TextPanel.Bounds.Width - CorrectionBox.Width)));
        Canvas.SetTop(CorrectionFrame, place.Y + 1);
        CorrectionFrame.IsVisible = true;
        Dispatcher.UIThread.Post(() =>
        {
            CorrectionBox.Focus();
            CorrectionBox.SelectAll();
        });
    }

    private void EndCorrection(bool keeps, bool returnsFocus)
    {
        if (!_isCorrecting)
            return;
        _isCorrecting = false;
        CorrectionFrame.IsVisible = false;
        if (keeps)
            _viewModel?.CorrectSelection(CorrectionBox.Text ?? "");
        if (returnsFocus)
            Scroll.Focus();
    }

    private void OnCorrectionKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Enter or Key.Escape))
            return;
        e.Handled = true;
        EndCorrection(keeps: e.Key == Key.Enter, returnsFocus: true);
    }

    private void OnCorrectionLostFocus(object? sender, RoutedEventArgs e) => EndCorrection(keeps: true, returnsFocus: false);

    private void OnSearchChanged(object? sender, TextChangedEventArgs e)
    {
        if (_viewModel is not { } model)
            return;
        model.Search(SearchBox.Text ?? "");
        if (model.Paragraphs.SelectMany(static paragraph => paragraph.Items).FirstOrDefault(model.IsFound) is { } found)
            BringIntoView(found);
    }

    private void OnFillersClick(object? sender, RoutedEventArgs e) => ToggleGroup(TranscriptGroup.Fillers);

    private void OnSilencesClick(object? sender, RoutedEventArgs e) => ToggleGroup(TranscriptGroup.Silences);

    // The keys, such as Delete, go to the text from then on.
    private void ToggleGroup(TranscriptGroup group)
    {
        _viewModel?.ToggleGroup(group);
        Scroll.Focus();
    }

    private void OnMenuOpening(object? sender, EventArgs e)
    {
        ShowCutItem.IsChecked = _viewModel?.ShowsCutWords == true;
        AgainItem.IsEnabled = _viewModel is { IsListening: false, IsDownloading: false };
        if (_viewModel is { } model)
            FillLanguages(AgainItem.Items, model.UsedLanguages.Contains, language => _ = model.ListenAgainAsync(language));
        LayersItem.Items.Clear();
        LayersItem.IsVisible = _viewModel?.SoundLayers.Count > 1;
        foreach (int layer in _viewModel?.SoundLayers ?? [])
        {
            var item = new FAToggleMenuFlyoutItem
            {
                Text = _viewModel!.GetLayerLabel(layer),
                IsChecked = _viewModel.IsWanted(layer),
            };
            item.Click += (_, _) => _viewModel?.ToggleLayer(layer);
            LayersItem.Items.Add(item);
        }
    }

    private void OnShowCutClick(object? sender, RoutedEventArgs e) => _viewModel?.SetShowsCutWords(!_viewModel.ShowsCutWords);

    private async void OnCopyTextClick(object? sender, RoutedEventArgs e) => await CopyAsync(_viewModel?.GetText());

    private async Task CopyAsync(string? text)
    {
        if (!string.IsNullOrEmpty(text) && TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
            await clipboard.SetTextAsync(text);
    }

    private void OnEmptyButtonClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel?.State == TranscriptTabState.Downloading)
            _viewModel.StopListening();
        else
            _ = _viewModel?.ListenAsync();
    }

    private void OnListenClick(object? sender, RoutedEventArgs e) => _ = _viewModel?.ListenAsync();

    private void OnRetryClick(object? sender, RoutedEventArgs e) => _ = _viewModel?.RetryAsync();

    private void OnCorrectClick(object? sender, RoutedEventArgs e) => BeginCorrection();

    private async void OnMainClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel is not { } model)
            return;
        if (model.Selection.Count == 0 && !model.IsListening && !model.IsDownloading)
        {
            string? current = model.CanAddSubtitles ? null : model.SubtitleTemplate;
            if (await _templates.ChooseBelowAsync(MainButton, model.GetTemplates(), current) is { } template)
                model.SetSubtitles(template);
            return;
        }

        if (model.CanRestore)
            model.RestoreSelection();
        else if (model.Selection.Count > 0)
            model.CutSelection();
        else
            model.StopListening();
        Scroll.Focus();
    }
}

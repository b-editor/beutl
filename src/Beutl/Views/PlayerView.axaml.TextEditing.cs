using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Beutl.Controls;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PropertyEditors.Services;
using Beutl.Editor.Services;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.ViewModels;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reactive.Bindings.Extensions;
using Matrix = Beutl.Graphics.Matrix;
using Point = Beutl.Graphics.Point;
using Size = Beutl.Graphics.Size;
using TextBlock = Beutl.Graphics.Shapes.TextBlock;

namespace Beutl.Views;

// The editing of a text where it is drawn. The keys go to a text box that is not seen, the text block is drawn with every letter at
// once, and the caret is put where the frame that is shown has it.
public partial class PlayerView
{
    // Where the letters are in the frame that is shown.
    private sealed record TextPlace(TextCharacterMap Map, Matrix ToFrame);

    private static readonly Cursor s_textCursor = new(StandardCursorType.Ibeam);

    private TextEditViewModel? _textEdit;
    private TextPlace? _textPlace;
    private int _textGeneration;
    // How far along its line the caret was before it moved over shorter lines.
    private float? _textAlong;
    private bool _isTextMenuOpen;

    internal TextEditViewModel? TextEdit => _textEdit;

    private void SetupTextEditing()
    {
        textInput.Edited += (start, length, inserted) => _textEdit?.Replace(start, length, inserted);
        textInput.Selected += (anchor, caret) => _textEdit?.Select(anchor, caret);
        textInput.Composed += (text, caret) => _textEdit?.Compose(text, caret);
        textInput.KeyHandler = HandleTextKey;
        textInput.LostFocus += (_, _) => Dispatcher.UIThread.Post(EndTextEditWithoutFocus);
        textStyleBar.ColorChosen += color => _textEdit?.SetColor(color.ToBtlColor());
        textStyleBar.BoldToggled += () => _textEdit?.ToggleBold();
        textStyleBar.ItalicToggled += () => _textEdit?.ToggleItalic();
        textStyleBar.SizeStepped += isLarger => _textEdit?.ChangeSize(isLarger);
        textStyleBar.PickerClosed += FocusPreview;
        // The colors are wider than the styles.
        textStyleBar.SizeChanged += (_, _) => ShowTextEdit();
        // A press gives the focus to what is behind the bars.
        selectionBarHost.AddHandler(PointerPressedEvent, (_, _) => FocusPreview(), RoutingStrategies.Bubble, handledEventsToo: true);
    }

    private void SubscribeNewTexts(PlayerViewModel viewModel)
    {
        var newTexts = viewModel.EditViewModel.GetRequiredService<NewTextEditing>();
        newTexts.Requested += Edit;
        Disposable.Create(() => newTexts.Requested -= Edit).DisposeWith(_disposables);

        void Edit(Element element)
        {
            if (viewModel is { IsPlaybackActive: false, AreEditingHandlesShown.Value: true } && element.Range.Contains(viewModel.DisplayedTime)
                && element.Objects.OfType<TextBlock>().FirstOrDefault() is { } text)
            {
                BeginTextEdit(viewModel, element, text);
            }
        }
    }

    private void FocusPreview()
    {
        if (_textEdit is not null) textInput.Focus();
        else framePanel.Focus();
    }

    // The caret is at the point of the frame, or everything is selected without one.
    internal void BeginTextEdit(PlayerViewModel viewModel, Element element, TextBlock text, Point? at = null)
    {
        EndTextEdit();
        if (RefusesEdit(element)) return;

        EditViewModel editor = viewModel.EditViewModel;
        if (text.Text.HasExpression)
        {
            Notifications.ShowWarning(Strings.EditText, MessageStrings.TextGivenByExpression, s_readOnlyNoticeTime);
            return;
        }

        editor.GetRequiredService<OpenBrush>().Current.Value?.RequestedWindow.Value = false;
        _lastSelected.SetTarget(text);
        viewModel.SelectHere(() =>
        {
            if (!viewModel.SelectedElements.SequenceEqual([element]))
                editor.GetRequiredService<IEditorSelection>().SelectOnly([element]);
        });

        var edit = new TextEditViewModel(editor, element, text);
        _textEdit = edit;
        SceneRenderer renderer = editor.Renderer.Value;
        Size frame = editor.Scene.FrameSize.Value.ToSize(1);
        _textPlace = QueryRenderThread(() => FindTextPlace(renderer, text, frame), null);
        if (at is not { } point)
        {
            edit.SelectAll();
        }
        else if (_textPlace is { } place && place.ToFrame.TryInvert(out Matrix toText))
        {
            (int index, bool isAtLineEnd) = place.Map.HitTest(toText.Transform(point));
            edit.Select(index, index, isAtLineEnd);
        }

        edit.Changed += OnTextEditChanged;
        edit.Ended += OnTextEditEnded;
        textInput.IsVisible = true;
        // The input method looks for the presenter when the focus comes.
        textInput.ApplyTemplate();
        textStyleBar.Reset();
        OnTextEditChanged();
        textInput.Focus();
        UpdateGradient();
        UpdateTextEdit();
    }

    internal void EndTextEdit() => _textEdit?.End();

    private void OnTextEditEnded()
    {
        bool hadFocus = textInput.IsFocused;
        _textEdit = null;
        _textPlace = null;
        _textAlong = null;
        Interlocked.Increment(ref _textGeneration);
        textStyleBar.Reset();
        textInput.IsVisible = false;
        ShowEditCursor(null);
        if (hadFocus) framePanel.Focus();
        ShowTextEdit();
        UpdateTransformHandles();
    }

    // A window that goes to the back takes the focus away, and gives it back later. So do what opens from the bar and the menu.
    private void EndTextEditWithoutFocus()
    {
        if (_textEdit is null || textInput.IsFocused || textStyleBar.IsPickerOpen || _isTextMenuOpen
            || TopLevel.GetTopLevel(this) is not { } window || window is WindowBase { IsActive: false }
            || window.FocusManager?.GetFocusedElement() is null)
        {
            return;
        }

        EndTextEdit();
    }

    private void OnTextEditChanged()
    {
        if (_textEdit is not { } edit) return;

        textInput.Show(edit.Content.Text, edit.Anchor, edit.Caret);
        ShowTextEdit();
    }

    // The letters come with the frame that shows them.
    private void UpdateTextEdit()
    {
        if (_textEdit is not { } edit || DataContext is not PlayerViewModel viewModel) return;

        int generation = Interlocked.Increment(ref _textGeneration);
        SceneRenderer renderer = viewModel.EditViewModel.Renderer.Value;
        Size frame = viewModel.EditViewModel.Scene.FrameSize.Value.ToSize(1);
        _ = UpdateAsync();

        async Task UpdateAsync()
        {
            try
            {
                TextPlace? place = await RenderThread.Dispatcher.InvokeAsync(
                    () => generation == Volatile.Read(ref _textGeneration) ? FindTextPlace(renderer, edit.Target, frame) : null);
                Dispatcher.UIThread.Post(() =>
                {
                    if (generation != Volatile.Read(ref _textGeneration) || place is null) return;

                    _textPlace = place;
                    ShowTextEdit();
                });
            }
            catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
            {
                _logger.LogError(ex, "Failed to find where the letters of the text are.");
            }
        }
    }

    // A text without letters is not drawn, and has its caret where they would be.
    private static TextPlace? FindTextPlace(SceneRenderer renderer, TextBlock text, Size frame)
    {
        if (renderer.IsDisposed || renderer.TryGetRenderedDrawableResource(text) is not TextBlock.Resource resource) return null;

        TextCharacterMap map = resource.CreateCharacterMap();
        return new TextPlace(map, renderer.GetLocalBoundary(text)?.Transform ?? resource.GetTransformMatrix(frame, map.Size));
    }

    // The caret, the selection and the bar, for the frame that is shown.
    private void ShowTextEdit()
    {
        if (_textEdit is not { } edit)
        {
            textEditOverlay.Show(null);
            RevealMotion.SetIsShown(textStyleBar, false);
            return;
        }

        // The frame that has the last letter is not here yet.
        if (_textPlace is not { } place || place.Map.Length != edit.Shown.Text.Length || ViewportTransform is not { } viewport) return;

        Matrix toImage = place.ToFrame * Matrix.CreateScale((float)viewport.FrameScale, (float)viewport.FrameScale);
        bool composes = edit.Composition is not null;
        int composedEnd = edit.SelectionStart + (edit.Composition?.Length ?? 0);
        var content = new TextEditOverlay.Content(
            place.Map, toImage,
            composes ? edit.ShownCaret : edit.SelectionStart, composes ? edit.ShownCaret : edit.SelectionStart + edit.SelectionLength,
            edit.ShownCaret, edit.IsAtLineEnd && !composes, edit.SelectionStart, composedEnd);
        textEditOverlay.Show(content);
        if (textEditOverlay.TransformToVisual(previewViewport) is not { } toViewport) return;

        (Avalonia.Point from, Avalonia.Point to) = textEditOverlay.GetCaret(content);
        PlaceTextInput(new Rect(from, to).Normalize().TransformToAABB(toViewport));
        (Color? color, bool isBold, bool isItalic, float size) = edit.GetStyle();
        textStyleBar.Show(color?.ToAvaColor(), color is null ? CreateSwatch(edit.Fill) : null, isBold, isItalic, size);
        RevealMotion.SetIsShown(textStyleBar, true);
        Avalonia.Point[] box = textEditOverlay.GetBox(content);
        var bounds = new Rect(
            new Avalonia.Point(box.Min(corner => corner.X), box.Min(corner => corner.Y)),
            new Avalonia.Point(box.Max(corner => corner.X), box.Max(corner => corner.Y)));
        textStyleBar.TextBounds = bounds.TransformToAABB(toViewport);
        PlaceBar(textStyleBar, textStyleBar.TextBounds, new Rect(textEditOverlay.Bounds.Size).TransformToAABB(toViewport));
    }

    // Puts the caret of the text box under that of the picture, where the window of the input method opens.
    private void PlaceTextInput(Rect caret)
    {
        textInput.FontSize = Math.Clamp(caret.Height / 1.3, 8, 120);
        Dispatcher.UIThread.Post(() =>
        {
            Canvas.SetLeft(textInput, caret.X - textInput.CaretBounds.X);
            Canvas.SetTop(textInput, caret.Bottom - textInput.CaretBounds.Bottom);
        }, DispatcherPriority.Loaded);
    }

    private static Avalonia.Media.IBrush? CreateSwatch(Brush? brush)
    {
        if (brush is not GradientBrush gradient) return null;

        var swatch = new Avalonia.Media.LinearGradientBrush();
        swatch.GradientStops.AddRange(gradient.GradientStops.Select(
            stop => new Avalonia.Media.GradientStop(stop.Color.Value.ToAvaColor(), stop.Offset.Value)));
        return swatch;
    }

    // The text that a double click on the drawable edits, which can be one in a group.
    private (Element Element, TextBlock Text)? FindText(
        PlayerViewModel viewModel, Element? element, Beutl.Graphics.Drawable drawable, Point point)
    {
        if (element is null) return null;
        if (drawable is TextBlock pressed) return (element, pressed);

        Scene scene = viewModel.EditViewModel.Scene;
        MediaTime time = viewModel.DisplayedTime;
        (Element Element, TextBlock Text)[] inside = [.. scene.IncludeGroupContents([element])
            .Where(item => item != element && item.IsEnabled.Value && item.Range.Contains(time))
            .OrderByDescending(item => item.ZIndex.Value)
            .SelectMany(item => item.Objects.OfType<TextBlock>().Select(text => (item, text)))];
        if (inside.Length == 0) return null;

        SceneRenderer renderer = viewModel.EditViewModel.Renderer.Value;
        int found = QueryRenderThread(
            () => renderer.IsDisposed ? -1 : Array.FindIndex(inside, item => renderer.GetLocalBoundary(item.Text) is var (bounds, transform)
                && transform.TryInvert(out Matrix inverse) && bounds.Contains(inverse.Transform(point))), -1);
        return found < 0 ? null : inside[found];
    }

    private bool HandleTextKey(KeyEventArgs e)
    {
        if (_textEdit is not { } edit) return false;

        PlatformHotkeyConfiguration keys = Application.Current!.PlatformSettings!.HotkeyConfiguration;
        bool isCommand = e.KeyModifiers == keys.CommandModifiers;
        switch (e.Key)
        {
            case Key.Escape:
            case Key.Enter when isCommand:
                edit.End();
                return true;
            case Key.B when isCommand:
                edit.ToggleBold();
                return true;
            case Key.I when isCommand:
                edit.ToggleItalic();
                return true;
            case Key.Tab:
                return true;
        }

        if (keys.Undo.Any(gesture => gesture.Matches(e)))
        {
            edit.Undo();
            return true;
        }

        if (keys.Redo.Any(gesture => gesture.Matches(e)))
        {
            edit.Redo();
            return true;
        }

        if (_textPlace?.Map is { } map && map.Length == edit.Content.Text.Length && FindCaret(edit, map, keys, e) is var (index, isAtLineEnd, along))
        {
            edit.Select(e.KeyModifiers.HasFlag(keys.SelectionModifiers) ? edit.Anchor : index, index, isAtLineEnd);
            _textAlong = along;
            return true;
        }

        _textAlong = null;
        return false;
    }

    // Where the key moves the caret, for the keys that go by the lines of the picture. A column is followed down, and the next one is
    // to the left. The other keys are left to the text box.
    private (int Index, bool IsAtLineEnd, float? Along)? FindCaret(
        TextEditViewModel edit, TextCharacterMap map, PlatformHotkeyConfiguration keys, KeyEventArgs e)
    {
        if (Matches(keys.MoveCursorToTheStartOfLine) || Matches(keys.MoveCursorToTheStartOfLineWithSelection))
            return (map.GetLineStart(edit.Caret, edit.IsAtLineEnd).Index, false, null);
        if (Matches(keys.MoveCursorToTheEndOfLine) || Matches(keys.MoveCursorToTheEndOfLineWithSelection))
        {
            (int end, bool isFull) = map.GetLineEnd(edit.Caret, edit.IsAtLineEnd);
            return (end, isFull, null);
        }

        if ((e.KeyModifiers & ~keys.SelectionModifiers) != 0) return null;

        int lines = (e.Key, map.IsVertical) switch
        {
            (Key.Up, false) or (Key.Right, true) => -1,
            (Key.Down, false) or (Key.Left, true) => 1,
            _ => 0,
        };
        if (lines != 0)
        {
            float along = _textAlong ?? map.GetAlong(edit.Caret, edit.IsAtLineEnd);
            return map.MoveLine(edit.Caret, edit.IsAtLineEnd, lines, along) is var (index, isAtLineEnd)
                ? (index, isAtLineEnd, along)
                : (lines < 0 ? 0 : map.Length, false, along);
        }

        if (!map.IsVertical || e.Key is not (Key.Up or Key.Down)) return null;

        // Without the Shift key a selection ends where the key goes.
        bool forward = e.Key == Key.Down;
        if (edit.SelectionLength > 0 && !e.KeyModifiers.HasFlag(keys.SelectionModifiers))
            return (forward ? edit.SelectionStart + edit.SelectionLength : edit.SelectionStart, false, null);

        int[] characters = StringInfo.ParseCombiningCharacters(edit.Content.Text);
        return (forward
            ? characters.FirstOrDefault(character => character > edit.Caret, map.Length)
            : characters.LastOrDefault(character => character < edit.Caret, 0), false, null);

        bool Matches(List<KeyGesture> gestures) => gestures.Any(gesture => gesture.Matches(e));
    }

    // In place of the menu of the frame while a text is edited.
    private void ShowTextMenu()
    {
        var menu = new FAMenuFlyout();
        bool hasSelection = _textEdit is { SelectionLength: > 0 };
        Add(Strings.Cut, hasSelection, textInput.Cut);
        Add(Strings.Copy, hasSelection, textInput.Copy);
        Add(Strings.Paste, true, textInput.Paste);
        menu.Items.Add(new FAMenuFlyoutSeparator());
        Add(Strings.SelectAll, true, () => _textEdit?.SelectAll());
        _isTextMenuOpen = true;
        menu.Closed += (_, _) =>
        {
            _isTextMenuOpen = false;
            FocusPreview();
        };
        menu.ShowAt(framePanel, showAtPointer: true);

        void Add(string text, bool isEnabled, Action act)
        {
            var item = new FAMenuFlyoutItem { Text = text, IsEnabled = isEnabled };
            item.Click += (_, _) => act();
            menu.Items.Add(item);
        }
    }

    private void ShowTextCursor(PointerEventArgs e)
        => ShowEditCursor(textEditOverlay.Contains(e.GetPosition(image)) ? s_textCursor : null);

    // Null for a press beside the text, which ends the editing.
    private MouseControlTextEdit? CreateTextHandler(Avalonia.Point point)
        => _textEdit is { } edit && textEditOverlay.Contains(point) ? new MouseControlTextEdit(this, edit) : null;

    private sealed class MouseControlTextEdit(PlayerView view, TextEditViewModel edit) : IMouseControlHandler
    {
        private bool _selects;

        public bool IsDragging => false;

        public void OnPressed(PointerPressedEventArgs e)
        {
            e.Handled = true;
            view.textInput.Focus();
            if (HitTest(e) is not var (index, isAtLineEnd)) return;

            view._textAlong = null;

            switch (e.ClickCount)
            {
                case 1:
                    edit.Select(e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? edit.Anchor : index, index, isAtLineEnd);
                    _selects = true;
                    e.Pointer.Capture(view.framePanel);
                    break;
                case 2:
                    (int start, int end) = edit.Content.FindWord(isAtLineEnd ? index - 1 : index);
                    edit.Select(start, end);
                    break;
                default:
                    edit.SelectAll();
                    break;
            }
        }

        public void OnMoved(PointerEventArgs e)
        {
            if (!_selects || HitTest(e) is not var (index, isAtLineEnd)) return;

            edit.Select(edit.Anchor, index, isAtLineEnd);
            e.Handled = true;
        }

        public void OnReleased(PointerReleasedEventArgs e)
        {
            _selects = false;
            e.Handled = true;
            if (ReferenceEquals(e.Pointer.Captured, view.framePanel)) e.Pointer.Capture(null);
        }

        // Null until the frame with the last letter is shown.
        private (int Index, bool IsAtLineEnd)? HitTest(PointerEventArgs e)
        {
            Avalonia.Point point = e.GetPosition(view.image);
            return view.textEditOverlay.Shown is { } shown && shown.Map.Length == edit.Content.Text.Length
                && shown.ToImage.TryInvert(out Matrix toText)
                    ? shown.Map.HitTest(toText.Transform(new Point((float)point.X, (float)point.Y)))
                    : null;
        }
    }
}

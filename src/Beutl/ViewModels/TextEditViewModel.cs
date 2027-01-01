using Beutl.Composition;
using Beutl.Editor;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.ProjectSystem;
using Microsoft.Extensions.DependencyInjection;
using static Beutl.Media.TextFormatting.FormattedTextParser;

namespace Beutl.ViewModels;

// A text that is edited in the preview: its letters with their styles, and what is selected of them. The text block has every change
// at once, for the preview to draw, and all of them are one step of the history.
internal sealed class TextEditViewModel : IDisposable
{
    // The changes that go on as one step while nothing else is done between them.
    private enum EditKind { Other, Typing, Deleting, Coloring }

    private sealed record Step(StyledText Content, int Anchor, int Caret, TextLook Look);

    private const float SizeStep = 1.1f;

    private readonly EditViewModel _editor;
    private readonly CompositeDisposable _disposables = [];
    private readonly Stack<Step> _undo = [];
    private readonly Stack<Step> _redo = [];
    private readonly StyledText _original;
    private readonly string? _originalSource;
    private EditSession? _session;
    // What the session is without when it is taken back.
    private Step? _sessionStart;
    private string? _written;
    private EditKind _lastKind;
    private int _lastCaret;
    private bool _isEnded;

    public TextEditViewModel(EditViewModel editor, Element element, TextBlock target)
    {
        _editor = editor;
        Element = element;
        Target = target;
        _written = _originalSource = target.Text.Value;
        Content = _original = StyledText.Parse(_originalSource);
        Anchor = Caret = Content.Text.Length;

        // Playing, another frame or another edit of the text ends this one.
        target.Text.GetObservable().Skip(1).Where(text => text != _written).Subscribe(_ => End()).DisposeWith(_disposables);
        editor.GetRequiredService<IEditorClock>().CurrentTime
            .Where(_ => !element.Range.Contains(editor.Player.DisplayedTime)).Subscribe(_ => End()).DisposeWith(_disposables);
        editor.Player.IsPlaying.Where(playing => playing).Subscribe(_ => End()).DisposeWith(_disposables);
        element.DetachedFromHierarchy += OnDetached;
        Disposable.Create(() => element.DetachedFromHierarchy -= OnDetached).DisposeWith(_disposables);

        void OnDetached(object? sender, HierarchyAttachmentEventArgs e) => End();
    }

    public Element Element { get; }

    public TextBlock Target { get; }

    // Without what is being composed.
    public StyledText Content { get; private set; }

    // The end of the selection that stays, and the one that moves.
    public int Anchor { get; private set; }

    public int Caret { get; private set; }

    // Whether the caret is at the end of a line that was full, and not at the start of the next one.
    public bool IsAtLineEnd { get; private set; }

    public int SelectionStart => Math.Min(Anchor, Caret);

    public int SelectionLength => Math.Abs(Anchor - Caret);

    // What an input method shows while its text is not decided, in place of what is selected.
    public string? Composition { get; private set; }

    public int CompositionCaret { get; private set; }

    // As it is drawn, with the composition.
    public StyledText Shown => Composition is { Length: > 0 } composition
        ? Content.Replace(SelectionStart, SelectionLength, composition, Content.GetTypingStyle(SelectionLength > 0 ? SelectionStart + 1 : SelectionStart))
        : Content;

    public int ShownCaret => Composition is { Length: > 0 } ? SelectionStart + CompositionCaret : Caret;

    public event Action? Changed;

    public event Action? Ended;

    // Puts text in the place of some of it, in the style of what was there, or of the letter before it.
    public void Replace(int start, int length, string inserted)
    {
        inserted = StyledText.NormalizeLineBreaks(inserted).Replace('\r', '\n');
        EditKind kind = length == 0 && inserted.Length > 0 ? EditKind.Typing : inserted.Length == 0 ? EditKind.Deleting : EditKind.Other;
        // A new word is a step of its own.
        bool startsWord = kind == EditKind.Typing && start > 0 && char.IsWhiteSpace(Content.Text[start - 1]) && !char.IsWhiteSpace(inserted[0]);
        KeepStep(startsWord || inserted.Length > 1 || start + length != _lastCaret && start != _lastCaret ? EditKind.Other : kind);
        _lastKind = kind;
        LetterStyle style = Content.GetTypingStyle(length > 0 ? start + 1 : start);
        Content = Content.Replace(start, length, inserted, style);
        Anchor = Caret = _lastCaret = start + inserted.Length;
        IsAtLineEnd = false;
        Write();
    }

    public void Select(int anchor, int caret, bool isAtLineEnd = false)
    {
        anchor = Math.Clamp(anchor, 0, Content.Text.Length);
        caret = Math.Clamp(caret, 0, Content.Text.Length);
        if ((anchor, caret, isAtLineEnd) == (Anchor, Caret, IsAtLineEnd)) return;

        // What is typed somewhere else is another step.
        if (anchor != caret || caret != _lastCaret) _lastKind = EditKind.Other;
        (Anchor, Caret, IsAtLineEnd) = (anchor, caret, isAtLineEnd);
        Changed?.Invoke();
    }

    public void SelectAll() => Select(0, Content.Text.Length);

    public void Compose(string? text, int? caret)
    {
        if (text is not { Length: > 0 }) text = null;
        int place = Math.Clamp(caret ?? text?.Length ?? 0, 0, text?.Length ?? 0);
        if ((text, place) == (Composition, CompositionCaret)) return;

        (Composition, CompositionCaret) = (text, place);
        Write();
    }

    public bool Undo() => Restore(_undo, _redo);

    public bool Redo() => Restore(_redo, _undo);

    // What the selected letters look like, or the one before the caret.
    public (Color? Color, bool IsBold, bool IsItalic, float Size) GetStyle()
    {
        LetterStyle style = SelectionLength > 0 ? Content.Styles[SelectionStart] : Content.GetTypingStyle(Caret);
        var context = new CompositionContext(_editor.Player.DisplayedTime);
        return (
            ReadTag(style[LetterTag.Color], (TagInfo tag, out Color color) => tag.TryGetColor(out color)) ?? TextLook.GetColor(Target, context),
            GetWeight(style[LetterTag.Weight], context) >= FontWeight.SemiBold,
            GetStyle(style[LetterTag.Style], context) != FontStyle.Normal,
            ReadTag(style[LetterTag.Size], (TagInfo tag, out float size) => tag.TryGetSize(out size)) ?? Target.Size.Evaluate(context));
    }

    // The brush of the text, for a fill that is not one color.
    public Brush? Fill => Target.Fill.Evaluate(new CompositionContext(_editor.Player.DisplayedTime));

    public void SetColor(Color color)
    {
        KeepStep(EditKind.Coloring);
        _lastKind = EditKind.Coloring;
        ChangeLetters(LetterTag.Color, () => TextLook.TrySetColor(Target, color), _ => null, _ => $"<#{ToHex(color)}>");
    }

    public void ToggleBold()
    {
        var context = new CompositionContext(_editor.Player.DisplayedTime);
        FontWeight own = Target.FontWeight.Evaluate(context);
        bool isOn = GetSelectedStyles().All(style => GetWeight(style[LetterTag.Weight], context) >= FontWeight.SemiBold);
        KeepStep(EditKind.Other);
        ChangeLetters(
            LetterTag.Weight, () => TextLook.TrySetWeight(Target, isOn ? FontWeight.Regular : FontWeight.Bold), _ => null,
            _ => isOn ? own >= FontWeight.SemiBold ? "<weight=regular>" : null : own >= FontWeight.SemiBold ? null : "<b>");
    }

    public void ToggleItalic()
    {
        var context = new CompositionContext(_editor.Player.DisplayedTime);
        FontStyle own = Target.FontStyle.Evaluate(context);
        bool isOn = GetSelectedStyles().All(style => GetStyle(style[LetterTag.Style], context) != FontStyle.Normal);
        KeepStep(EditKind.Other);
        ChangeLetters(
            LetterTag.Style, () => TextLook.TrySetStyle(Target, isOn ? FontStyle.Normal : FontStyle.Italic), _ => null,
            _ => isOn ? own != FontStyle.Normal ? "<style=normal>" : null : own != FontStyle.Normal ? null : "<i>");
    }

    // Letters of different sizes keep their proportions.
    public void ChangeSize(bool isLarger)
    {
        KeepStep(EditKind.Other);
        ChangeLetters(LetterTag.Size, () => TextLook.TryScaleSize(Target, Scale), tag => tag is null ? null : ScaleTag(tag), ScaleTag);

        // A letter needs no tag for the size that the text has by then.
        string? ScaleTag(string? tag)
        {
            float own = Target.Size.Evaluate(new CompositionContext(_editor.Player.DisplayedTime));
            float size = Scale(ReadTag(tag, (TagInfo info, out float value) => info.TryGetSize(out value)) ?? own);
            return size == own ? null : string.Create(System.Globalization.CultureInfo.InvariantCulture, $"<size={size}>");
        }

        // By a whole number at least.
        float Scale(float size) => isLarger
            ? MathF.Max(MathF.Round(size * SizeStep), MathF.Floor(size) + 1)
            : MathF.Max(1, MathF.Min(MathF.Round(size / SizeStep), MathF.Ceiling(size) - 1));
    }

    // Keeps what was changed. A text without letters could not be found again, so that it gets its old ones back.
    public void End()
    {
        if (_isEnded) return;

        _isEnded = true;
        Composition = null;
        // What someone else has written meanwhile stays.
        bool isOwn = Target.Text.Value == _written;
        if (string.IsNullOrWhiteSpace(Content.Text)) Content = _original;
        if (isOwn && Element.HierarchicalParent is not null) WriteContent();
        if (_session is { IsOpen: true } session)
        {
            session.CancelRequested = null;
            if (isOwn && _sessionStart is { } start && start.Content.Equals(Content) && start.Look.IsOf(Target)) session.Cancel();
            else session.Complete();
        }

        _disposables.Dispose();
        Ended?.Invoke();
    }

    public void Dispose() => End();

    // The whole text takes a style itself, and its letters lose theirs. Without a selection it is the whole text too.
    private void ChangeLetters(LetterTag kind, Func<bool> tryChangeText, Func<string?, string?> clear, Func<string?, string?> change)
    {
        bool isWhole = SelectionLength == 0 || SelectionLength == Content.Text.Length;
        using (IDisposable? edit = Enter())
        {
            if (edit is null) return;

            Content = isWhole && tryChangeText()
                ? Content.ChangeTag(0, Content.Text.Length, kind, clear)
                : isWhole
                    ? Content.ChangeTag(0, Content.Text.Length, kind, change)
                    : Content.ChangeTag(SelectionStart, SelectionLength, kind, change);
        }

        Write();
    }

    private IEnumerable<LetterStyle> GetSelectedStyles()
        => Content.Text.Length == 0 ? [LetterStyle.None]
            : SelectionLength == 0 ? Content.Styles
            : Content.Styles.Skip(SelectionStart).Take(SelectionLength);

    private FontWeight GetWeight(string? tag, CompositionContext context)
        => ReadTag(tag, (TagInfo info, out FontWeight weight) => info.TryGetFontWeight(out weight)) ?? Target.FontWeight.Evaluate(context);

    private FontStyle GetStyle(string? tag, CompositionContext context)
        => ReadTag(tag, (TagInfo info, out FontStyle style) => info.TryGetFontStyle(out style)) ?? Target.FontStyle.Evaluate(context);

    private delegate bool TagReader<T>(TagInfo tag, out T value);

    private static T? ReadTag<T>(string? tag, TagReader<T> read) where T : struct
        => tag is not null && TryParseTag(tag, out TagInfo info) && read(info, out T value) ? value : null;

    private static string ToHex(Color color)
        => color.A == byte.MaxValue ? $"{color.R:x2}{color.G:x2}{color.B:x2}" : $"{color.A:x2}{color.R:x2}{color.G:x2}{color.B:x2}";

    // Keeps what there is before a change, unless the change goes on with the last one.
    private void KeepStep(EditKind kind)
    {
        if (kind != EditKind.Other && kind == _lastKind && _undo.Count > 0) return;

        _undo.Push(new Step(Content, Anchor, Caret, new TextLook(Target)));
        _redo.Clear();
        _lastKind = EditKind.Other;
    }

    private bool Restore(Stack<Step> from, Stack<Step> to)
    {
        if (!from.TryPop(out Step? step)) return false;

        to.Push(new Step(Content, Anchor, Caret, new TextLook(Target)));
        _lastKind = EditKind.Other;
        using (IDisposable? edit = Enter())
        {
            if (edit is null) return false;

            step.Look.Restore(Target);
        }

        (Content, Anchor, Caret, IsAtLineEnd) = (step.Content, step.Anchor, step.Caret, false);
        Write();
        return true;
    }

    private void Write()
    {
        WriteContent();
        Changed?.Invoke();
    }

    private void WriteContent()
    {
        // The tags stay as they were written until something changes.
        string? source = Shown.Equals(_original) ? _originalSource : Shown.ToSource();
        if (Target.Text.Value != source)
        {
            using IDisposable? edit = Enter();
            if (edit is null) return;

            _written = source;
            Target.Text.Value = source;
        }

        _editor.GetRequiredService<IFrameCacheInvalidator>().Invalidate(Element.Range);
    }

    // Null while another gesture holds the history.
    private IDisposable? Enter()
    {
        if (_session is not { IsOpen: true })
        {
            HistoryManager history = _editor.HistoryManager;
            history.FlushPendingMutations();
            if (history.IsEditing) return null;

            _session = history.BeginYieldingEdit(EditNames.Change(Target.Text), EditNames.Expression);
            // An undo that does not come from the keys, such as that of a button, takes back what was typed last.
            _session.CancelRequested = () =>
            {
                if (!Undo()) End();
            };
            _sessionStart = new Step(StyledText.Parse(Target.Text.Value), 0, 0, new TextLook(Target));
        }

        return _session.Enter();
    }
}

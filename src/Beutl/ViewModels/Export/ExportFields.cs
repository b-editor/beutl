using System.Text.RegularExpressions;
using Beutl.Media;
using Reactive.Bindings;

namespace Beutl.ViewModels.Export;

// A setting of the encoder on the page of details.
internal abstract class ExportFieldViewModel(string name, string? tip, Func<bool>? isUsed) : IDisposable
{
    public string Name => name;

    public string? Tip => tip;

    // Whether the encoder takes notice of it as the others stand.
    public ReactivePropertySlim<bool> IsUsed { get; } = new(true);

    public virtual void Refresh() => IsUsed.Value = isUsed?.Invoke() != false;

    public virtual void Dispose()
    {
    }
}

// Detail says what an option such as "Same as scene" comes to.
internal sealed record ExportFieldOption(string Text, string? Detail, object Value);

// One that is picked from a list.
internal sealed class ExportListFieldViewModel : ExportFieldViewModel
{
    private readonly Func<object> _get;
    private readonly Func<object, IReadOnlyList<ExportFieldOption>> _list;
    private bool _isRefreshing;

    // list makes the options, which hold the value that is given.
    public ExportListFieldViewModel(
        string name, string? tip, Func<object> get, Action<object> set, Func<object, IReadOnlyList<ExportFieldOption>> list, Func<bool>? isUsed = null)
        : base(name, tip, isUsed)
    {
        _get = get;
        _list = list;
        Selected.Subscribe(option => { if (!_isRefreshing && option is not null) set(option.Value); });
        Refresh();
    }

    public CoreList<ExportFieldOption> Options { get; } = [];

    public ReactivePropertySlim<ExportFieldOption?> Selected { get; } = new();

    public override void Refresh()
    {
        base.Refresh();
        object value = _get();
        IReadOnlyList<ExportFieldOption> options = _list(value);
        _isRefreshing = true;
        try
        {
            if (!Options.SequenceEqual(options)) Options.Replace([.. options]);
            // The option that stands for the scene goes before the same value further down.
            Selected.Value = Options.FirstOrDefault(option => option.Value.Equals(value));
        }
        finally
        {
            _isRefreshing = false;
        }
    }
}

// One that is typed. An empty text stands for what the encoder chooses.
internal sealed class ExportTextFieldViewModel : ExportFieldViewModel
{
    private readonly Func<string> _get;
    private bool _isRefreshing;

    // A text that set cannot read changes nothing, and the field shows the old one again.
    public ExportTextFieldViewModel(string name, string? tip, string? unit, Func<string> get, Action<string> set, Func<bool>? isUsed = null)
        : base(name, tip, isUsed)
    {
        _get = get;
        Unit = unit;
        Text.Skip(1).Subscribe(text =>
        {
            if (_isRefreshing) return;

            set(text ?? "");
            Refresh();
        });
        Refresh();
    }

    public string? Unit { get; }

    public ReactivePropertySlim<string?> Text { get; } = new("");

    public ReactivePropertySlim<bool> ShowsUnit { get; } = new();

    public override void Refresh()
    {
        base.Refresh();
        string text = _get();
        _isRefreshing = true;
        // The box takes no notice of the text that it had before the user typed another one, so it gets an empty one first.
        Text.Value = null;
        Text.Value = text;
        _isRefreshing = false;
        ShowsUnit.Value = Unit is not null && text.Length > 0;
    }
}

// One that only this encoder has, with the editor that its settings give it.
internal sealed class ExportEditorFieldViewModel(EncoderSettingsViewModel editors, Func<bool> isUsed) : ExportFieldViewModel("", null, isUsed)
{
    public IPropertyEditorContext Editor { get; } = editors.Properties[0]!;

    public override void Dispose() => editors.Dispose();
}

internal static partial class ExportFieldText
{
    [GeneratedRegex(@"^\s*(\d+)\s*[x×*:,\s]\s*(\d+)\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex SizePattern();

    public static bool TryReadSize(string text, out PixelSize size)
    {
        size = default;
        if (SizePattern().Match(text) is not { Success: true } match
            || !int.TryParse(match.Groups[1].Value, out int width) || !int.TryParse(match.Groups[2].Value, out int height)
            || width is < 16 or > 16384 || height is < 16 or > 16384)
            return false;

        // The encoders take even sizes only.
        size = new PixelSize(width & ~1, height & ~1);
        return true;
    }

    // Reads a number as the user writes it, and as programs do.
    public static bool TryReadNumber(string text, out double number)
        => double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out number)
           || double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out number);
}

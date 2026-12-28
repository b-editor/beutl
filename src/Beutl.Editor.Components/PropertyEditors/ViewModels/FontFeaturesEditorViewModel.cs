using System.Collections.Immutable;
using System.ComponentModel;
using System.Globalization;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.PropertyEditors.Services;
using Beutl.Editor.PropertyEditors;
using Beutl.Media;
using Reactive.Bindings;

namespace Beutl.Editor.Components.PropertyEditors.ViewModels;

// The OpenType features of a text: the field says which the text sets, and its list turns those of the font on and off.
internal sealed class FontFeaturesEditorViewModel : ValueEditorViewModel<FontFeatures>, IOptionalEditor
{
    private readonly SerialDisposable _font = new();
    private readonly ReactivePropertySlim<IReadOnlyList<FontFeatureRowGroup>> _groups = new([]);
    private readonly ReactivePropertySlim<bool> _hasContent = new();
    private readonly ReactivePropertySlim<string> _summary = new("");
    private ImmutableArray<FontFeatureInfo> _features = [];

    public FontFeaturesEditorViewModel(IPropertyAdapter<FontFeatures> property) : base(property)
    {
        Own(Value.Subscribe(_ => Update()));
    }

    public IReadOnlyReactiveProperty<IReadOnlyList<FontFeatureRowGroup>> Groups => _groups;

    // What the text sets, by name.
    public IReadOnlyReactiveProperty<string> Summary => _summary;

    public IReadOnlyReactiveProperty<bool> HasContent => _hasContent;

    protected override bool CanEditUnderExpression => true;

    private FontFeatures Shown => Value.Value ?? FontFeatures.Empty;

    public override void Accept(IPropertyEditorContextVisitor visitor)
    {
        base.Accept(visitor);
        if (IsDisposed) return;

        if (visitor is IServiceProvider)
        {
            _font.Disposable = TextFont.Observe(this).Subscribe(font =>
            {
                _features = font?.Features ?? FontFeatureCatalog.Known;
                Update();
            });
        }

        if (visitor is DropDownPickerEditor field)
            Own(_summary.Subscribe(text => field.Text = text));
    }

    internal void Turn(FontFeatureChoice choice, bool on)
    {
        if (IsDisposed || !CanEdit.Value) return;
        // Each selected text keeps what else it sets.
        if (Mirrors((editor, _) => ((FontFeaturesEditorViewModel)editor).Turn(choice, on))) return;

        FontFeatures current = GetEditingValue() ?? FontFeatures.Empty;
        // A setting that says what is so without it is left out.
        FontFeatures edited = current.With(choice.Tag, on == choice.IsOnByDefault ? null : on ? 1 : 0);
        if (on)
        {
            foreach (string other in choice.Excludes)
                edited = edited.With(other, null);
        }

        SetValue(current, edited);
    }

    protected override void Dispose(bool disposing)
    {
        _font.Dispose();
        base.Dispose(disposing);
        _groups.Dispose();
        _hasContent.Dispose();
        _summary.Dispose();
    }

    private void Update()
    {
        if (IsDisposed) return;

        FontFeatures set = Shown;
        IReadOnlyList<FontFeatureGroup> groups = FontFeatureCatalog.CreateGroups(_features, set);
        // The rows stay while an open list changes them. Another font can have other names for the same tags.
        if (!groups.SelectMany(group => group.Choices).Select(Label)
            .SequenceEqual(_groups.Value.SelectMany(group => group.Rows).Select(row => Label(row.Choice))))
        {
            _groups.Value =
            [
                .. groups.Select(group => new FontFeatureRowGroup(
                    group.Name, [.. group.Choices.Select(choice => new FontFeatureRow(this, choice))])),
            ];
        }

        var texts = new List<string>();
        foreach (FontFeatureRow row in _groups.Value.SelectMany(group => group.Rows))
        {
            int? value = set.Find(row.Choice.Tag);
            row.Show(value is { } own ? own > 0 : row.Choice.IsOnByDefault);
            if (row.IsOn != row.Choice.IsOnByDefault) texts.Add(row.IsOn ? row.Name : $"{row.Name}: {Strings.Off}");
        }

        _summary.Value = texts.Count == 0
            ? StatusStrings.None
            : string.Join(CultureInfo.CurrentUICulture.TwoLetterISOLanguageName is "ja" or "zh" ? "\u3001" : ", ", texts);
        // All of it, as the field can cut it short.
        Description.Value = texts.Count == 0 ? null : _summary.Value;
        _hasContent.Value = groups.Count > 0;

        static (string Tag, string Name) Label(FontFeatureChoice choice) => (choice.Tag, choice.Name);
    }
}

internal sealed record FontFeatureRowGroup(string Name, IReadOnlyList<FontFeatureRow> Rows);

// A feature in the list, which a click turns on and off.
internal sealed class FontFeatureRow(FontFeaturesEditorViewModel owner, FontFeatureChoice choice) : INotifyPropertyChanged
{
    private bool _isOn;

    public event PropertyChangedEventHandler? PropertyChanged;

    public FontFeatureChoice Choice => choice;

    public string Name => choice.Name;

    public string Tip => choice.Description.Length > 0 ? $"{choice.Description}\n{choice.Tag}" : choice.Tag;

    public bool IsOn
    {
        get => _isOn;
        set
        {
            if (value == _isOn) return;

            owner.Turn(choice, value);
            // Shows what became of it, as an edit that is turned down changes nothing.
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsOn)));
        }
    }

    public void Show(bool isOn)
    {
        if (_isOn == isOn) return;

        _isOn = isOn;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsOn)));
    }
}

using Beutl.Api.Services;
using Reactive.Bindings;
using Icon = FluentIcons.Common.Icon;

namespace Beutl.ViewModels.Export;

// What an export is for. It decides the format, and which choices there are.
internal enum ExportPurpose
{
    Mp4,
    YouTube,
    X,
    Vertical,
    Discord,
    Audio,
    Gif,
    Editing,

    // One of the user's presets, in place of a purpose.
    Preset,

    // An output that an extension adds.
    Extension,
}

internal sealed class ExportPurposeViewModel(ExportPurpose purpose, string name, string? tip, Icon icon, Action select)
{
    public ExportPurposeViewModel(OutputExtension extension, Action select)
        : this(ExportPurpose.Extension, ExtensionGuard.DisplayName(extension), ExtensionGuard.DisplayName(extension), Icon.PuzzlePiece, select)
    {
        Extension = extension;
    }

    public ExportPurpose Purpose => purpose;

    // Of a purpose that an extension adds.
    public OutputExtension? Extension { get; }

    public string Name => name;

    public string? Tip => tip;

    public Icon Icon => icon;

    public ReactivePropertySlim<bool> IsSelected { get; } = new();

    public void Select() => select();

    internal static ExportPurposeViewModel[] CreateAll(Action<ExportPurpose> select)
    {
        return
        [
            Create(ExportPurpose.Mp4, "MP4", ExportStrings.Purpose_Mp4_Tip, Icon.VideoClip),
            Create(ExportPurpose.YouTube, "YouTube", ExportStrings.Purpose_YouTube_Tip, Icon.Play),
            Create(ExportPurpose.X, "X", ExportStrings.Purpose_X_Tip, Icon.Share),
            Create(ExportPurpose.Vertical, ExportStrings.Purpose_Vertical, ExportStrings.Purpose_Vertical_Tip, Icon.Phone),
            Create(ExportPurpose.Discord, "Discord", ExportStrings.Purpose_Discord_Tip, Icon.PeopleCommunity),
            Create(ExportPurpose.Audio, ExportStrings.Purpose_Audio, ExportStrings.Purpose_Audio_Tip, Icon.MusicNote2),
            Create(ExportPurpose.Gif, "GIF", ExportStrings.Purpose_Gif_Tip, Icon.Gif),
            Create(ExportPurpose.Editing, ExportStrings.Purpose_Editing, ExportStrings.Purpose_Editing_Tip, Icon.Filmstrip),
        ];

        ExportPurposeViewModel Create(ExportPurpose purpose, string name, string tip, Icon icon) => new(purpose, name, tip, icon, () => select(purpose));
    }
}

// A row of the panel with a few options, of which one is chosen.
internal sealed class ExportChoiceViewModel
{
    private readonly Action<int> _select;
    private int _selected;

    // custom is the field for a value of one's own, which the last option stands for. below tells more under the row that decides it.
    public ExportChoiceViewModel(
        string id, string name, IReadOnlyList<(string Text, string? Tip)> options, int selected, Action<int> select, ExportFieldViewModel? custom = null,
        object? below = null)
    {
        Id = id;
        Name = name;
        Custom = custom;
        Below = below;
        _select = select;
        _selected = selected;
        Options = [.. options.Select((option, i) => new ExportOptionViewModel(option.Text, option.Tip, () => Select(i)))];
        Mark(selected);
    }

    public string Id { get; }

    public string Name { get; }

    public IReadOnlyList<ExportOptionViewModel> Options { get; }

    public ExportFieldViewModel? Custom { get; }

    public object? Below { get; }

    public ExportLoudnessViewModel? Loudness => Below as ExportLoudnessViewModel;

    public ReactivePropertySlim<bool> IsCustom { get; } = new();

    // Whether the encoder takes notice of it as the settings stand.
    public ReactivePropertySlim<bool> IsUsed { get; } = new(true);

    // No option shows as chosen while the user has set something else on the page of details.
    public void MarkAsOwn(bool isOwn) => Mark(isOwn ? -1 : _selected);

    private void Select(int index)
    {
        _selected = index;
        Mark(index);
        _select(index);
    }

    private void Mark(int index)
    {
        for (int i = 0; i < Options.Count; i++) Options[i].IsSelected.Value = i == index;
        IsCustom.Value = Custom is not null && index == Options.Count - 1;
    }
}

internal sealed class ExportOptionViewModel(string text, string? tip, Action select)
{
    public string Text => text;

    public string? Tip => tip;

    public ReactivePropertySlim<bool> IsSelected { get; } = new();

    public void Select() => select();
}

// Something the user should know before the export starts, with what can be done about it.
internal sealed class ExportNoticeViewModel(string text, string? action = null, Action? act = null, bool isWarning = true)
{
    public string Text => text;

    // What more there is to say, such as how to put it right.
    public string? Detail { get; init; }

    public string? Action => action;

    public bool IsWarning => isWarning;

    // Something that the export does first, which takes a while.
    public bool IsPending { get; init; }

    public bool IsInfo => !isWarning && !IsPending;

    public void Act() => act?.Invoke();
}

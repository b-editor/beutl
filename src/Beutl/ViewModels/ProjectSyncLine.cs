using FluentIcons.Common;

namespace Beutl.ViewModels;

// Stands below the name of a project that another computer shares. Computer is the name in the text that is cut off where there is no
// room for all of it. Progress is from 0 to 1, while files are on their way.
internal sealed record ProjectSyncLine(
    string Text, Icon? Icon = null, bool IsNew = false, bool IsCaution = false, double? Progress = null, string? Detail = null, string? Computer = null)
{
    private int Start => Computer is null ? 0 : Math.Max(0, Text.IndexOf(Computer, StringComparison.Ordinal));

    private int End => Computer is null ? Text.Length : Start + Computer.Length;

    public string TextBefore => Text[..Start];

    // Everything when the text has no name.
    public string TextCut => Text[Start..End];

    public string TextAfter => Text[End..];

    public bool HasIcon => Icon is not null;

    public Icon ShownIcon => Icon ?? default;

    public IconVariant IconVariant => IsCaution ? IconVariant.Filled : IconVariant.Regular;

    public bool HasProgress => Progress is not null;

    public double ShownProgress => Progress ?? 0;

    // There is something that the user may want to see, also while the project is not open.
    public bool StandsOut => IsNew || IsCaution || HasProgress;
}

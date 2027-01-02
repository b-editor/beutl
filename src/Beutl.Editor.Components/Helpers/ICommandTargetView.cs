namespace Beutl.Editor.Components.Helpers;

// The content of a tool tab whose commands run on a part of it, and not on the tab's context.
internal interface ICommandTargetView
{
    object CommandTarget { get; }
}

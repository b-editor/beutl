using Avalonia.Input;
using Beutl.Editor.Services;
using Beutl.Services;

namespace Beutl.Editor.Components;

public static class BeutlDataFormats
{
    // Reuse BeutlClipboardFormats' strings so the Avalonia-free and Avalonia-typed
    // layers can't drift apart.
    public static readonly DataFormat<string> Element = DataFormat.CreateStringApplicationFormat(BeutlClipboardFormats.Element);
    public static readonly DataFormat<string> Elements = DataFormat.CreateStringApplicationFormat(BeutlClipboardFormats.Elements);
    public static readonly DataFormat<string> ElementGroups = DataFormat.CreateStringApplicationFormat(BeutlClipboardFormats.ElementGroups);
    public static readonly DataFormat<string> KeyFrame = DataFormat.CreateStringApplicationFormat(BeutlClipboardFormats.KeyFrame);
    public static readonly DataFormat<string> KeyFrameAnimation = DataFormat.CreateStringApplicationFormat(BeutlClipboardFormats.KeyFrameAnimation);
    public static readonly DataFormat<string> KeyFrameSelection = DataFormat.CreateStringApplicationFormat(BeutlClipboardFormats.KeyFrameSelection);
    public static readonly DataFormat<string> GraphNodes = DataFormat.CreateStringApplicationFormat(BeutlClipboardFormats.GraphNodes);
    public static readonly DataFormat<string> EngineObject = DataFormat.CreateStringApplicationFormat(KnownLibraryItemFormats.EngineObject);
    public static readonly DataFormat<string> GraphNode = DataFormat.CreateStringApplicationFormat(KnownLibraryItemFormats.GraphNode);
    public static readonly DataFormat<string> Transform = DataFormat.CreateStringApplicationFormat(KnownLibraryItemFormats.Transform);
    public static readonly DataFormat<string> FilterEffect = DataFormat.CreateStringApplicationFormat(KnownLibraryItemFormats.FilterEffect);
    public static readonly DataFormat<string> ClipTransition = DataFormat.CreateStringApplicationFormat(KnownLibraryItemFormats.ClipTransition);
    public static readonly DataFormat<string> AudioEffect = DataFormat.CreateStringApplicationFormat(KnownLibraryItemFormats.AudioEffect);
    public static readonly DataFormat<string> Brush = DataFormat.CreateStringApplicationFormat(KnownLibraryItemFormats.Brush);
    public static readonly DataFormat<string> Easing = DataFormat.CreateStringApplicationFormat(KnownLibraryItemFormats.Easing);
    public static readonly DataFormat<string> Geometry = DataFormat.CreateStringApplicationFormat(KnownLibraryItemFormats.Geometry);
    public static readonly DataFormat<string> Pen = DataFormat.CreateStringApplicationFormat(KnownLibraryItemFormats.Pen);
    public static readonly DataFormat<string> LibraryItemId = DataFormat.CreateStringApplicationFormat("Beutl.LibraryItemId");
    public static readonly DataFormat<string> ObjectTemplate = DataFormat.CreateStringApplicationFormat("Beutl.ObjectTemplate");
    // The file of a scene of the project. It is no file to move or copy, since the elements of the scene are beside it.
    internal static readonly DataFormat<string> Scene = DataFormat.CreateStringApplicationFormat("Beutl.Scene");
    // The file of a group node that was saved as a template.
    internal static readonly DataFormat<string> GroupNodeTemplate = DataFormat.CreateStringApplicationFormat("Beutl.GroupNodeTemplate");
}

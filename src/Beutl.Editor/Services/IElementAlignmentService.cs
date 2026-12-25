using Beutl.ProjectSystem;

namespace Beutl.Editor.Services;

/// <summary>How several elements line up in time.</summary>
internal enum ElementAlignment
{
    /// <summary>All start with the first one.</summary>
    Start,

    /// <summary>All end with the last one.</summary>
    End,

    /// <summary>All start at the playhead.</summary>
    Playhead,

    /// <summary>Each starts where the one before it ends.</summary>
    Sequence,
}

/// <summary>Lines elements up in time. Their rows and lengths stay as they are.</summary>
internal interface IElementAlignmentService
{
    /// <summary>
    /// Moves the elements that are not locked, each with what is linked with it and what is in it. Those that share a row
    /// keep their distance, but for a sequence. One that would land on something else stops beside it.
    /// </summary>
    /// <returns>Whether anything moved, which makes one history entry.</returns>
    bool Align(Scene scene, IReadOnlyCollection<Element> elements, ElementAlignment alignment, MediaTime playhead);
}

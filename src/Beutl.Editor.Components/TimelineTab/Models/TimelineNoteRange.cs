namespace Beutl.Editor.Components.TimelineTab.Models;

// A stretch of the timeline that a note to the agent is about, as the ruler shows it.
internal sealed record TimelineNoteRange(MediaTime Start, MediaTime End, int Number);

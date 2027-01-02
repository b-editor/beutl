namespace Beutl.Configuration;

// What a double click on a file in the file tab does. The numbers are what settings files hold.
public enum FileDoubleClickAction
{
    AddAtPlayhead = 0,

    OpenWithDefaultApp = 1,

    // A video. Any other file is added at the playhead.
    Preview = 2,
}

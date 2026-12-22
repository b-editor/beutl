using System.ComponentModel;

using Avalonia.Controls;

namespace Beutl.Extensibility;

public interface IListItemEditor : INotifyPropertyChanged
{
    event EventHandler? DeleteRequested;

    Control? ReorderHandle { get; }
}

// A list item editor that shows a row header; a host can supply a row-specific label such as a puppet pin number.
public interface IListItemEditorHeader
{
    string? Header { get; set; }
}

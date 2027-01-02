using Beutl.Services.PrimitiveImpls;
using Beutl.ViewModels;
using Reactive.Bindings;

namespace Beutl.Services;

public interface ICommandPaletteHandlerProvider
{
    // The open context that runs the extension's commands: the view model of the window, an editor or a tool context.
    object? Resolve(Type extensionType);

    // The part of the extension's open tool tab that runs its commands, where its context does not. Null while no such tab shows.
    object? ResolveView(Type extensionType) => null;
}

internal sealed class CommandPaletteHandlerProvider : ICommandPaletteHandlerProvider
{
    private readonly Func<ICommandWindow?> _windowAccessor;
    private readonly IReadOnlyReactiveProperty<EditorTabItem?> _shownTab;

    public CommandPaletteHandlerProvider(Func<MainViewModel?> mainViewModelAccessor, EditorService editorService)
        : this(mainViewModelAccessor, editorService.SelectedTabItem)
    {
    }

    // The window that has the palette, and its tab.
    public CommandPaletteHandlerProvider(
        Func<ICommandWindow?> windowAccessor, IReadOnlyReactiveProperty<EditorTabItem?> shownTab)
    {
        _windowAccessor = windowAccessor;
        _shownTab = shownTab;
    }

    public object? Resolve(Type extensionType)
    {
        if (extensionType == typeof(MainViewExtension))
        {
            return _windowAccessor();
        }

        if (typeof(EditorExtension).IsAssignableFrom(extensionType))
        {
            EditorTabItem? tab = _shownTab.Value;
            if (tab?.Extension.Value is { } extension && extension.GetType() == extensionType)
            {
                return tab.Context.Value;
            }

            return null;
        }

        if (typeof(ToolTabExtension).IsAssignableFrom(extensionType))
        {
            EditorTabItem? tab = _shownTab.Value;
            if (tab?.Context.Value is EditViewModel editor)
            {
                return editor.DockHost.FindToolContext(extensionType);
            }

            return null;
        }

        return null;
    }

    public object? ResolveView(Type extensionType)
        => _shownTab.Value?.Context.Value is EditViewModel editor ? editor.DockHost.FindCommandTarget(extensionType) : null;
}

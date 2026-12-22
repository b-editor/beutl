using System.Diagnostics.CodeAnalysis;
using Avalonia.Controls;
using Beutl.Extensibility;
using Beutl.ViewModels;
using Beutl.Views;
using FluentAvalonia.UI.Controls;
using FluentIconSource = FluentIcons.Avalonia.Fluent.FluentIconSource;
using Icon = FluentIcons.Common.Icon;

namespace Beutl.Services.PrimitiveImpls;

// The app-level panel of the checked output profiles of every open scene. It is a window of its own so that it
// outlives the scene editors it lists and follows them as they open and close.
public sealed class OutputQueueExtension : ToolWindowExtension
{
    public static readonly OutputQueueExtension Instance = new();
    private IServiceProvider? _services;

    public override string Name => "OutputQueue";

    public override string DisplayName => Strings.OutputQueue;

    public override ToolWindowMode Mode => ToolWindowMode.Window;

    public override bool CanMultiple => false;

    public override void Load(IExtensionContext context)
    {
        base.Load(context);
        _services = context.Services;
    }

    public override FAIconSource? GetIcon()
    {
        return new FluentIconSource { Icon = Icon.ArrowExport };
    }

    public override bool TryCreateContent([NotNullWhen(true)] out Window? window)
    {
        window = new OutputQueueWindow();
        return true;
    }

    public override bool TryCreateContext([NotNullWhen(true)] out IToolWindowContext? context)
    {
        context = _services?.GetService(typeof(AppRuntime)) is AppRuntime runtime
            ? runtime.CreateOutputQueuePanel()
            : _services?.GetService(typeof(MainViewModel)) is MainViewModel window
                ? new OutputQueueViewModel(window.EditorService)
                : null;
        return context is not null;
    }
}

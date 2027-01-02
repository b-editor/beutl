using System.ComponentModel;
using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Beutl.Api.Services;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.WebBrowserTab.ViewModels;
using Beutl.Helpers;
using Beutl.Services;
using Dock.Model.Inpc.Controls;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings;

namespace Beutl.ViewModels.Dock;

public class BeutlToolDockable : Tool, IDisposable
{
    private readonly IDisposable _isSelectedSubscription;
    private readonly IDisposable _headerSubscription;
    private readonly IDisposable? _browserLoadingSubscription;
    private bool _showsLoadingIndicator;
    private bool _isDisposed;
    private readonly ToolUsageTracker _usage;
    private readonly List<WeakReference<Control>> _contents = [];
    private IToolContext? _toolContext;
    private FAIconSource? _icon;

    public BeutlToolDockable(IToolContext context, EditViewModel editViewModel)
    {
        _toolContext = context;
        EditViewModel = editViewModel;

        Id = CreateId(context.Extension);
        Title = ResolveTitle(context, context.Header.Value);
        Icon = ExtensionGuard.Call(context.Extension, Notifications, context.Extension.GetIcon);
        Context = context;
        _usage = new ToolUsageTracker(context);
        CanClose = true;
        CanFloat = true;
        CanPin = true;
        CanDockAsDocument = false;

        IsSelected = context.IsSelected.Value;

        if (context is WebBrowserTabViewModel browser)
        {
            // Finishing a fast navigation cancels the pending reveal immediately.
            _browserLoadingSubscription = browser.IsLoading
                .Select(loading => loading
                    ? Observable.Return(true).Delay(TimeSpan.FromMilliseconds(200), UiThreadScheduler.Instance)
                    : Observable.Return(false))
                .Switch()
                .Subscribe(visible => ShowsLoadingIndicator = visible);
        }

        _headerSubscription = context.Header
            .DistinctUntilChanged()
            .Subscribe(v =>
            {
                if (_isDisposed) return;
                string title = ResolveTitle(context, v);
                if (Title != title) Title = title;
            });

        _isSelectedSubscription = context.IsSelected
            .DistinctUntilChanged()
            .Subscribe(v =>
            {
                if (_isDisposed) return;
                if (IsSelected == v) return;
                // Dock interprets IsSelected = true as activation in the current owner.
                if (v && Factory is BeutlDockFactory factory && factory.TryPreviewPinnedTool(this)) return;
                IsSelected = v;
            });

        UnpinCommand.Subscribe(_ =>
        {
            if (Pinnable is { } pinnable) pinnable.IsPinned.Value = false;
        });

        PropertyChanged += OnPropertyChanged;
    }

    internal INotificationService? Notifications => (_toolContext is { } context
            ? ExtensionGuard.FindNotifications(context) : null)
        ?? EditViewModel?.GetService<INotificationService>();

    /// <summary>Gets the tool the tab shows.</summary>
    /// <exception cref="ObjectDisposedException">The tab has been disposed.</exception>
    public IToolContext ToolContext => _toolContext ?? throw new ObjectDisposedException(nameof(BeutlToolDockable));

    internal bool IsDisposed => _isDisposed;

    /// <summary>Gets the tool when it can be pinned to its target, or <see langword="null"/>.</summary>
    /// <remarks>Unrelated to <c>CanPin</c>, which lets Dock auto-hide the tab.</remarks>
    public IPinnableToolContext? Pinnable => _toolContext as IPinnableToolContext;

    /// <summary>Gets the command the tab header runs to unpin the tool.</summary>
    public ReactiveCommandSlim UnpinCommand { get; } = new();

    /// <summary>Gets the icon the tab strip shows left of the title, or <see langword="null"/> for none.</summary>
    public FAIconSource? Icon
    {
        get => _icon;
        private set => SetProperty(ref _icon, value);
    }

    public bool ShowsLoadingIndicator
    {
        get => _showsLoadingIndicator;
        private set => SetProperty(ref _showsLoadingIndicator, value);
    }

    public EditViewModel EditViewModel { get; }

    internal Control? ToolContent { get; set; }

    // Every content made for this tab, which the tab lets go of when it is disposed.
    internal void TrackContent(Control content)
    {
        _contents.RemoveAll(reference => !reference.TryGetTarget(out _));
        _contents.Add(new WeakReference<Control>(content));
    }

    // When the user last clicked or focused the tab, to tell several tabs of one tool apart.
    internal long LastInteraction { get; private set; }

    // What the commands of the tool run on, where that is a part of its view. Null while the tab does not show.
    internal object? FindCommandTarget()
    {
        foreach (WeakReference<Control> reference in _contents)
        {
            if (reference.TryGetTarget(out Control? content) && content is ICommandTargetView view
                && content.IsAttachedToVisualTree() && content.IsEffectivelyVisible)
            {
                return view.CommandTarget;
            }
        }

        return null;
    }

    internal void RecordInteraction()
    {
        if (_isDisposed) return;
        LastInteraction = Stopwatch.GetTimestamp();
        _usage.Interact();
        EditViewModel?.Usage?.ActivateTool(this, _usage.Tool);
    }

    private void OnPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_isDisposed) return;
        if (e.PropertyName != nameof(IsSelected)) return;

        if (ToolContext.IsSelected.Value != IsSelected)
            ToolContext.IsSelected.Value = IsSelected;
    }

    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;
        PropertyChanged -= OnPropertyChanged;
        _headerSubscription.Dispose();
        _browserLoadingSubscription?.Dispose();
        _isSelectedSubscription.Dispose();
        UnpinCommand.Dispose();
        _usage.Dispose();
        Control? content = ToolContent;
        ToolContent = null;
        IToolContext context = ToolContext;
        try
        {
            ReleaseContents();
            if (content is IDisposable disposableContent
                && !ReferenceEquals(disposableContent, context))
            {
                disposableContent.Dispose();
            }
        }
        finally
        {
            try
            {
                context.Dispose();
            }
            finally
            {
                // A tab a replaced layout leaves behind can stay in memory a while with the controls that showed it.
                // Holding nothing of the tool, it keeps neither the tool nor the load context of the extension that
                // made it (b-editor/beutl#5389).
                _toolContext = null;
                Context = null;
                Icon = null;
            }
        }
    }

    private void ReleaseContents()
    {
        foreach (WeakReference<Control> reference in _contents)
        {
            if (!reference.TryGetTarget(out Control? content)) continue;
            if (content.Parent is ContentControl owner && ReferenceEquals(owner.Content, content))
                owner.Content = null;
            content.DataContext = null;
        }

        _contents.Clear();
    }

    // Resolve empty per-instance/menu headers to a readable display or extension name.
    private static string ResolveTitle(IToolContext context, string? header)
    {
        if (!string.IsNullOrWhiteSpace(header))
            return header;

        if (!string.IsNullOrWhiteSpace(context.Extension.Header))
            return context.Extension.Header;

        return string.IsNullOrWhiteSpace(context.Extension.DisplayName)
            ? context.Extension.Name
            : context.Extension.DisplayName;
    }

    internal static string CreateId(ToolTabExtension extension)
    {
        // Unique id per instance for CanMultiple tools, stable id for singletons.
        var typeName = extension.GetType().FullName ?? extension.Name;
        return extension.CanMultiple
            ? $"{typeName}#{Guid.NewGuid():N}"
            : typeName;
    }
}

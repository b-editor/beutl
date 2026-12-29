using System.Text.Json.Nodes;
using Beutl.Editor.Components.BackgroundMattes;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Services;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Matting;
using Beutl.PropertyAdapters;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings;

namespace Beutl.Editor.Components.BackgroundRemovalProperties.ViewModels;

// The mark at the start of the row that tells how the analysis stands.
internal enum BackgroundRemovalMark
{
    None,
    Waiting,
    Stopped,
    Failed,
    Warning,
}

// What the button at the end of the row does.
internal enum BackgroundRemovalAction
{
    None,
    Stop,
    Resume,
    Retry,
}

// What the row above the fields says. Null fields leave their part out.
internal sealed record BackgroundRemovalRow(
    string Text,
    string? Detail = null,
    BackgroundRemovalMark Mark = BackgroundRemovalMark.None,
    BackgroundRemovalAction Action = BackgroundRemovalAction.None,
    double? Progress = null,
    bool IsIndeterminate = false,
    string? ToolTip = null);

// The rows of the background removal with the state of its analysis above them. Which rows there are follows from the picture and the
// computer: the accuracy where it has two models, and no flicker on an image.
public sealed class BackgroundRemovalPropertiesViewModel : IPropertyEditorContext, ISharedEditorViewModel, IServiceProvider
{
    private readonly IReadOnlyList<IPropertyAdapter> _props;
    private readonly BackgroundRemoval? _effect;
    private readonly ReactivePropertySlim<BackgroundRemovalRow?> _row = new();
    private IServiceProvider? _parentServices;
    private BackgroundRemovalSession? _session;
    private bool _editorsCreated;
    private bool _isDisposed;

    public BackgroundRemovalPropertiesViewModel(IReadOnlyList<IPropertyAdapter> props)
    {
        _props = props;
        _effect = props.FirstOrDefault()?.GetEngineProperty()?.GetOwnerObject() as BackgroundRemoval;
    }

    public PropertyEditorExtension Extension => BackgroundRemovalPropertiesExtension.Instance;

    public CoreList<IPropertyEditorContext> Properties { get; } = [];

    // Null while there is nothing to tell, as when every frame has its matte.
    internal IReadOnlyReactiveProperty<BackgroundRemovalRow?> Row => _row;

    internal bool ShowsAccuracy => _session?.HasAccuracyChoice == true;

    internal bool ShowsReduceFlicker => _effect?.FindHierarchicalParent<Drawable>() is not SourceImage;

    internal IReadOnlyList<IPropertyAdapter> Adapters => _props;

    internal BackgroundRemoval? Effect => _effect;

    public object? GetService(Type serviceType) => _parentServices?.GetService(serviceType);

    public void Accept(IPropertyEditorContextVisitor visitor)
    {
        visitor.Visit(this);
        if (visitor is not IServiceProvider services) return;

        _parentServices = services;
        Observe();
        CreateEditors();
        var childVisitor = new ChildVisitor(this);
        foreach (IPropertyEditorContext item in Properties)
        {
            item.Accept(childVisitor);
        }
    }

    public void ReadFromJson(JsonObject json)
        => NestedEditorContextHelper.ReadEditorArray(json, nameof(Properties), Properties);

    public void WriteToJson(JsonObject json)
        => NestedEditorContextHelper.WriteEditorArray(json, nameof(Properties), Properties);

    public void Act()
    {
        if (_effect is null || _session is null) return;

        switch (_row.Value?.Action)
        {
            case BackgroundRemovalAction.Stop:
                _session.Stop(_effect);
                break;
            case BackgroundRemovalAction.Resume:
                _session.Resume(_effect);
                break;
            case BackgroundRemovalAction.Retry:
                _session.Retry(_effect);
                break;
        }
    }

    public void Dispose()
    {
        _isDisposed = true;
        _session?.Changed -= OnSessionChanged;
        foreach (IPropertyEditorContext item in Properties)
        {
            item.Dispose();
        }

        _row.Dispose();
    }

    private void Observe()
    {
        BackgroundRemovalSession? session = _parentServices?.GetService<BackgroundRemovalSession>();
        if (ReferenceEquals(session, _session)) return;

        _session?.Changed -= OnSessionChanged;
        _session = session;
        _session?.Changed += OnSessionChanged;
        Refresh();
    }

    private void CreateEditors()
    {
        if (_editorsCreated) return;
        _editorsCreated = true;

        if (_parentServices?.GetService<IPropertyEditorFactory>() is not { } factory) return;

        Properties.EnsureCapacity(_props.Count);
        foreach (IPropertyAdapter prop in _props)
        {
            if (factory.CreateEditor(prop) is { } editor)
            {
                Properties.Add(editor);
            }
        }
    }

    private void OnSessionChanged(object? sender, EventArgs e) => Refresh();

    private void Refresh()
    {
        if (_isDisposed) return;

        _row.Value = _effect is null || _session?.GetStatus(_effect) is not { } status ? null : Describe(status);
    }

    internal static BackgroundRemovalRow? Describe(BackgroundRemovalEffectStatus status)
    {
        int percent = status.WantedFrames > 0 ? (int)Math.Floor(status.MadeFrames * 100.0 / status.WantedFrames) : 0;
        double ratio = status.WantedFrames > 0 ? (double)status.MadeFrames / status.WantedFrames : 0;
        return status.State switch
        {
            BackgroundMatteAnalysisState.Installing => new BackgroundRemovalRow(
                GraphicsStrings.BackgroundRemoval_Downloading,
                status.DownloadSize is { } size ? RuntimeComponentText.FormatAmount(status.DownloadedBytes, size) : null,
                Action: BackgroundRemovalAction.Stop,
                Progress: status.DownloadSize is > 0 and var total ? Math.Clamp((double)status.DownloadedBytes / total, 0, 1) : null,
                IsIndeterminate: status.DownloadSize is null or 0),
            // An image takes a few seconds: it has neither a time nor a button to stop it.
            BackgroundMatteAnalysisState.Running when status.IsStill => new BackgroundRemovalRow(
                GraphicsStrings.BackgroundRemoval_Analyzing, IsIndeterminate: true),
            BackgroundMatteAnalysisState.Running => new BackgroundRemovalRow(
                Format(GraphicsStrings.BackgroundRemoval_AnalyzingPercent, percent),
                status.Remaining is { } remaining ? DescribeRemaining(remaining) : null,
                Action: BackgroundRemovalAction.Stop,
                Progress: ratio),
            BackgroundMatteAnalysisState.Waiting => new BackgroundRemovalRow(
                GraphicsStrings.BackgroundRemoval_Waiting, Mark: BackgroundRemovalMark.Waiting),
            BackgroundMatteAnalysisState.Stopped => new BackgroundRemovalRow(
                GraphicsStrings.BackgroundRemoval_Stopped, status.IsStill ? null : $"{percent}%",
                BackgroundRemovalMark.Stopped, BackgroundRemovalAction.Resume),
            BackgroundMatteAnalysisState.Failed => status.Failure?.Download is { } download
                ? new BackgroundRemovalRow(
                    GraphicsStrings.BackgroundRemoval_DownloadFailed, Mark: BackgroundRemovalMark.Failed,
                    Action: BackgroundRemovalAction.Retry, ToolTip: RuntimeComponentText.DescribeFailure(download))
                : new BackgroundRemovalRow(
                    GraphicsStrings.BackgroundRemoval_Failed, Mark: BackgroundRemovalMark.Failed,
                    Action: BackgroundRemovalAction.Retry, ToolTip: GraphicsStrings.BackgroundRemoval_FailedDetail),
            _ => status.FoundNoSubject
                ? new BackgroundRemovalRow(GraphicsStrings.BackgroundRemoval_NoSubject, Mark: BackgroundRemovalMark.Warning)
                : null,
        };
    }

    internal static string DescribeRemaining(TimeSpan remaining)
    {
        double seconds = remaining.TotalSeconds;
        return seconds < 60
            ? Format(GraphicsStrings.BackgroundRemoval_AboutSeconds, Math.Max(1, (int)Math.Ceiling(seconds)))
            : Format(GraphicsStrings.BackgroundRemoval_AboutMinutes, (int)Math.Ceiling(seconds / 60));
    }

    private static string Format(string format, params object[] arguments)
        => string.Format(CultureInfo.CurrentCulture, format, arguments);
}

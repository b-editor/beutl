using System.Text.Json.Nodes;
using Beutl.Editor.Components.BackgroundMattes;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Matting;
using Beutl.Media;
using Beutl.Media.Mattes;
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
    CancelPickerDownload,
    PickAgain,
    GoToHidden,
}

// What the row above the fields says. Null fields leave their part out.
internal sealed record BackgroundRemovalRow(
    string Text,
    string? Detail = null,
    BackgroundRemovalMark Mark = BackgroundRemovalMark.None,
    BackgroundRemovalAction Action = BackgroundRemovalAction.None,
    double? Progress = null,
    bool IsIndeterminate = false,
    string? ToolTip = null,
    MediaTime? Target = null);

// The rows of the background removal with the state of its analysis above them. Which rows there are follows from the picture and the
// computer: the accuracy where it has two models, and no flicker on an image.
public sealed class BackgroundRemovalPropertiesViewModel : IPropertyEditorContext, ISharedEditorViewModel, IServiceProvider
{
    private readonly IReadOnlyList<IPropertyAdapter> _props;
    private readonly BackgroundRemoval? _effect;
    private readonly ReactivePropertySlim<BackgroundRemovalRow?> _row = new();
    private readonly ReactivePropertySlim<bool> _showsSubjects = new();
    private readonly ReactivePropertySlim<bool> _showsPickButton = new();
    private readonly ReactivePropertySlim<bool> _canStartPicking = new();
    private readonly ReactivePropertySlim<bool> _showsBrush = new();
    private readonly ReactivePropertySlim<string?> _brushPlaces = new();
    private IDisposable? _picking;
    private IPreviewSubjectPicker? _picker;
    private IPreviewCutoutBrush? _brush;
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

    // The field of which subjects are kept, which is not among the others as it stands above them.
    internal IPropertyEditorContext? Subjects { get; private set; }

    // Whether a click on the preview can pick subjects for the effect, so that the field is there.
    internal IReadOnlyReactiveProperty<bool> ShowsSubjects => _showsSubjects;

    // Whether the button that starts picking on the preview is there, below the field.
    internal IReadOnlyReactiveProperty<bool> ShowsPickButton => _showsPickButton;

    // Whether the button is there that starts to correct the result on the preview with a brush.
    internal IReadOnlyReactiveProperty<bool> ShowsBrush => _showsBrush;

    // In how many places it was corrected, or null where it was not.
    internal IReadOnlyReactiveProperty<string?> BrushPlaces => _brushPlaces;

    // Not while the effect is switched off, when a click would do nothing.
    internal IReadOnlyReactiveProperty<bool> CanStartPicking => _canStartPicking;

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

        Subjects?.Accept(childVisitor);
        Refresh();
    }

    public void ReadFromJson(JsonObject json)
        => NestedEditorContextHelper.ReadEditorArray(json, nameof(Properties), Properties);

    public void WriteToJson(JsonObject json)
        => NestedEditorContextHelper.WriteEditorArray(json, nameof(Properties), Properties);

    // The field of the subjects stands apart from the others, and goes back with them. The clicks stay for when it is taken again, as
    // they do when the user chooses to keep all. What was painted holds in either case, so it goes.
    void ISharedEditorViewModel.Reset()
    {
        foreach (PropertyEditorViewModel editor in Properties.OfType<PropertyEditorViewModel>())
            editor.Reset();

        _effect?.Subjects.Value = _effect.Subjects.DefaultValue;
        _effect?.Strokes.Value = BackgroundRemovalStrokes.Empty;
    }

    // The user chose a word of the switch: picking starts with the picked subjects, and ends with all of them.
    internal void ChooseSubjects(BackgroundRemovalSubjects chosen, bool wasChosen)
    {
        if (_effect is null || _picker is null) return;

        // While the effect is off, the word is only taken.
        if (chosen == BackgroundRemovalSubjects.Picked && !(wasChosen && IsPicking) && BackgroundRemovalFinder.IsOn(_effect))
            _picker.StartPickingSubjects(_effect);
        else if (IsPicking)
            _picker.FinishPickingSubjects();
    }

    internal void TogglePicking()
    {
        if (_effect is null || _picker is null) return;

        if (IsPicking)
            _picker.FinishPickingSubjects();
        else
            _picker.StartPickingSubjects(_effect);
    }

    internal void ToggleBrush()
    {
        if (_effect is null || _brush is null) return;

        if (ReferenceEquals(_brush.Brushing.Value, _effect))
            _brush.FinishBrush();
        else
            _brush.StartBrush(_effect);
    }

    internal void ClearBrushFixes()
    {
        if (_effect is null || _parentServices?.GetService<HistoryManager>() is not { } history) return;

        _effect.Strokes.Value = BackgroundRemovalStrokes.Empty;
        history.Commit(CommandNames.ClearCutoutCorrections);
        Refresh();
    }

    private bool IsPicking => _picker is not null && ReferenceEquals(_picker.PickingSubjects.Value, _effect);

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
            case BackgroundRemovalAction.CancelPickerDownload:
                _picker?.FinishPickingSubjects();
                _session.CancelPickerDownload();
                break;
            case BackgroundRemovalAction.PickAgain:
                _session.Retry(_effect);
                _picker?.StartPickingSubjects(_effect);
                break;
            case BackgroundRemovalAction.GoToHidden:
                if (_row.Value.Target is { } target && _parentServices?.GetService<IEditorClock>() is { } clock)
                    clock.Seek(target);
                break;
        }
    }

    public void Dispose()
    {
        _isDisposed = true;
        _session?.Changed -= OnSessionChanged;
        _picking?.Dispose();
        foreach (IPropertyEditorContext item in Properties)
        {
            item.Dispose();
        }

        Subjects?.Dispose();
        _row.Dispose();
        _showsSubjects.Dispose();
        _showsPickButton.Dispose();
        _canStartPicking.Dispose();
        _showsBrush.Dispose();
        _brushPlaces.Dispose();
    }

    private void Observe()
    {
        _brush = _parentServices?.GetService<IPreviewCutoutBrush>();
        IPreviewSubjectPicker? picker = _parentServices?.GetService<IPreviewSubjectPicker>();
        if (!ReferenceEquals(picker, _picker))
        {
            _picking?.Dispose();
            _picker = picker;
            _picking = picker is null
                ? null
                : new CompositeDisposable(
                    picker.PickingSubjects.Subscribe(_ => Refresh()),
                    picker.PickingFailed.Subscribe(_ => Refresh()));
        }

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

        if (_effect is not null
            && factory.CreateEditor(new EnginePropertyAdapter<BackgroundRemovalSubjects>(_effect.Subjects, _effect)) is { } subjects)
        {
            Subjects = subjects;
        }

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

        if (_effect is null || _session is null)
        {
            _row.Value = null;
            return;
        }

        _showsSubjects.Value = _picker is not null && _session.CanPickSubjects && BackgroundRemovalFinder.CanPick(_effect)
            && Subjects is not PropertyEditorViewModel { EditsSeveralElements: true };
        bool isPicked = _effect.Subjects.Value == BackgroundRemovalSubjects.Picked;
        _showsPickButton.Value = _showsSubjects.Value && isPicked;
        _canStartPicking.Value = BackgroundRemovalFinder.IsOn(_effect);
        _showsBrush.Value = _brush is not null && BackgroundRemovalFinder.CanPick(_effect)
            && Subjects is not PropertyEditorViewModel { EditsSeveralElements: true };
        _brushPlaces.Value = _effect.Strokes.Value.Places switch
        {
            0 => null,
            1 => GraphicsStrings.BackgroundRemoval_BrushPlace,
            int count => Format(GraphicsStrings.BackgroundRemoval_BrushPlaces, count),
        };
        _row.Value = DescribeRow(isPicked);
    }

    // What picking waits for comes before what the analyses do, and where a subject goes unseen is only told once they are done.
    private BackgroundRemovalRow? DescribeRow(bool isPicked)
    {
        BackgroundRemovalEffectStatus? status = _session!.GetStatus(_effect!);
        // A failure leaves every subject kept, and is told all the same.
        if (_showsSubjects.Value && (isPicked || IsPicking || ReferenceEquals(_picker!.PickingFailed.Value, _effect)))
        {
            if (_session.PickerDownload is { } download)
                return Describe(download);
            if (ReferenceEquals(_picker!.PickingFailed.Value, _effect))
            {
                return new BackgroundRemovalRow(
                    GraphicsStrings.BackgroundRemoval_PickFailed, Mark: BackgroundRemovalMark.Failed,
                    Action: BackgroundRemovalAction.PickAgain);
            }
        }

        if (status is null) return null;
        if (Describe(status) is { } row) return row;

        return isPicked && status.State == BackgroundMatteAnalysisState.Done && _session.FindFirstHidden(_effect!) is { } time
            ? new BackgroundRemovalRow(
                Format(GraphicsStrings.BackgroundRemoval_Hidden, FormatTime(time)), Mark: BackgroundRemovalMark.Warning,
                Action: BackgroundRemovalAction.GoToHidden, Target: time)
            : null;
    }

    private static BackgroundRemovalRow Describe(BackgroundMattePickerDownload download)
        => download.Failure is { } failure
            ? new BackgroundRemovalRow(
                GraphicsStrings.BackgroundRemoval_DownloadFailed, Mark: BackgroundRemovalMark.Failed,
                Action: BackgroundRemovalAction.PickAgain, ToolTip: RuntimeComponentText.DescribeFailure(failure))
            : new BackgroundRemovalRow(
                GraphicsStrings.BackgroundRemoval_Downloading,
                download.DownloadSize is { } size ? RuntimeComponentText.FormatAmount(download.DownloadedBytes, size) : null,
                Action: BackgroundRemovalAction.CancelPickerDownload,
                Progress: download.DownloadSize is > 0 and var total
                    ? Math.Clamp((double)download.DownloadedBytes / total, 0, 1)
                    : null,
                IsIndeterminate: download.DownloadSize is null or 0);

    // As the ruler of the timeline writes a time.
    internal static string FormatTime(MediaTime time)
    {
        var span = TimeSpan.FromSeconds(Math.Floor(time.ToSeconds()));
        return span.TotalHours >= 1
            ? span.ToString(@"h\:mm\:ss", CultureInfo.InvariantCulture)
            : span.ToString(@"m\:ss", CultureInfo.InvariantCulture);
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

using System.Text.Json.Nodes;
using Avalonia.Threading;
using Beutl.Audio.Effects;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Matting;
using Beutl.PropertyAdapters;
using Beutl.Speech.VoiceIsolation;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings;

namespace Beutl.Editor.Components.NoiseReductionProperties.ViewModels;

// The rows of the noise reduction: which sounds it keeps, then what belongs to that choice, and above them the state of the model that
// isolates voices while it is not there.
public sealed class NoiseReductionPropertiesViewModel : IPropertyEditorContext, ISharedEditorViewModel, IServiceProvider
{
    private readonly IReadOnlyList<IPropertyAdapter> _props;
    private readonly NoiseReductionEffect? _effect;
    private readonly ReactivePropertySlim<EffectStatus?> _status = new();
    private readonly ReactivePropertySlim<bool> _keepsVoiceOnly = new();
    private IServiceProvider? _parentServices;
    private VoiceIsolationService? _voices;
    private IDisposable? _changes;
    private bool _editorsCreated;
    private bool _isDisposed;

    public NoiseReductionPropertiesViewModel(IReadOnlyList<IPropertyAdapter> props)
    {
        _props = props;
        _effect = props.FirstOrDefault()?.GetEngineProperty()?.GetOwnerObject() as NoiseReductionEffect;
    }

    public PropertyEditorExtension Extension => NoiseReductionPropertiesExtension.Instance;

    public CoreList<IPropertyEditorContext> Properties { get; } = [];

    internal NoiseReductionEffect? Effect => _effect;

    // Null while there is nothing to tell, as when the model is there.
    internal IReadOnlyReactiveProperty<EffectStatus?> Status => _status;

    // Whose rows are shown.
    internal IReadOnlyReactiveProperty<bool> KeepsVoiceOnly => _keepsVoiceOnly;

    internal bool AllowsVoiceOnly => _voices?.IsAvailable != false;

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

        Refresh();
    }

    public void ReadFromJson(JsonObject json)
        => NestedEditorContextHelper.ReadEditorArray(json, nameof(Properties), Properties);

    public void WriteToJson(JsonObject json)
        => NestedEditorContextHelper.WriteEditorArray(json, nameof(Properties), Properties);

    // Those of the other choice go back too, as nobody sees them.
    void ISharedEditorViewModel.Reset()
    {
        foreach (PropertyEditorViewModel editor in Properties.OfType<PropertyEditorViewModel>())
            editor.Reset();
    }

    // Whether a row belongs to the sounds that are kept now.
    internal bool Shows(IPropertyEditorContext context)
        => _effect is null || context is not PropertyEditorViewModel editor || editor.PropertyAdapter.GetEngineProperty() is not { } property
            || ReferenceEquals(property, _effect.Keep) || ReferenceEquals(property, _effect.VoiceReduction) == _keepsVoiceOnly.Value;

    // What the button of the row does.
    internal void Act()
    {
        if (_voices is null) return;

        if (_voices.GetModelStatus().State == ModelState.Downloading)
            _voices.StopDownload();
        else
            _voices.Download();
    }

    public void Dispose()
    {
        _isDisposed = true;
        _changes?.Dispose();
        _voices?.ModelStatusChanged -= OnModelStatusChanged;
        foreach (IPropertyEditorContext item in Properties)
        {
            item.Dispose();
        }

        _status.Dispose();
        _keepsVoiceOnly.Dispose();
    }

    private void Observe()
    {
        VoiceIsolationService? voices = _parentServices?.GetService<VoiceIsolationService>();
        if (!ReferenceEquals(voices, _voices))
        {
            _voices?.ModelStatusChanged -= OnModelStatusChanged;
            _voices = voices;
            _voices?.ModelStatusChanged += OnModelStatusChanged;
        }

        if (_changes is not null || _effect is null) return;

        _changes = new CompositeDisposable(
            _effect.Keep.GetObservable().Subscribe(_ => Refresh()),
            _effect.IsEnabled.GetObservable().Subscribe(_ => Refresh()));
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

    // It comes from any thread.
    private void OnModelStatusChanged() => Dispatcher.UIThread.Post(Refresh);

    private void Refresh()
    {
        if (_isDisposed || _effect is null) return;

        _keepsVoiceOnly.Value = _effect.Keep.Value == NoiseReductionKeep.VoiceOnly;
        _status.Value = _voices is { } voices && _keepsVoiceOnly.Value && _effect.IsEnabled.Value ? Describe(voices) : null;
    }

    private static EffectStatus? Describe(VoiceIsolationService voices)
    {
        if (!voices.IsAvailable)
        {
            string choice = TypeDisplayHelpers.GetLocalizedName(typeof(NoiseReductionKeep).GetField(nameof(NoiseReductionKeep.VoiceOnly))!);
            return new EffectStatus(
                string.Format(CultureInfo.CurrentCulture, AudioStrings.NoiseReduction_VoiceUnavailable, choice), Mark: EffectStatusMark.Warning);
        }

        ModelStatus status = voices.GetModelStatus();
        if (status.State == ModelState.Missing)
        {
            // A sound that no one has played or looked at yet needs it all the same.
            voices.Start();
            status = voices.GetModelStatus();
        }

        return status.State switch
        {
            ModelState.Downloading => new EffectStatus(
                GraphicsStrings.BackgroundRemoval_Downloading,
                status.BytesTotal > 0 ? RuntimeComponentText.FormatAmount(status.BytesDone, status.BytesTotal) : null,
                StopTip: AudioStrings.NoiseReduction_StopDownload,
                Progress: status.BytesTotal > 0 ? Math.Clamp((double)status.BytesDone / status.BytesTotal, 0, 1) : null,
                IsIndeterminate: status.BytesTotal <= 0),
            ModelState.Failed => new EffectStatus(
                GraphicsStrings.BackgroundRemoval_DownloadFailed, Mark: EffectStatusMark.Failed, Link: ComponentStrings.Retry,
                ToolTip: status.Failure is { } failure ? RuntimeComponentText.DescribeFailure(failure) : null),
            // The user has stopped it, or nothing would keep it from starting.
            ModelState.Missing => new EffectStatus(
                AudioStrings.NoiseReduction_DownloadStopped, Mark: EffectStatusMark.Stopped, Link: GraphicsStrings.BackgroundRemoval_Resume),
            _ => null,
        };
    }
}

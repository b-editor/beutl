using System.Text.Json.Nodes;
using Avalonia.Controls;
using Beutl.Animation;
using Beutl.Audio;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Services;
using Beutl.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings;

namespace Beutl.Editor.Components.Clipping;

// The row of a sound that says in how many places it is over 0 dB on its own, with a link that lowers its volume below that.
internal sealed class SoundClippingViewModel : IPropertyRowContext, IOptionalEditor
{
    // What the link leaves free below 0 dB, as the conversion to a compressed format can make a peak louder.
    private const double HeadroomDb = 1;

    private readonly Sound _sound;
    private readonly IServiceProvider _services;
    private readonly ClippingMonitor? _monitor;
    private readonly ReactivePropertySlim<bool> _hasContent = new();
    private readonly ReactivePropertySlim<string?> _text = new();
    private readonly ReactivePropertySlim<string?> _linkText = new();
    private float _peak;
    // The volume was lowered, and what is known is still from before.
    private bool _isLowered;

    public SoundClippingViewModel(Sound sound, IServiceProvider services)
    {
        _sound = sound;
        _services = services;
        _monitor = services.GetService<ClippingMonitor>();
        _monitor?.Changed += OnMeasured;
        sound.Gain.Edited += OnGainEdited;
        Update();
    }

    public IReadOnlyReactiveProperty<bool> HasContent => _hasContent;

    public IReadOnlyReactiveProperty<string?> Text => _text;

    // Null where the volume follows an expression, which has no value to lower, and until it was measured again after it was lowered.
    public IReadOnlyReactiveProperty<string?> LinkText => _linkText;

    public PropertyEditorExtension Extension => PropertyEditorExtension.Instance;

    private object? KeyFrames => _sound.Gain.GetKeyFrameAnimation();

    public Control CreateRow() => new SoundClippingRow { DataContext = this };

    // Makes the highest peak stay below 0 dB. Keyframes keep their relation to each other.
    public void Lower()
    {
        if (_linkText.Value is null || _services.GetService<HistoryManager>() is not { } history) return;

        double ratio = Ratio();
        if (KeyFrames is IKeyFrameAnimation animation)
        {
            foreach (KeyFrame<float> keyFrame in animation.KeyFrames.OfType<KeyFrame<float>>())
                keyFrame.Value.Value = (float)(keyFrame.Value.Value * ratio);
        }
        else
        {
            _sound.Gain.Value = LoweredGain();
        }

        history.Commit(CommandNames.LowerVolume);
        _isLowered = true;
        Update();
    }

    public void Accept(IPropertyEditorContextVisitor visitor) => visitor.Visit(this);

    public void WriteToJson(JsonObject json)
    {
    }

    public void ReadFromJson(JsonObject json)
    {
    }

    public void Dispose()
    {
        _monitor?.Changed -= OnMeasured;
        _sound.Gain.Edited -= OnGainEdited;
        _hasContent.Dispose();
        _text.Dispose();
        _linkText.Dispose();
    }

    private double Ratio() => Math.Pow(10, -HeadroomDb / 20) / _peak;

    // A whole number, as one sets it by hand, but for a volume that would become 0 so.
    private float LoweredGain()
    {
        double gain = _sound.Gain.Value * Ratio();
        return (float)(gain >= 1 ? Math.Floor(gain) : gain);
    }

    private void OnMeasured(object? sender, EventArgs e)
    {
        _isLowered = false;
        Update();
    }

    // An undo, for one, brings back the volume that was measured.
    private void OnGainEdited(object? sender, EventArgs e)
    {
        _isLowered = false;
        Update();
    }

    private void Update()
    {
        IReadOnlyList<ClippingRange> ranges = _monitor?.GetRanges(_sound) ?? [];
        _peak = ranges.Count > 0 ? ranges.Max(range => range.Peak) : 0;
        _text.Value = ranges.Count switch
        {
            0 => null,
            1 => Strings.Clipping_CountOne,
            int count => string.Format(CultureInfo.CurrentCulture, Strings.Clipping_Count, count),
        };
        _linkText.Value = ranges.Count == 0 || _isLowered || !float.IsFinite(_peak) ? null
            : _sound.Gain.Expression is null ? string.Format(CultureInfo.CurrentCulture, Strings.Clipping_LowerTo, $"{LoweredGain():0.##}%")
            : _sound.Gain.Expression == KeyFrames ? Strings.Clipping_Lower
            : null;
        _hasContent.Value = ranges.Count > 0;
    }
}

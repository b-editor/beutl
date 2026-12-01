using Avalonia;
using Beutl.Editor.Components.Helpers;
using Reactive.Bindings;

namespace Beutl.ViewModels.Dialogs;

// The new project and new scene dialogs ask for the same name, folder and format.
public abstract class NewDocumentViewModel
{
    private protected NewDocumentViewModel(string initialLocation, string baseName)
    {
        Location.Value = initialLocation;
        Name.Value = NewDocumentValidation.UniqueName(Location.Value, baseName);

        Name.SetValidateNotifyError(n => NewDocumentValidation.ValidateName(n, Location.Value));
        Location.Subscribe(_ => Name.ForceValidate());
        Size.SetValidateNotifyError(NewDocumentValidation.ValidateSize);
        FrameRate.SetValidateNotifyError(NewDocumentValidation.ValidateFrameRate);
        SampleRate.SetValidateNotifyError(NewDocumentValidation.ValidatePositive);

        CanCreate = Name.CombineLatest(Location, Size, FrameRate, SampleRate)
            .Select(t =>
            {
                (string name, string location, PixelSize size, string framerate, int samplerate) = t;
                return NewDocumentValidation.CanCreateAt(name, location, size)
                    && NewDocumentValidation.ParseFrameRate(framerate) is { Numerator: > 0, Denominator: > 0 }
                    && samplerate > 0;
            })
            .ToReadOnlyReactivePropertySlim();
        Create = new AsyncReactiveCommand(CanCreate);
    }

    public ReactiveProperty<PixelSize> Size { get; } = new(new PixelSize(1920, 1080));

    // A rate from FrameRates or another, such as 12 or 30000/1001.
    public ReactiveProperty<string> FrameRate { get; } = new("30");

    public IReadOnlyList<string> FrameRates => FrameRateText.Presets;

    public ReactiveProperty<int> SampleRate { get; } = new(44100);

    public ReactiveProperty<SpeakerLayout> ChannelLayout { get; } = new(SpeakerLayout.Stereo);

    public ReactiveProperty<string> Name { get; } = new();

    public ReactiveProperty<string> Location { get; } = new();

    public ReadOnlyReactivePropertySlim<bool> CanCreate { get; }

    public AsyncReactiveCommand Create { get; }
}

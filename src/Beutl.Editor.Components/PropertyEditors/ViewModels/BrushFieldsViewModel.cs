using Beutl.Editor.Components.Helpers;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Graphics;
using Beutl.Media;
using Beutl.PropertyAdapters;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings;

namespace Beutl.Editor.Components.PropertyEditors.ViewModels;

// The settings of a brush as the fields of its window: those that are set often, and the others for the page behind. The colors
// of a gradient are not among them, as the window has parts of its own for these.
internal sealed class BrushFieldsViewModel : IServiceProvider, IPropertyEditorContextVisitor, IDisposable
{
    private readonly BrushEditorViewModel _owner;
    private readonly List<IPropertyEditorContext> _contexts = [];
    private readonly CompositeDisposable _disposables = [];

    public BrushFieldsViewModel(BrushEditorViewModel owner, Brush brush)
    {
        _owner = owner;
        Brush = brush;
        CoreObjectPropertyEditorBuilder.CreateContexts(
            [.. AdaptersOf(brush)],
            this.GetRequiredService<Beutl.Api.Services.ExtensionProvider>(),
            context =>
            {
                _contexts.Add(context);
                context.Accept(this);
            },
            PropertyEditorSurface.Field);

        IPropertyEditorContext? angle = _contexts.OfType<PropertyEditorViewModel>()
            .FirstOrDefault(context => context.PropertyAdapter is GradientAngleAdapter);
        Opacity = Find(brush.Opacity) as PropertyEditorViewModel<float>;
        switch (brush)
        {
            case SolidColorBrush solid:
                Color = Find(solid.Color) as PropertyEditorViewModel;
                WholeOpacity = ((IValueEditorContext<float>?)Opacity)?.EditValue
                    .CombineLatest(AnimationOperations.ObserveChanges(solid.Color), (value, _) => SolidOpacityAdapter.IsWhole(solid) ? value : (float?)null)
                    .ToReadOnlyReactivePropertySlim()
                    .DisposeWith(_disposables);
                break;
            case LinearGradientBrush linear:
                Fields = [.. new[] { angle, Opacity }.OfType<IPropertyEditorContext>()];
                Details = [.. FindAll(linear.StartPoint, linear.EndPoint), .. MixingOf(linear), .. Placement];
                break;
            case RadialGradientBrush radial:
                Fields = FindAll(radial.Radius, brush.Opacity);
                Details = [.. FindAll(radial.Center, radial.GradientOrigin), .. MixingOf(radial), .. Placement];
                break;
            case ConicGradientBrush conic:
                Fields = FindAll(conic.Angle, brush.Opacity);
                Details = [.. FindAll(conic.Center), .. MixingOf(conic), .. Placement];
                break;
            case DrawableBrush drawable:
                Drawable = drawable;
                Fields = FindAll(drawable.Stretch, drawable.TileMode);
                AlignmentX = Find(drawable.AlignmentX);
                AlignmentY = Find(drawable.AlignmentY);
                LastFields = FindAll(brush.Opacity);
                Details = [.. FindAll(drawable.SourceRect, drawable.DestinationRect, drawable.BitmapInterpolationMode), .. Placement];
                break;
            case PerlinNoiseBrush noise:
                Fields = FindAll(
                    noise.PerlinNoiseType, noise.BaseFrequencyX, noise.BaseFrequencyY, noise.Octaves, noise.Seed, brush.Opacity);
                Details = [.. Placement];
                break;
            // It shows the other brush as that is, so none of its own settings does anything.
            case BrushPresenter:
                IsReference = true;
                break;
            case FallbackBrush:
                break;
            // One of an extension, whose settings are all as important as far as is known.
            default:
                Fields = [.. _contexts];
                break;
        }

        Picture = brush is DrawableBrush or PerlinNoiseBrush
            ? owner.AvaloniaBrush
                .Select(shown => shown is Avalonia.Media.ImageBrush image
                    ? Avalonia.AvaloniaObjectExtensions.GetObservable(image, Avalonia.Media.ImageBrush.SourceProperty)
                        .Select(source => source as Avalonia.Media.IImage)
                    : Observable.ReturnThenNever<Avalonia.Media.IImage?>(null))
                .Switch()
                .ToReadOnlyReactivePropertySlim()
                .DisposeWith(_disposables)
            : null;
        PictureStretch = ObserveDrawable()
            .Select(value => value is null or SourceImage or SourceVideo ? Avalonia.Media.Stretch.UniformToFill : Avalonia.Media.Stretch.Uniform)
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables);
        DrawableName = ObserveDrawable().Select(NameOf).ToReadOnlyReactivePropertySlim().DisposeWith(_disposables);
        NeedsFile = ObserveDrawable().Select(value => Drawable is not null && value is null or SourceImage { Source.Value: null } or SourceVideo { Source.Value: null })
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables);
    }

    public Brush Brush { get; }

    // Below the picture of what the brush draws, then the icons of the alignment, then the last ones.
    public IReadOnlyList<IPropertyEditorContext> Fields { get; } = [];

    public IPropertyEditorContext? AlignmentX { get; }

    public IPropertyEditorContext? AlignmentY { get; }

    public IReadOnlyList<IPropertyEditorContext> LastFields { get; } = [];

    // Of the page behind.
    public IReadOnlyList<IPropertyEditorContext> Details { get; } = [];

    // Those of a solid brush are beside its color.
    public PropertyEditorViewModel<float>? Opacity { get; }

    public PropertyEditorViewModel? Color { get; }

    // The opacity of a solid brush while that is all there is of it, or null while its color has an opacity apart from it.
    public IReadOnlyReactiveProperty<float?>? WholeOpacity { get; }

    // What the brush draws, for the kinds that are not colors.
    public ReadOnlyReactivePropertySlim<Avalonia.Media.IImage?>? Picture { get; }

    public bool HasPicture => Picture is not null;

    // A photo covers its place, and of a shape or a text nothing is cut off.
    public ReadOnlyReactivePropertySlim<Avalonia.Media.Stretch> PictureStretch { get; }

    public DrawableBrush? Drawable { get; }

    public bool IsDrawable => Drawable is not null;

    public ReadOnlyReactivePropertySlim<string?> DrawableName { get; }

    // Whether there is nothing to draw until a file is chosen.
    public ReadOnlyReactivePropertySlim<bool> NeedsFile { get; }

    public bool IsReference { get; }

    public IReadOnlyReactiveProperty<string?> ReferenceName => _owner.CurrentTargetName;

    public bool IsFallback => Brush is FallbackBrush;

    public BrushEditorViewModel Owner => _owner;

    // The editors in the window are fields wherever the brush itself is shown.
    public object? GetService(Type serviceType)
        => serviceType == typeof(PropertyEditorSurface) ? PropertyEditorSurface.Field : _owner.GetService(serviceType);

    public void Visit(IPropertyEditorContext context)
    {
    }

    public void Dispose()
    {
        _disposables.Dispose();
        foreach (IPropertyEditorContext context in _contexts)
            context.Dispose();
        _contexts.Clear();
    }

    private IEnumerable<IPropertyAdapter> AdaptersOf(Brush brush)
    {
        if (brush is BrushPresenter or FallbackBrush) yield break;

        if (brush is LinearGradientBrush linear) yield return _owner.CreateAngleAdapter(linear);
        foreach (IPropertyAdapter adapter in PropertyAdapterFactory.CreateAdapters(brush))
        {
            IProperty? property = adapter.GetEngineProperty();
            if (ReferenceEquals(property, (brush as GradientBrush)?.GradientStops)
                || ReferenceEquals(property, (brush as DrawableBrush)?.Drawable))
            {
                continue;
            }

            yield return brush is SolidColorBrush solid && ReferenceEquals(property, solid.Opacity)
                && adapter is IAnimatablePropertyAdapter<float> opacity
                ? new SolidOpacityAdapter(solid, opacity)
                : adapter;
        }
    }

    private IPropertyEditorContext? Find(IProperty property)
        => _contexts.OfType<PropertyEditorViewModel>().FirstOrDefault(context => context.EngineProperties.Contains(property));

    private IReadOnlyList<IPropertyEditorContext> FindAll(params ReadOnlySpan<IProperty> properties)
    {
        var found = new List<IPropertyEditorContext>();
        foreach (IProperty property in properties)
        {
            if (Find(property) is { } context && !found.Contains(context)) found.Add(context);
        }

        return found;
    }

    private IReadOnlyList<IPropertyEditorContext> MixingOf(GradientBrush brush)
        => FindAll(brush.SpreadMethod, brush.InterpolationSpace, brush.InterpolatePremultiplied);

    private IEnumerable<IPropertyEditorContext> Placement => _contexts.OfType<TransformFieldsViewModel>();

    // Again at each edit of it, as when its file is chosen.
    private IObservable<Drawable?> ObserveDrawable()
        => Drawable is null
            ? Observable.ReturnThenNever<Drawable?>(null)
            : Drawable.Drawable.GetObservable()
                .Select(value => value is null
                    ? Observable.Return<Drawable?>(null)
                    : Observable.FromEventPattern(h => value.Edited += h, h => value.Edited -= h).Select(_ => value).StartWith(value))
                .Switch();

    private static string? NameOf(Drawable? drawable) => drawable switch
    {
        null => StatusStrings.None,
        DrawablePresenter presenter => presenter.Target.Evaluate(Composition.CompositionContext.Default) is { } target
            ? CoreObjectHelper.GetDisplayName(target)
            : MessageStrings.PropertyUnset,
        SourceImage { Source.Value: { HasUri: true } source } => Path.GetFileNameWithoutExtension(source.Uri.LocalPath),
        SourceVideo { Source.Value: { HasUri: true } source } => Path.GetFileNameWithoutExtension(source.Uri.LocalPath),
        _ => CoreObjectHelper.GetObjectName(drawable),
    };
}

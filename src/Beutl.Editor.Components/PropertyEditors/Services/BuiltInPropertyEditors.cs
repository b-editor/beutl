using System.Collections;
using System.Collections.Concurrent;
using System.Linq.Expressions;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Avalonia.Controls;
using Avalonia.Styling;
using Beutl.Animation.Easings;
using Beutl.Audio.Effects;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Editor.PropertyEditors;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Transformation;
using Beutl.Graphics3D.Models;
using Beutl.Graphics3D.Textures;
using Beutl.IO;
using Beutl.Media;
using Beutl.Media.Mattes;
using Beutl.Media.Source;
using Beutl.NodeGraph;
using Beutl.ProjectSystem;
using AColor = Avalonia.Media.Color;
using TextBlock = Beutl.Graphics.Shapes.TextBlock;

namespace Beutl.Editor.Components.PropertyEditors.Services;

// The built-in editors, which PropertyEditorExtension.Instance holds.
internal static class BuiltInPropertyEditors
{
    public static void Register(PropertyEditorRegistry registry)
    {
        registry.Add(new PropertyEditorRegistration
        {
            Tier = PropertyEditorTier.Match,
            Match = properties => [.. properties.Where(p => p.GetEngineProperty() is IExpressionProperty { IsReference: true }
                && p.PropertyType.IsAssignableTo(typeof(CoreObject))).Take(1)],
            CreateContext = properties => Create(typeof(ReferencePropertyEditorViewModel<>), properties[0].PropertyType, properties[0]),
            CreateControl = (_, _) => new ReferencePropertyEditor(),
            IsStandard = true,
            Owner = registry.Owner,
        });

        registry.Add(new PropertyEditorRegistration
        {
            Tier = PropertyEditorTier.Match,
            Match = MatchTransform,
            CreateContext = properties => new TransformFieldsViewModel(properties),
            CreateControl = (_, _) => new TransformFields(),
            ShowsOn = surface => surface == PropertyEditorSurface.Field,
            Owner = registry.Owner,
        });

        registry.Add(new PropertyEditorRegistration
        {
            Tier = PropertyEditorTier.Match,
            Match = properties => [.. properties.Where(property => property is FontAxisAdapter).Take(1)],
            CreateContext = properties => new FontAxisEditorViewModel((FontAxisAdapter)properties[0]),
            CreateControl = (_, _) => CreateNumberField<float>(),
            Connect = Connect,
            IsStandard = true,
            Owner = registry.Owner,
        });

        // It comes before the editor of any vector.
        registry.Add(new PropertyEditorRegistration
        {
            Tier = PropertyEditorTier.Match,
            Match = properties => [.. properties.Where(property => property is DirectionAngleAdapter).Take(1)],
            CreateContext = properties => new DirectionAngleEditorViewModel((DirectionAngleAdapter)properties[0]),
            CreateControl = (_, _) => CreateNumberField<float>(),
            Connect = Connect,
            IsStandard = true,
            Owner = registry.Owner,
        });

        // They come before the editors of any number, which take what these leave.
        TextBoxNumber<float>(registry, text => [text.BoxWidth, text.BoxHeight]);
        TextBoxNumber<int>(registry, text => [text.MaxLines]);

        // It comes before the editor of any string.
        registry.Add(new PropertyEditorRegistration
        {
            ValueType = typeof(string),
            CreateContext = properties => properties[0] is IPropertyAdapter<string?> property
                && property.GetEngineProperty() is { } value
                && ReferenceEquals((value.GetOwnerObject() as TextBlock)?.Text, value)
                    ? new StringEditorViewModel(property)
                    : null,
            CreateControl = (_, _) => new FormattedTextEditor(),
            Connect = Connect,
            IsStandard = true,
            Owner = registry.Owner,
        });

        // PropertyPair says which value the properties make: two float or int properties a point or a size, and three
        // float properties a Vector3.
        Combined<float, Graphics.Point, (float, float)>(registry,
            v => (v.X, v.Y), e => new(e.Item1, e.Item2), () => new Vector2Editor<float>());
        Combined<float, Graphics.Size, (float, float)>(registry,
            v => (v.Width, v.Height), e => new(e.Item1, e.Item2), () => new Vector2Editor<float>());
        Combined<int, PixelPoint, (int, int)>(registry,
            v => (v.X, v.Y), e => new(e.Item1, e.Item2), () => new Vector2Editor<int>());
        Combined<int, PixelSize, (int, int)>(registry,
            v => (v.Width, v.Height), e => new(e.Item1, e.Item2), () => new Vector2Editor<int>());
        Combined<float, System.Numerics.Vector3, (float, float, float)>(registry,
            v => (v.X, v.Y, v.Z), e => new(e.Item1, e.Item2, e.Item3), () => new Vector3Editor<float>(), isField: true);

        Number<byte>(registry);
        Number<decimal>(registry);
        Number<double>(registry);
        Number<float>(registry);
        Number<short>(registry);
        Number<int>(registry);
        Number<long>(registry);
        Number<sbyte>(registry);
        Number<ushort>(registry);
        Number<uint>(registry);
        Number<ulong>(registry);
        registry.RegisterValue<Rational, Rational>(p => new RationalEditorViewModel(p), () => new RationalEditor());

        registry.RegisterValue<bool, bool>(p => new BooleanEditorViewModel(p), () => new BooleanEditor());
        registry.RegisterValue<string?, string>(p => new StringEditorViewModel(p), () => new StringEditor());

        registry.RegisterValue<AlignmentX, AlignmentX>(p => new AlignmentXEditorViewModel(p), () => new AlignmentXEditor());
        registry.RegisterValue<AlignmentY, AlignmentY>(p => new AlignmentYEditorViewModel(p), () => new AlignmentYEditor());
        registry.RegisterValue<TextAlignment, TextAlignment>(p => new TextAlignmentEditorViewModel(p), () => new TextAlignmentEditor());
        Add<FrameFit>(registry, p => new FrameFitEditorViewModel(p), () => new FrameFitEditor(), surface => !surface.IsInNode());
        // The words have no room beside each other in a node.
        Add<FrameFit>(registry, p => new FrameFitListEditorViewModel(p), () => new EnumEditor(), surface => surface.IsInNode());
        // Its two words fit beside its name. In a node it is a list, as the others are.
        Add<BackgroundRemovalAccuracy>(
            registry, p => new ValueEditorViewModel<BackgroundRemovalAccuracy>(p), () => new BackgroundRemovalAccuracyEditor(),
            surface => !surface.IsInNode());
        Add<BackgroundRemovalSubjects>(
            registry, p => new ValueEditorViewModel<BackgroundRemovalSubjects>(p), () => new BackgroundRemovalSubjectsEditor(),
            surface => !surface.IsInNode());
        Add<NoiseReductionKeep>(
            registry, p => new ValueEditorViewModel<NoiseReductionKeep>(p), () => new NoiseReductionKeepEditor(),
            surface => !surface.IsInNode());
        registry.Add(new PropertyEditorRegistration
        {
            ValueType = typeof(FrameInterpolation),
            CreateContext = properties => properties[0] is IPropertyAdapter<FrameInterpolation> property
                ? new FrameInterpolationEditorViewModel(property)
                : null,
            CreateControl = (context, surface) => surface.ShowsFields() && !surface.IsInNode() && context is FrameInterpolationEditorViewModel interpolation
                ? new FrameInterpolationField(interpolation)
                : new EnumEditor(),
            Connect = Connect,
            IsStandard = true,
            Owner = registry.Owner,
        });
        Add(registry, typeof(Enum), p => Create(typeof(EnumEditorViewModel<>), p.PropertyType, p), _ => new EnumEditor());
        registry.RegisterValue<FontFamily?, FontFamily?>(p => new FontFamilyEditorViewModel(p), () => new FontFamilyEditor());
        registry.Add(new PropertyEditorRegistration
        {
            ValueType = typeof(FontWeight),
            CreateContext = properties => properties[0] is IPropertyAdapter<FontWeight> property ? new FontWeightEditorViewModel(property) : null,
            CreateControl = (context, surface) => surface.ShowsFields() && context is FontWeightEditorViewModel weight
                ? new FontWeightField(weight)
                : new EnumEditor(),
            Connect = Connect,
            IsStandard = true,
            Owner = registry.Owner,
        });
        Add<DiagonalClippingKeep>(
            registry, p => new EnumEditorViewModel<DiagonalClippingKeep>(p), () => new ChoiceSwitchEditor(), surface => !surface.IsInNode());
        Add<DrawableSizing>(
            registry, p => new DrawableSizingEditorViewModel(p), () => new ChoiceSwitchEditor(), surface => !surface.IsInNode());
        Add<TextWrapping>(registry, p => new TextWrappingEditorViewModel(p), () => new TextWrappingEditor());
        Add<ICoreList<FontVariation>>(registry, p => new FontAxesEditorViewModel(p), () => new FontAxesEditor());
        Add<FontFeatures>(registry, p => new FontFeaturesEditorViewModel(p), () => new FontFeaturesEditor());
        registry.RegisterValue<FileInfo, FileInfo?>(p => new StorageFileEditorViewModel(p), () => new StorageFileEditor());
        Add(registry, typeof(IFileSource), CreateFileSourceEditor, _ => new StorageFileEditor());

        registry.RegisterValue<Color, AColor>(p => new ColorEditorViewModel(p), () => new ColorEditor());
        registry.RegisterValue<GradingColor, GradingColor>(p => new GradingColorEditorViewModel(p), () => new GradingColorEditor());

        registry.RegisterValue<Point, (float, float)>(VectorEditors.Point, () => new Vector2Editor<float>());
        registry.RegisterValue<Size, (float, float)>(VectorEditors.Size, () => new Vector2Editor<float>());
        registry.RegisterValue<Vector2, (float, float)>(VectorEditors.Vector2, () => new Vector2Editor<float>());
        registry.RegisterValue<Graphics.Vector, (float, float)>(VectorEditors.Vector, () => new Vector2Editor<float>());
        registry.RegisterValue<PixelPoint, (int, int)>(VectorEditors.PixelPoint, () => new Vector2Editor<int>());
        registry.RegisterValue<PixelSize, (int, int)>(VectorEditors.PixelSize, () => new Vector2Editor<int>());
        registry.RegisterValue<RelativePoint, RelativePoint>(p => new RelativePointEditorViewModel(p), () => new RelativePointEditor());
        registry.RegisterValue<RelativeRect, RelativeRect>(p => new RelativeRectEditorViewModel(p), () => new RelativeRectEditor());
        registry.RegisterValue<Vector3, (float, float, float)>(VectorEditors.Vector3, () => new Vector3Editor<float>());
        registry.RegisterValue<Vector4, (float, float, float, float)>(VectorEditors.Vector4, () => new Vector4Editor<float>());
        registry.RegisterValue<Thickness, (float, float, float, float)>(
            VectorEditors.Thickness, () => new Vector4Editor<float> { Theme = FindTheme("ThicknessEditorStyle") });
        registry.RegisterValue<Rect, (float, float, float, float)>(VectorEditors.Rect, () => new Vector4Editor<float>());
        registry.RegisterValue<PixelRect, (int, int, int, int)>(VectorEditors.PixelRect, () => new Vector4Editor<int>());
        registry.RegisterValue<CornerRadius, (float, float, float, float)>(
            VectorEditors.CornerRadius, () => new Vector4Editor<float> { Theme = FindTheme("CornerRadiusEditorStyle") });

        registry.Add(new PropertyEditorRegistration
        {
            ValueType = typeof(MediaTime),
            CreateContext = properties => properties[0] is IPropertyAdapter<MediaTime> property && SecondsEditorViewModel.Edits(property)
                ? new SecondsEditorViewModel(property)
                : null,
            CreateControl = (_, surface) => surface == PropertyEditorSurface.Panel || surface.ShowsFields()
                ? CreateNumberField<double>()
                : new NumberEditor<double>(),
            Connect = Connect,
            IsStandard = true,
            Owner = registry.Owner,
        });
        registry.RegisterValue<MediaTime, MediaTime>(p => new MediaTimeEditorViewModel(p), () => new MediaTimeEditor());
        Add(registry, typeof(Easing), p => Create(typeof(EasingEditorViewModel<>), p.PropertyType, p), _ => new EasingEditor());

        Add<ImageSource?>(registry, p => new ImageSourceEditorViewModel(p), () => new ImageSourceEditor());
        Add<VideoSource?>(registry, p => new VideoSourceEditorViewModel(p), () => new VideoSourceEditor());
        Add<SoundSource?>(registry, p => new SoundSourceEditorViewModel(p), () => new SoundSourceEditor());
        AddWithField<TextureSource?>(
            registry, p => new TextureSourceEditorViewModel(p), () => new TextureSourceEditor(), () => new TextureField(),
            sharesRow: false, createHeading: () => new TextureSourceEditor());
        Add<ModelSource?>(registry, p => new ModelSourceEditorViewModel(p), () => new ModelSourceEditor());
        Add<CubeSource?>(registry, p => new CubeSourceEditorViewModel(p), () => new CubeSourceEditor());
        Add<HtmlSource?>(registry, p => new HtmlSourceEditorViewModel(p), () => new HtmlSourceEditor());

        AddWithField<Brush?>(
            registry, p => new BrushEditorViewModel(p), () => new BrushEditor(), () => new BrushEditor(BrushEditorForm.Field),
            createHeading: () => new BrushEditor(BrushEditorForm.Heading));
        AddWithField<Pen?>(
            registry, p => new PenEditorViewModel(p), () => new PenEditor(), () => new PenField(),
            createHeading: () => new PenEditor(isHeading: true));
        Add<FilterEffect?>(registry, p => new FilterEffectEditorViewModel(p), () => new FilterEffectEditor());
        Add<Geometry?>(registry, p => new GeometryEditorViewModel(p), () => new GeometryEditor());
        Add<AudioEffect?>(registry, p => new AudioEffectEditorViewModel(p), () => new AudioEffectEditor());
        Add<Transform?>(registry, p => new TransformEditorViewModel(p), () => new TransformEditor());
        Add<CurveMap>(registry, p => new CurveMapEditorViewModel(p), () => new CurveMapEditor());
        Add<MeshWarpGrid>(registry, p => new MeshWarpGridEditorViewModel(p), () => new MeshWarpGridEditor());
        Add<ICoreList<GradientStop>>(registry, p => new GradientStopsEditorViewModel(p), () => new GradientStopsEditor());
        Add<ICoreList<PuppetPin>>(registry, p => new ListEditorViewModel<PuppetPin>(p), () => new PuppetPinsEditor());
        registry.Add(new PropertyEditorRegistration
        {
            ValueType = typeof(ICoreList<ScriptParameter>),
            CreateContext = properties => properties[0] is IPropertyAdapter<ICoreList<ScriptParameter>> property
                ? new ScriptParametersEditorViewModel(property)
                : null,
            CreateControl = (_, surface) => new ScriptParametersEditor(surface),
            Connect = Connect,
            IsStandard = true,
            Owner = registry.Owner,
        });
        Add(registry, typeof(ICoreList<Reference<TimelineLayer>>),
            p => p.GetEngineProperty() is IListProperty<Reference<TimelineLayer>> sources
                ? new DuckingSourceLayersEditorViewModel(p, sources)
                : null,
            _ => new DuckingSourceLayersEditor());
        AddWithField<DisplacementMapTransform?>(
            registry, p => new DisplacementMapTransformEditorViewModel(p),
            () => new DisplacementMapTransformEditor(), () => new DisplacementMapTransformField(), sharesRow: false);
        Add(registry, typeof(IList), CreateListEditor, _ => new ListEditor());
        Add<GraphModel?>(registry, p => new GraphModelEditorViewModel(p), () => new GraphModelEditor());
        Add(registry, typeof(CoreObject), p => Create(typeof(CoreObjectEditorViewModel<>), p.PropertyType, p), _ => new CoreObjectEditor());

        registry.Add(new PropertyEditorRegistration
        {
            Tier = PropertyEditorTier.Choices,
            CreateContext = properties => properties[0].GetAttributes().OfType<ChoicesProviderAttribute>().FirstOrDefault() is { } choices
                ? Create(typeof(ProvidedChoiceEditorViewModel<,>), properties[0].PropertyType, choices.ProviderType, properties[0])
                : null,
            CreateControl = (_, _) => new EnumEditor(),
            Connect = Connect,
            IsStandard = true,
            Owner = registry.Owner,
        });

        // The editors of list items, which take the place of the ones above in a list.
        AddListItem<PuppetPin?>(registry, p => new PuppetPinItemViewModel(p), () => new PuppetPinItemEditor());
        AddListItem<FilterEffect?>(registry, p => new FilterEffectEditorViewModel(p), () => new FilterEffectListItemEditor());
        AddListItem<PathSegment?>(registry, p => new PathSegmentEditorViewModel(p), () => new PathOperationListItemEditor());
        AddListItem<PathFigure>(registry, p => new PathFigureEditorViewModel(p), () => new PathFigureListItemEditor());
        AddListItem<AudioEffect?>(registry, p => new AudioEffectEditorViewModel(p), () => new AudioEffectListItemEditor());
        AddListItem<Transform?>(registry, p => new TransformEditorViewModel(p), () => new TransformListItemEditor());
        Add(registry, typeof(IFileSource), CreateFileSourceEditor, _ => new StorageFileEditor(), listItemOnly: true);
        Add(registry, typeof(CoreObject), p => Create(typeof(CoreObjectEditorViewModel<>), p.PropertyType, p), _ => new CoreObjectListItemEditor(), listItemOnly: true);
    }

    // The row of the properties that make a TValue, which toEdit and fromEdit turn into the editor's value and back. Among the
    // fields of the element panel two properties have half a row each, and three are a row of a table, which isField is for.
    private static void Combined<T, TValue, TEdit>(PropertyEditorRegistry registry,
        Func<TValue, TEdit> toEdit, Func<TEdit, TValue> fromEdit, Func<Control> createControl, bool isField = false)
        where T : struct, INumber<T>
        where TValue : struct
        where TEdit : struct
    {
        registry.Add(new PropertyEditorRegistration
        {
            Tier = PropertyEditorTier.Match,
            Match = MatchCombined<T, TValue>,
            CreateContext = properties => new CombinedEditorViewModel<T, TValue, TEdit>(
                [.. properties.Cast<IAnimatablePropertyAdapter<T>>()], toEdit, fromEdit),
            CreateControl = (_, _) => createControl(),
            Connect = Connect,
            IsStandard = true,
            ShowsOn = surface => surface == PropertyEditorSurface.Panel || (isField && surface == PropertyEditorSurface.Field),
            Owner = registry.Owner,
        });
    }

    // Waits until the panel reaches the transform, so that its fields take its place. The panel shows where a drawable is in a
    // section of its own, together with how that is aligned.
    private static IReadOnlyList<IPropertyAdapter> MatchTransform(IReadOnlyList<IPropertyAdapter> properties)
    {
        if (properties.FirstOrDefault() is not IPropertyAdapter<Transform?> transform
            || transform.GetEngineProperty() is not IExpressionProperty { IsReference: false } property
            || property.GetOwnerObject() is not { } owner || owner is Drawable)
        {
            return [];
        }

        return
        [
            transform,
            .. properties.Where(origin => origin is IPropertyAdapter<RelativePoint>
                && origin.GetEngineProperty() is { Name: nameof(Drawable.TransformOrigin) } point
                && ReferenceEquals(point.GetOwnerObject(), owner)).Take(1),
        ];
    }

    // Waits until the panel reaches the first property, so that the row takes its place. The row is a view of the
    // PropertyPair of its first property, so it takes the properties that pair joins.
    private static IReadOnlyList<IPropertyAdapter> MatchCombined<T, TValue>(IReadOnlyList<IPropertyAdapter> properties)
        where T : struct
        where TValue : struct
    {
        if (properties.FirstOrDefault() is not IAnimatablePropertyAdapter<T> first
            || !first.GetAttributes().OfType<CombinedEditorAttribute>().Any()
            || first.GetEngineProperty() is not { } property
            || PropertyPair.Find(property) is not PropertyPair<T, TValue> pair
            || !ReferenceEquals(pair.Properties[0], property))
        {
            return [];
        }

        int count = pair.Properties.Count;
        var matched = new List<IPropertyAdapter>(count) { first };
        for (int i = 1; i < count; i++)
        {
            IProperty member = pair.Properties[i];
            if (properties.FirstOrDefault(p => p is IAnimatablePropertyAdapter<T> && ReferenceEquals(p.GetEngineProperty(), member))
                is not { } other)
            {
                return [];
            }

            matched.Add(other);
        }

        return matched;
    }

    // In the panel and in a node a number's box also takes a drag, and is a slider where the number has a range; elsewhere it is
    // plain.
    private static void Number<T>(PropertyEditorRegistry registry)
        where T : struct, INumber<T>
    {
        registry.Add(new PropertyEditorRegistration
        {
            ValueType = typeof(T),
            CreateContext = properties => properties[0] is IPropertyAdapter<T> property
                ? new NumberEditorViewModel<T>(property)
                : null,
            CreateControl = (context, surface) => surface == PropertyEditorSurface.Panel || surface.ShowsFields()
                ? CreateNumberField(context as NumberEditorViewModel<T>)
                : new NumberEditor<T>(),
            Connect = Connect,
            IsStandard = true,
            Owner = registry.Owner,
        });
    }

    private static NumberSliderEditor<T> CreateNumberField<T>(NumberEditorViewModel<T>? viewModel)
        where T : struct, INumber<T>
    {
        NumberSliderEditor<T> field = CreateNumberField<T>();
        if (viewModel is { Choices: not null }) field.ValueListContent = new ValueListButton<T>(viewModel, viewModel.ListChoices);
        return field;
    }

    private static void TextBoxNumber<T>(PropertyEditorRegistry registry, Func<TextBlock, IProperty<T>[]> getNumbers)
        where T : struct, INumber<T>
    {
        registry.Add(new PropertyEditorRegistration
        {
            ValueType = typeof(T),
            CreateContext = properties => properties[0] is IPropertyAdapter<T> property
                && property.GetEngineProperty() is { } number
                && number.GetOwnerObject() is TextBlock text
                && getNumbers(text).Contains(number)
                    ? new TextBoxNumberEditorViewModel<T>(property)
                    : null,
            CreateControl = (_, _) => CreateNumberField<T>(),
            Connect = Connect,
            IsStandard = true,
            ShowsOn = surface => surface.ShowsFields(),
            Owner = registry.Owner,
        });
    }

    private static NumberSliderEditor<T> CreateNumberField<T>()
        where T : struct, INumber<T>
        => new() { Theme = FindTheme("NumberSliderFieldEditorTheme") };

    private static void Add<T>(
        PropertyEditorRegistry registry, Func<IPropertyAdapter<T>, IPropertyEditorContext> createContext, Func<Control> createControl,
        Func<PropertyEditorSurface, bool>? showsOn = null)
        => Add(registry, typeof(T), p => p is IPropertyAdapter<T> typed ? createContext(typed) : null, _ => createControl(), showsOn: showsOn);

    // For an editor that has a control of its own in the element panel, which shares a row with another if it is a swatch. One
    // whose field opens a window needs a heading for nodes, which opens in place: there what the value has takes wires too, and a
    // window has no ports for them.
    private static void AddWithField<T>(
        PropertyEditorRegistry registry, Func<IPropertyAdapter<T>, IPropertyEditorContext> createContext,
        Func<Control> createControl, Func<Control> createField, bool sharesRow = true, Func<Control>? createHeading = null)
    {
        registry.Add(new PropertyEditorRegistration
        {
            ValueType = typeof(T),
            CreateContext = properties => properties[0] is IPropertyAdapter<T> typed ? createContext(typed) : null,
            CreateControl = (context, surface) =>
            {
                if (!surface.ShowsFields()) return createControl();
                if (surface.IsInNode() && createHeading is not null) return createHeading();

                Control field = createField();
                if (sharesRow)
                {
                    PropertyFieldsPanel.SetSharedRow(
                        field, new SharedRowField((context as PropertyEditorViewModel)?.HeaderWithoutUnit, ValueWidth: 60));
                }

                return field;
            },
            Connect = Connect,
            IsStandard = true,
            Owner = registry.Owner,
        });
    }

    private static void AddListItem<T>(PropertyEditorRegistry registry, Func<IPropertyAdapter<T>, IPropertyEditorContext> createContext, Func<Control> createControl)
        => Add(registry, typeof(T), p => p is IPropertyAdapter<T> typed ? createContext(typed) : null, _ => createControl(), listItemOnly: true);

    private static void Add(
        PropertyEditorRegistry registry,
        Type valueType,
        Func<IPropertyAdapter, IPropertyEditorContext?> createContext,
        Func<IPropertyEditorContext, Control?> createControl,
        bool listItemOnly = false,
        Func<PropertyEditorSurface, bool>? showsOn = null)
    {
        registry.Add(new PropertyEditorRegistration
        {
            ValueType = valueType,
            CreateContext = properties => createContext(properties[0]),
            CreateControl = (context, _) => createControl(context),
            Connect = Connect,
            IsStandard = true,
            HasListItemControl = listItemOnly,
            IsListItemOnly = listItemOnly,
            ShowsOn = showsOn,
            Owner = registry.Owner,
        });
    }

    private static void Connect(IPropertyEditorContext context, Control control)
        => (context as PropertyEditorViewModel)?.TryConnect(control);

    private static readonly ConcurrentDictionary<(Type GenericDef, Type Arg1, Type? Arg2), Func<IPropertyAdapter, IPropertyEditorContext?>> s_contextFactories = [];

    static BuiltInPropertyEditors()
    {
        TypeUnloadNotifier.TypesUnloading += OnTypesUnloading;
    }

    private static void OnTypesUnloading(Type[] types)
    {
        foreach (var key in s_contextFactories.Keys)
        {
            if (Array.Exists(types, t =>
                    TypeUnloadNotifier.ContainsTypeRecursive(key.GenericDef, t)
                    || TypeUnloadNotifier.ContainsTypeRecursive(key.Arg1, t)
                    || (key.Arg2 is not null && TypeUnloadNotifier.ContainsTypeRecursive(key.Arg2, t))))
            {
                s_contextFactories.TryRemove(key, out _);
            }
        }
    }

    private static IPropertyEditorContext? Create(Type viewModelType, Type typeArgument, IPropertyAdapter property)
        => CreateCached(viewModelType, typeArgument, null, property);

    private static IPropertyEditorContext? Create(Type viewModelType, Type typeArgument1, Type typeArgument2, IPropertyAdapter property)
        => CreateCached(viewModelType, typeArgument1, typeArgument2, property);

    private static IPropertyEditorContext? CreateCached(Type viewModelType, Type arg1, Type? arg2, IPropertyAdapter property)
    {
        var factory = s_contextFactories.GetOrAdd((viewModelType, arg1, arg2), static key =>
        {
            Type concrete = key.Arg2 is null
                ? key.GenericDef.MakeGenericType(key.Arg1)
                : key.GenericDef.MakeGenericType(key.Arg1, key.Arg2);
            ConstructorInfo? ctor = concrete.GetConstructors()
                .FirstOrDefault(c => c.GetParameters().Length == 1);
            if (ctor is null)
                return p => Activator.CreateInstance(concrete, p) as IPropertyEditorContext;

            ParameterExpression param = Expression.Parameter(typeof(IPropertyAdapter), "property");
            NewExpression call = Expression.New(
                ctor,
                Expression.Convert(param, ctor.GetParameters()[0].ParameterType));
            return Expression.Lambda<Func<IPropertyAdapter, IPropertyEditorContext?>>(
                Expression.Convert(call, typeof(IPropertyEditorContext)), param).Compile();
        });
        return factory(property);
    }

    private static bool CanCreateFileSource(Type type)
    {
        return type.IsClass && !type.IsAbstract && !type.ContainsGenericParameters
            && type.IsAssignableTo(typeof(IFileSource)) && type.GetConstructor(Type.EmptyTypes) != null;
    }

    private static IPropertyEditorContext? CreateFileSourceEditor(IPropertyAdapter property)
        => CanCreateFileSource(property.PropertyType) ? Create(typeof(FileSourceEditorViewModel<>), property.PropertyType, property) : null;

    private static IPropertyEditorContext? CreateListEditor(IPropertyAdapter property)
    {
        Type? interfaceType = Array.Find(
            property.PropertyType.GetInterfaces(), x => x.IsGenericType && x.GetGenericTypeDefinition() == typeof(IList<>));
        return interfaceType?.GenericTypeArguments.FirstOrDefault() is { } itemType
            ? Create(typeof(ListEditorViewModel<>), itemType, property)
            : null;
    }

    private static readonly ConditionalWeakTable<Avalonia.Application, ConcurrentDictionary<string, ControlTheme>> s_themeCache = new();

    private static ControlTheme FindTheme(string key)
    {
        Avalonia.Application app = Avalonia.Application.Current!;
        var cache = s_themeCache.GetOrCreateValue(app);
        return cache.GetOrAdd(key, static (k, a) => (ControlTheme)a.FindResource(k)!, app);
    }
}

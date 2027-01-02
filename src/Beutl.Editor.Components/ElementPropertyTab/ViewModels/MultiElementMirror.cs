using System.Collections;
using System.Reactive;
using System.Text;
using System.Text.Json.Nodes;
using Beutl.Animation;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Graphics3D.Models;
using Beutl.Graphics3D.Textures;
using Beutl.IO;
using Beutl.Logging;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.PropertyAdapters;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;

namespace Beutl.Editor.Components.ElementPropertyTab.ViewModels;

// Runs the edits of the copy's editors on each element too: setting a value, adding a keyframe, animating a property,
// setting an expression or separating components. An edit reads the values it works on, so each element runs it through
// an editor of its own on its own values, while the element the copy was made from takes what the copy's editor did.
// Times move with the element: a keyframe added at the playhead lies as far into each element as into the one shown, and
// a value goes to the keyframe that element's editor edits or adds there.
internal sealed class MultiElementMirror : IPropertyEditorMirror, IDisposable
{
    // How many elements the description of differing values names.
    private const int MaxListedElements = 8;
    private static readonly object s_missing = new();
    private readonly MultiElementReplicator _replicator;
    private readonly MultiElementCorrespondence _correspondence;
    private readonly IReadOnlyList<Element> _compared;
    private readonly IObservable<Unit> _valuesChanged;
    private readonly IServiceProvider _services;
    private readonly IEditorClock? _clock;
    private readonly Scene? _scene;
    // The editors of the other elements a dragged value goes through, until it is set.
    private readonly Dictionary<PropertyEditorViewModel, TargetEditor[]> _targets = new(ReferenceEqualityComparer.Instance);
    private bool _running;
    private static readonly ILogger s_logger = Log.CreateLogger<MultiElementMirror>();

    // compared are the elements whose values the editors compare with the one they show.
    public MultiElementMirror(
        MultiElementReplicator replicator, MultiElementCorrespondence correspondence, IReadOnlyList<Element> compared,
        IObservable<Unit> valuesChanged, IServiceProvider services)
    {
        _replicator = replicator;
        _correspondence = correspondence;
        _compared = compared;
        _valuesChanged = valuesChanged;
        _services = services;
        _clock = services.GetService<IEditorClock>();
        _scene = services.GetService<Scene>();
    }

    public bool Run(
        PropertyEditorViewModel editor, Action<PropertyEditorViewModel, MediaTime> command, bool commit = true,
        string? commitName = null)
        => Run(editor, command, commit, commitName, null);

    private bool Run(
        PropertyEditorViewModel editor, Action<PropertyEditorViewModel, MediaTime> command, bool commit, string? commitName,
        MultiElementCounterparts? counterparts)
    {
        if (_running || editor.IsDisposed) return false;

        _running = true;
        bool defers = editor.DefersCommit;
        editor.DefersCommit = true;
        try
        {
            // The others go first, so that what the copy shows next, as the editors of an object that took the place of
            // another, finds its like in each of them.
            TargetEditor[] targets = TargetsOf(editor, counterparts);
            foreach (TargetEditor other in targets)
                command(other.Editor, other.Shift);

            _replicator.RanThemselves = [.. targets.Select(other => other.Target)];
            _replicator.Counterparts = counterparts;
            try
            {
                command(editor, MediaTime.Zero);
            }
            finally
            {
                _replicator.RanThemselves = [];
                _replicator.Counterparts = null;
            }
        }
        finally
        {
            editor.DefersCommit = defers;
            _running = false;
        }

        if (commit)
        {
            // An element that lacked what the editor edits holds it from now on, as the copy does.
            if (_targets.GetValueOrDefault(editor)?.Any(other => other.JoinsWithEdit) == true)
                _replicator.TellStructureChanged();

            // An edit that is set can change what the elements hold, which the next edit's editors follow.
            Forget();
            editor.Commit(commitName);
        }

        return true;
    }

    public object? CopyValue(object? value) => _replicator.CopyValue(value, exact: false);

    public IPropertyEditorMirror? WithCounterparts(CoreObject obj, IProperty property, Func<IProperty, CoreObject?> find)
    {
        var counterparts = new MultiElementCounterparts(obj, element =>
            property.GetOwnerObject() is { } owner
            && _correspondence.Find(owner, element) is { } counterpart
            && MultiElementCorrespondence.FindProperty(counterpart, property) is { } own
                ? find(own)
                : null);
        return _compared.All(element => counterparts.Find(element) is not null) ? new CounterpartMirror(this, counterparts) : null;
    }

    public IReadOnlyList<CoreObject?> FindOthers(CoreObject obj)
        => [.. _compared.Select(element => _correspondence.Find(obj, element))];

    public void RunAlone(Action command)
    {
        IReadOnlyCollection<Element> before = _replicator.RanThemselves;
        _replicator.RanThemselves = [.. _replicator.EditableOthers()];
        try
        {
            command();
        }
        finally
        {
            _replicator.RanThemselves = before;
        }

        // The editors of the others can be about what the command has replaced.
        if (!_running) Forget();
    }

    public IObservable<ElementValueDifference?> ObserveDifference(PropertyEditorViewModel editor) => ObserveDifference(editor, null);

    private IObservable<ElementValueDifference?> ObserveDifference(PropertyEditorViewModel editor, MultiElementCounterparts? counterparts)
        => _valuesChanged
            .StartWith(Unit.Default)
            .Select(_ => FindDifference(editor, counterparts))
            .DistinctUntilChanged();

    // Lets go of the editors of the other elements, after the elements or the playhead changed.
    public void Forget()
    {
        foreach (TargetEditor[] editors in _targets.Values)
        {
            foreach (TargetEditor editor in editors)
                editor.Dispose();
        }

        _targets.Clear();
    }

    public void Dispose() => Forget();

    private TargetEditor[] TargetsOf(PropertyEditorViewModel editor, MultiElementCounterparts? counterparts)
    {
        if (_targets.TryGetValue(editor, out TargetEditor[]? targets))
        {
            foreach (TargetEditor other in targets)
                other.FollowJoining(editor);
            return targets;
        }

        targets = [.. _replicator.EditableOthers()
            .Select(target => TargetEditor.Create(
                editor, target, owner => _correspondence.Find(owner, target, counterparts), _replicator.Copy, _services))
            .OfType<TargetEditor>()];
        _targets[editor] = targets;
        return targets;
    }

    private ElementValueDifference? FindDifference(PropertyEditorViewModel editor, MultiElementCounterparts? counterparts)
    {
        if (editor.IsDisposed || _compared.Count == 0) return null;

        var properties = new List<IProperty>(editor.EditedProperties.Count);
        foreach (IPropertyAdapter adapter in editor.EditedProperties)
        {
            if (adapter.GetEngineProperty() is not { } property || property.GetOwnerObject() is null) return null;
            properties.Add(property);
        }

        if (properties.Count == 0) return null;

        object?[] shown = [.. properties.Select(property => ShownValue(property, MediaTime.Zero))];
        List<(Element Element, object?[] Values)>? differing = null;
        foreach (Element element in _compared)
        {
            MediaTime shift = element.Start.Value - _replicator.Copy.Start.Value;
            object?[] values = [.. properties.Select(property => OtherValue(property, element, shift, counterparts))];
            if (!values.SequenceEqual(shown, ValueComparer.Instance))
                (differing ??= []).Add((element, values));
        }

        if (differing is null) return null;

        var text = new StringBuilder(MessageStrings.MultipleElements_ValuesDiffer);
        AppendValues(text, _replicator.Shown, shown);
        foreach ((Element element, object?[] values) in differing.Take(MaxListedElements - 1))
            AppendValues(text, element, values);

        if (differing.Count > MaxListedElements - 1)
        {
            text.AppendLine().Append(string.Format(
                CultureInfo.CurrentCulture, MessageStrings.MultipleElements_MoreValues, differing.Count - (MaxListedElements - 1)));
        }

        return new ElementValueDifference(
            text.ToString(), differing.Aggregate(0, (components, other) => components | DifferingComponents(shown, other.Values)));
    }

    // One value has its components; several of them, such as an X and a Y, are the components.
    private static int DifferingComponents(object?[] shown, object?[] values)
    {
        if (shown is [var value])
        {
            return (value, values[0]) switch
            {
                (ExpressionValue a, ExpressionValue b) when a.Source == b.Source => ComponentAnimations.FindDifferingComponents(a.Value, b.Value),
                var (a, b) => ComponentAnimations.FindDifferingComponents(a, b),
            };
        }

        return shown.Index().Where(part => !ValueComparer.Instance.Equals(part.Item, values[part.Index])).Sum(part => 1 << part.Index);
    }

    private object? OtherValue(IProperty property, Element element, MediaTime shift, MultiElementCounterparts? counterparts)
    {
        if (property.GetOwnerObject() is not { } owner
            || _correspondence.Find(owner, element, counterparts) is not { } targetOwner
            || MultiElementCorrespondence.FindProperty(targetOwner, property) is not { } targetProperty)
        {
            return s_missing;
        }

        // Keyframes on the scene's clock lie at the same time in every element; the element's own clock decides.
        if (targetProperty.GetPropertyAnimation() is IKeyFrameAnimation { UseGlobalClock.Value: true })
            shift = MediaTime.Zero;

        return ShownValue(targetProperty, shift);
    }

    // What an editor of property shows with the playhead moved by shift: its expression and the value below it, or the value
    // alone, which is what its keyframes make there or its own.
    private object? ShownValue(IProperty property, MediaTime shift)
    {
        MediaTime time = (_clock?.CurrentTime.Value ?? MediaTime.Zero) + shift;
        object? value = property.GetPropertyAnimation() switch
        {
            null or IKeyFrameAnimation { KeyFrames.Count: 0 } => property.Value,
            { } animation => AnimationOperations.GetEditingValue(animation, time, _scene),
        };
        if (property is IExpressionProperty { HasExpression: true } expressionProperty)
            return new ExpressionValue(DescribeExpression(expressionProperty.SerializeExpression()), value);

        return value;
    }

    private static string? DescribeExpression(JsonNode? node)
        => node is JsonValue value && value.TryGetValue(out string? source) ? source : node?.ToJsonString();

    private static void AppendValues(StringBuilder text, Element element, object?[] values)
    {
        string label = ToolTabHeaderHelper.ElementLabel(element.Name.Value, element);
        text.AppendLine()
            .Append(string.IsNullOrWhiteSpace(label) ? Strings.Element : label)
            .Append(": ")
            .Append(string.Join(", ", values.Select(Format)));
    }

    private static string Format(object? value) => value switch
    {
        ImageTextureSource { Source.Value: { } image } => Format(image),
        null => "-",
        ExpressionValue expression => $"= {expression.Source} ({Format(expression.Value)})",
        IFileSource file => FindFile(file) is { } uri ? Path.GetFileName(uri.LocalPath) : "-",
        CoreObject obj => TypeDisplayHelpers.GetLocalizedName(obj.GetType()),
        float number => number.ToString("0.###", CultureInfo.CurrentCulture),
        double number => number.ToString("0.###", CultureInfo.CurrentCulture),
        IFormattable formattable => formattable.ToString(null, CultureInfo.CurrentCulture),
        _ when ReferenceEquals(value, s_missing) => "-",
        _ => value.ToString() ?? "-",
    };

    // Where the file is, or null for a source that has none yet.
    private static Uri? FindFile(IFileSource source)
        => source is MediaSource { HasUri: false } or ModelSource { HasUri: false } ? null : source.Uri;

    // An expression and the editable value below it: two properties show the same when both match.
    private readonly record struct ExpressionValue(string? Source, object? Value);

    // Objects are told apart by their type only: an editor of an object property shows of what type it is, and the
    // editors of its properties show what differs inside. Of a file, as in a texture, it shows which one it is. Each element holds a list of
    // its own, so lists are told apart by their items.
    private sealed class ValueComparer : IEqualityComparer<object?>
    {
        public static readonly ValueComparer Instance = new();

        public new bool Equals(object? x, object? y) => (x, y) switch
        {
            (ExpressionValue a, ExpressionValue b) => a.Source == b.Source && Equals(a.Value, b.Value),
            (ImageTextureSource a, ImageTextureSource b) => Equals(a.Source.Value, b.Source.Value),
            (IFileSource a, _) => y is IFileSource b && a.GetType() == b.GetType() && FindFile(a) == FindFile(b),
            (CoreObject a, _) => y is CoreObject b && a.GetType() == b.GetType(),
            (IEnumerable a, IEnumerable b) when x is not string => a.Cast<object?>().SequenceEqual(b.Cast<object?>(), this),
            _ => object.Equals(x, y),
        };

        public int GetHashCode(object? obj) => obj switch
        {
            ExpressionValue e => HashCode.Combine(e.Source, GetHashCode(e.Value)),
            IFileSource file => HashCode.Combine(file.GetType(), FindFile(file)),
            CoreObject => obj.GetType().GetHashCode(),
            _ => obj?.GetHashCode() ?? 0,
        };
    }

    // The mirror for the editors of an object whose place does not tell what stands for it. Another editor of that object, such
    // as one in the list it is an item of, still goes by its place.
    private sealed class CounterpartMirror(MultiElementMirror mirror, MultiElementCounterparts counterparts) : IPropertyEditorMirror
    {
        public bool Run(
            PropertyEditorViewModel editor, Action<PropertyEditorViewModel, MediaTime> command, bool commit = true,
            string? commitName = null)
            => mirror.Run(editor, command, commit, commitName, counterparts);

        public object? CopyValue(object? value) => mirror.CopyValue(value);

        public IPropertyEditorMirror? WithCounterparts(CoreObject obj, IProperty property, Func<IProperty, CoreObject?> find)
            => mirror.WithCounterparts(obj, property, find);

        public IReadOnlyList<CoreObject?> FindOthers(CoreObject obj) => mirror.FindOthers(obj);

        public void RunAlone(Action command) => mirror.RunAlone(command);

        public IObservable<ElementValueDifference?> ObserveDifference(PropertyEditorViewModel editor)
            => mirror.ObserveDifference(editor, counterparts);
    }

    // An editor of one element's properties that are at the places of the copy's, which no control shows.
    private sealed class TargetEditor : IDisposable
    {
        private readonly IReadOnlyList<IPropertyEditorContext?> _contexts;
        private readonly ShiftedClock _clock;
        private PropertyPair? _pair;

        private TargetEditor(
            Element target, PropertyEditorViewModel editor, MediaTime shift, bool joinsWithEdit,
            IReadOnlyList<IPropertyEditorContext?> contexts, ShiftedClock clock)
        {
            Target = target;
            Editor = editor;
            Shift = shift;
            JoinsWithEdit = joinsWithEdit;
            _contexts = contexts;
            _clock = clock;
        }

        public Element Target { get; }

        public PropertyEditorViewModel Editor { get; }

        public MediaTime Shift { get; }

        // Whether the element does not hold what the editor edits until an edit adds it.
        public bool JoinsWithEdit { get; }

        // find gives what stands in target for an object of the copy.
        public static TargetEditor? Create(
            PropertyEditorViewModel editor, Element target, Func<CoreObject, CoreObject?> find, Element copy, IServiceProvider services)
        {
            var adapters = new List<IPropertyAdapter>(editor.EditedProperties.Count);
            IKeyFrameAnimation? targetAnimation = null;
            bool joinsWithEdit = false;
            foreach (IPropertyAdapter source in editor.EditedProperties)
            {
                if (source.GetEngineProperty() is not { } property
                    || property.GetOwnerObject() is not { } owner
                    || find(owner) is not { } targetOwner
                    || MultiElementCorrespondence.FindProperty(targetOwner, property) is not { } targetProperty)
                {
                    return null;
                }

                IPropertyAdapter adapter = PropertyAdapterFactory.CreateAdapter(targetProperty, targetOwner);
                adapters.Add(source is IAdapterForOthers special ? special.CreateFor(targetOwner, adapter) : adapter);
                targetAnimation ??= targetProperty.GetPropertyAnimation() as IKeyFrameAnimation;
                joinsWithEdit |= !MultiElementCorrespondence.IsUnder(targetOwner, target);
            }

            // The target's own clock decides, which a joined row's properties share: the scene's needs no shift.
            MediaTime shift = targetAnimation is { UseGlobalClock.Value: true }
                ? MediaTime.Zero
                : target.Start.Value - copy.Start.Value;
            var clock = new ShiftedClock(services.GetService<IEditorClock>(), shift);
            var targetServices = new TargetServices(services, target, clock);
            IReadOnlyList<IPropertyEditorContext?> contexts = services.GetRequiredService<IPropertyEditorFactory>()
                .CreatePropertyEditorContexts(adapters, targetServices);
            if (Flatten(contexts).FirstOrDefault(context => context.GetType() == editor.GetType())
                is not PropertyEditorViewModel found)
            {
                s_logger.LogWarning(
                    "No {EditorType} was made for element {ElementId}; it receives a copy of the edit instead.",
                    editor.GetType().Name, target.Id.Value);
                Dispose(contexts);
                clock.Dispose();
                return null;
            }

            found.DefersCommit = true;
            // A default the host gave the editor shown, such as a pin's rest position, reads the property it is the
            // default of, so the target's editor takes it too and finds the target's own.
            found.DefaultValueOverride = editor.DefaultValueOverride;
            var made = new TargetEditor(target, found, shift, joinsWithEdit, contexts, clock)
            {
                _pair = editor.EditedProperties.Count > 1 ? PropertyPair.Find(found.EditedProperties[0]) : null,
            };
            made.FollowJoining(editor);
            return made;
        }

        // The properties of another element may stand apart on their own, and take the commands of a joined row as one.
        public void FollowJoining(PropertyEditorViewModel shown)
            => _pair?.JoinForCommand(PropertyPair.Find(shown.EditedProperties[0]) is { IsSeparated.Value: false });

        public void Dispose()
        {
            Dispose(_contexts);
            _pair?.JoinForCommand(false);
            _clock.Dispose();
        }

        private static void Dispose(IReadOnlyList<IPropertyEditorContext?> contexts)
        {
            foreach (IPropertyEditorContext? context in contexts)
            {
                context?.Dispose();
            }
        }

        private static IEnumerable<IPropertyEditorContext> Flatten(IEnumerable<IPropertyEditorContext?> contexts)
        {
            foreach (IPropertyEditorContext? context in contexts)
            {
                if (context is PropertyEditorGroupContext group)
                {
                    foreach (IPropertyEditorContext nested in Flatten(group.Properties))
                        yield return nested;
                }
                else if (context is not null)
                {
                    yield return context;
                }
            }
        }
    }

    // The services of an element's hidden editor: its element, the playhead moved by how much later the element
    // starts, and no tool tab to open or edit to repeat.
    private sealed class TargetServices(IServiceProvider services, Element element, IEditorClock clock)
        : IServiceProvider, IPropertyEditorContextVisitor
    {
        public object? GetService(Type serviceType)
        {
            if (serviceType == typeof(Element)) return element;
            if (serviceType == typeof(IEditorClock)) return clock;
            if (serviceType == typeof(IPropertyEditorMirror)
                || serviceType == typeof(IPropertyEditorControlHost)
                || serviceType == typeof(IEditorContext))
            {
                return null;
            }

            return services.GetService(serviceType);
        }

        public void Visit(IPropertyEditorContext context)
        {
        }
    }

    // The playhead as an element that starts shift later sees it. A hidden editor never moves it.
    private sealed class ShiftedClock : IEditorClock, IDisposable
    {
        private readonly ReadOnlyReactivePropertySlim<MediaTime> _currentTime;
        private readonly ReactivePropertySlim<MediaTime> _maximumTime;

        public ShiftedClock(IEditorClock? clock, MediaTime shift)
        {
            _currentTime = (clock?.CurrentTime ?? Observable.Return(MediaTime.Zero))
                .Select(time => time + shift)
                .ToReadOnlyReactivePropertySlim();
            _maximumTime = new ReactivePropertySlim<MediaTime>(clock?.MaximumTime.Value ?? MediaTime.Zero);
        }

        public IReadOnlyReactiveProperty<MediaTime> CurrentTime => _currentTime;

        public IReadOnlyReactiveProperty<MediaTime> MaximumTime => _maximumTime;

        public void Seek(MediaTime time)
        {
        }

        public void Dispose()
        {
            _currentTime.Dispose();
            _maximumTime.Dispose();
        }
    }
}

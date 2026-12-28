using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Beutl.AgentToolkit.Tools;
using Beutl.Animation;
using Beutl.Editor;
using Beutl.Editor.Components.AgentTab;
using Beutl.Editor.Infrastructure;
using Beutl.Editor.Operations;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Transformation;
using Beutl.Language;
using Beutl.ProjectSystem;
using Beutl.ViewModels;

namespace Beutl.AgentHost;

// Tells the marks of an editor what agents change in its scene, which it reads from the history: every edit is there with who
// made it, whichever way it came.
internal sealed class AgentEditObserver : IDisposable
{
    private static readonly ConditionalWeakTable<HistoryManager, AgentEditObserver> s_observers = new();

    private readonly HistoryManager _history;
    private readonly Scene _scene;
    private readonly AgentEditMarks _marks;
    private readonly IDisposable _subscription;
    // The newest commit there was, and the newest that is not undone.
    private long _lastCommit;
    private long _appliedCommit;
    private int _redoCount;

    private AgentEditObserver(HistoryManager history, Scene scene, AgentEditMarks marks)
    {
        _history = history;
        _scene = scene;
        _marks = marks;
        _lastCommit = _appliedCommit = history.PeekUndo()?.CommitSequence ?? 0;
        _redoCount = history.RedoCount;
        _subscription = history.StateChanged.Subscribe(_ => OnHistoryChanged());
    }

    public static AgentEditMarks CreateMarks(EditViewModel editor)
    {
        var marks = new AgentEditMarks();
        var observer = new AgentEditObserver(editor.HistoryManager, editor.Scene, marks);
        marks.Source = observer;
        s_observers.AddOrUpdate(editor.HistoryManager, observer);
        return marks;
    }

    // The scene of the Agent tab, where the turn most likely edits. It can edit others as well.
    public static void BeginTurn(HistoryManager? history, Guid turnId)
    {
        if (history is not null && s_observers.TryGetValue(history, out AgentEditObserver? observer)) observer._marks.BeginTurn(turnId);
    }

    public static void EndTurn(Guid turnId)
    {
        foreach ((_, AgentEditObserver observer) in s_observers) observer._marks.EndTurn(turnId);
    }

    public void Dispose()
    {
        _subscription.Dispose();
        s_observers.Remove(_history);
    }

    private void OnHistoryChanged()
    {
        int redoCount = _history.RedoCount;
        bool isUndone = redoCount > _redoCount;
        _redoCount = redoCount;
        HistoryOrigin current = HistoryOriginScope.CurrentOrUser;
        HistoryTransaction[] applied = _history.GetUndoTransactionsSnapshot();
        // What is redone is the work of who redoes it.
        (HistoryOrigin Author, HistoryTransaction Commit)[] edits =
        [
            .. applied.Where(commit => commit.CommitSequence > _appliedCommit)
                .Select(commit => (commit.CommitSequence > _lastCommit ? commit.Origin : current, commit)),
        ];
        _appliedCommit = applied is [.., var last] ? last.CommitSequence : 0;
        _lastCommit = Math.Max(_lastCommit, _appliedCommit);

        if (isUndone) _marks.Revert(_appliedCommit);
        if ((isUndone && current.Kind == HistoryOriginKind.User) || edits.Any(edit => edit.Author.Kind == HistoryOriginKind.User))
            _marks.DismissFinished();

        foreach ((HistoryOrigin author, HistoryTransaction commit) in edits.Where(edit => edit.Author.Kind != HistoryOriginKind.User))
            _marks.Show(author, Describe(_scene, commit.Operations), commit.CommitSequence);
    }

    // Each element once, in the order that they were changed in.
    internal static ImmutableArray<AgentElementEdit> Describe(Scene scene, IReadOnlyList<ChangeOperation> operations)
    {
        var edits = new List<AgentElementEdit>();
        // An edit also swaps values that it leaves alone for equal copies; see HistoryChangeSummarizer.
        var copies = new HashSet<CoreObject>(ReferenceEqualityComparer.Instance);
        foreach (ChangeOperation operation in operations)
        {
            switch (operation)
            {
                case IUpdatePropertyValueOperation update when !HistoryChangeSummarizer.IsWithin(update.Object, copies):
                    if (update.NewValue is CoreObject value)
                    {
                        // What is set in the new object is a part of this change.
                        copies.Add(value);
                        if (HistoryChangeSummarizer.IsEqualCopy(update.OldValue, value)) break;
                    }

                    AddChange(update.Object, FindNames(update.Object, NameOf(update.PropertyPath), update.OldValue, update.NewValue));
                    break;

                case ICollectionChangeOperation { Object: Scene } collection:
                    foreach (Element element in collection.Items.OfType<Element>())
                    {
                        switch ((collection as ICollectionChangeKindSource)?.Kind)
                        {
                            case CollectionChangeKind.Added:
                                Set(element, AgentElementChange.Added, []);
                                break;
                            case CollectionChangeKind.Removed:
                                Set(element, AgentElementChange.Removed, []);
                                break;
                        }
                    }

                    break;

                case ICollectionChangeOperation collection when !HistoryChangeSummarizer.IsWithin(collection.Object, copies):
                    // The position of an object that had none is a transform more.
                    Transform[] transforms = [.. collection.Items.OfType<Transform>()];
                    AddChange(collection.Object, transforms.Length > 0
                        ? transforms.Select(NameOfTransform)
                        : FindNames(collection.Object, NameOf(collection.PropertyPath), null, null));
                    break;

                case UpdateNodeMemberOperation { NodeMember: CoreObject member } update:
                    AddChange(member, FindNames(member, NameOf(update.PropertyPath), null, null));
                    break;

                case UpdateSplineEasingOperation { Parent: { } parent }:
                    AddChange(parent, FindNames(parent, "", null, null));
                    break;

                case UpdateSpringEasingOperation { Parent: { } parent }:
                    AddChange(parent, FindNames(parent, "", null, null));
                    break;
            }
        }

        return [.. edits];

        void AddChange(CoreObject changed, IEnumerable<string> names)
        {
            Element? element = changed as Element ?? (changed as IHierarchical)?.EnumerateAncestors<Element>().LastOrDefault(item => scene.Children.Contains(item));
            if (element is null || !scene.Children.Contains(element)) return;

            int index = edits.FindIndex(edit => edit.Element == element);
            if (index < 0)
                edits.Add(new AgentElementEdit(element, AgentElementChange.Changed, [.. names.Distinct()]));
            else if (edits[index].Change == AgentElementChange.Changed)
                edits[index] = edits[index] with { Properties = [.. edits[index].Properties.Union(names)] };
        }

        void Set(Element element, AgentElementChange change, ImmutableArray<string> names)
        {
            edits.RemoveAll(edit => edit.Element == element);
            edits.Add(new AgentElementEdit(element, change, names));
        }
    }

    private static string NameOf(string propertyPath) => PropertyPathHelper.Parse(propertyPath).Name;

    // What the property panel calls the change: the property of the element's object that holds what was changed, and in it the
    // transform or the effect.
    private static IEnumerable<string> FindNames(CoreObject changed, string propertyName, object? oldValue, object? newValue)
    {
        if (changed is Element element)
        {
            return
            [
                propertyName == nameof(Element.ZIndex) ? AgentStrings.EditMark_Layer
                : propertyName == nameof(Element.Name) ? Strings.Name
                : FindProperty(element, propertyName) is { } own ? Property.GetLocalizedName(own) : propertyName,
            ];
        }

        IProperty? property = FindProperty(changed, propertyName);
        if (property is not null && oldValue is Transform oldTransform && newValue is Transform newTransform
            && FindMoved(oldTransform, newTransform) is { Length: > 0 } moved)
        {
            return moved;
        }

        CoreObject current = changed;
        while (true)
        {
            switch (current)
            {
                case Transform and not TransformGroup:
                    return [NameOfTransform((Transform)current)];
                case FilterEffect and not FilterEffectGroup:
                    return [TypeDisplayHelpers.GetLocalizedName(current.GetType())];
            }

            CoreObject? holder = (current as IHierarchical)?.HierarchicalParent?.EnumerateAncestors<CoreObject>().FirstOrDefault();
            if (holder is null or Element)
                return [property is null ? TypeDisplayHelpers.GetLocalizedName(current.GetType()) : Property.GetLocalizedName(property)];

            property = holder.Properties.FirstOrDefault(item => Holds(item, current)) ?? property;
            current = holder;
        }

        static bool Holds(IProperty property, CoreObject value)
            => ReferenceEquals(property.Value, value) || ReferenceEquals(property.GetPropertyAnimation(), value)
                || (property is IListProperty list && list.OfType<object>().Contains(value, ReferenceEqualityComparer.Instance));
    }

    private static IProperty? FindProperty(CoreObject owner, string name) => owner.Properties.FirstOrDefault(property => property.Name == name);

    // A transform that was replaced as a whole is mostly another position, scale or rotation.
    private static string[] FindMoved(Transform oldTransform, Transform newTransform)
    {
        (RotationTransform? oldRotation, ScaleTransform? oldScale, TranslateTransform? oldTranslate) = CanonicalTransformLayout.FindCanonicalTransforms(oldTransform);
        (RotationTransform? rotation, ScaleTransform? scale, TranslateTransform? translate) = CanonicalTransformLayout.FindCanonicalTransforms(newTransform);
        return
        [
            .. new (Transform? Old, Transform? New)[] { (oldTranslate, translate), (oldScale, scale), (oldRotation, rotation) }
                .Where(pair => (pair.New ?? pair.Old) is not null && (pair.New is null || !HistoryChangeSummarizer.IsEqualCopy(pair.Old, pair.New)))
                .Select(pair => NameOfTransform((pair.New ?? pair.Old)!)),
        ];
    }

    private static string NameOfTransform(Transform transform) => transform switch
    {
        TranslateTransform => GraphicsStrings.Position,
        _ => TypeDisplayHelpers.GetLocalizedName(transform.GetType()),
    };
}

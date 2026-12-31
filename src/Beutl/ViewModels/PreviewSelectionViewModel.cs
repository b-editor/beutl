using System.Reactive.Linq;
using Beutl.Configuration;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.PropertyAdapters;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.ViewModels;

// What can be done with what is selected in the preview, for the bar beside it and for the menu.
internal enum PreviewAction
{
    EditText,
    Fill,
    EditPath,
    Fit,
    Replace,
    FlipHorizontally,
    Center,
    Group,
    Duplicate,
    Delete,
    More,
}

// The elements that are selected in the preview, and what they allow. It follows from the properties that the object has, so that it
// also holds for the objects of extensions.
internal sealed class PreviewSelectionViewModel : IPropertyEditorContextVisitor, IServiceProvider, IDisposable
{
    private readonly CompositeDisposable _disposables = [];
    private readonly EditViewModel _editor;

    public PreviewSelectionViewModel(EditViewModel editor, IReadOnlyList<Element> elements, Drawable? drawable)
    {
        _editor = editor;
        Elements = elements;
        Drawable = elements.Count == 1 ? drawable : null;
        CanEdit = (elements.Count == 1 ? ElementEditability.Observe(elements[0], editor.Scene) : Observable.Return(false))
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables);
        CanGroup.DisposeWith(_disposables);
        CanDuplicate.DisposeWith(_disposables);
        CanDelete.DisposeWith(_disposables);

        foreach (IProperty property in Drawable?.Properties ?? [])
        {
            switch (property)
            {
                case IProperty<Brush?> when property.Name == nameof(Shape.Fill):
                    Fill ??= CreateEditor(property) as BrushEditorViewModel;
                    break;
                case IProperty<FrameFit>:
                    Fit ??= CreateEditor(property) as FrameFitEditorViewModel;
                    break;
                case IProperty<VideoSource?> or IProperty<ImageSource?>:
                    Source ??= CreateEditor(property);
                    break;
            }
        }

        FitText = (Fit?.Value.Select(fit => (string?)TypeDisplayHelpers.GetLocalizedName(typeof(FrameFit).GetField(fit.ToString())!))
                ?? Observable.Return<string?>(null))
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposables);
        Refresh();
    }

    public IReadOnlyList<Element> Elements { get; }

    // What the handles are for, or null while several elements are selected.
    public Drawable? Drawable { get; }

    public BrushEditorViewModel? Fill { get; }

    public FrameFitEditorViewModel? Fit { get; }

    // The editor of the file that is shown.
    public IPropertyEditorContext? Source { get; }

    public ReadOnlyReactivePropertySlim<string?> FitText { get; }

    // Whether the one element that is selected is not locked.
    public ReadOnlyReactivePropertySlim<bool> CanEdit { get; }

    public ReactivePropertySlim<bool> CanGroup { get; } = new();

    public ReactivePropertySlim<bool> CanDuplicate { get; } = new();

    public ReactivePropertySlim<bool> CanDelete { get; } = new();

    public bool HasText => Drawable is TextBlock;

    public bool HasFill => Fill is not null;

    public bool HasPath => Drawable is GeometryShape { Data.Value: PathGeometry };

    public bool HasFit => Fit is not null;

    public bool HasSource => Source is not null;

    // The bar has room for what is done often: pictures are turned over, and other objects are put in the middle of the frame, where
    // a picture that fits the frame is anyway.
    public bool CanFlip => HasSource;

    public bool CanCenter => Drawable is not null && !HasFit;

    public bool IsSeveral => Elements.Count > 1;

    public bool IsFor(IReadOnlyList<Element> elements, Drawable? drawable)
        => Elements.SequenceEqual(elements) && (elements.Count > 1 || ReferenceEquals(Drawable, drawable));

    // What is offered, in the order it is shown in.
    public IEnumerable<PreviewAction> Actions => new (PreviewAction Action, bool IsOffered)[]
    {
        (PreviewAction.EditText, HasText),
        (PreviewAction.Fill, HasFill),
        (PreviewAction.EditPath, HasPath),
        (PreviewAction.Fit, HasFit),
        (PreviewAction.Replace, HasSource),
        (PreviewAction.FlipHorizontally, CanFlip),
        (PreviewAction.Center, CanCenter),
        (PreviewAction.Group, IsSeveral),
        (PreviewAction.Duplicate, true),
        (PreviewAction.Delete, true),
        (PreviewAction.More, true),
    }.Where(item => item.IsOffered).Select(item => item.Action);

    public bool IsEnabled(PreviewAction action) => action switch
    {
        PreviewAction.Group => CanGroup.Value,
        PreviewAction.Duplicate => CanDuplicate.Value,
        PreviewAction.Delete => CanDelete.Value,
        PreviewAction.More => true,
        _ => CanEdit.Value,
    };

    // A layer can be locked, or an element moved into a group, while the same elements stay selected.
    public void Refresh()
    {
        Scene scene = _editor.Scene;
        Element[] targets = DuplicateHelper.FindTargets(scene, Elements.Select(element => element.Id.Value));
        CanGroup.Value = IsSeveral && _editor.GetRequiredService<IElementGroupService>().CanGroup(scene, targets);
        CanDuplicate.Value = targets.Any(element => ElementDuplicateService.IsEligibleSource(scene, element));
        // An element whose file recovery keeps cannot be edited, but it can be deleted.
        CanDelete.Value = targets.Any(element => !scene.IsElementLockedByUser(element));
    }

    private IPropertyEditorContext? CreateEditor(IProperty property)
    {
        IPropertyEditorContext? editor = _editor.GetRequiredService<IPropertyEditorFactory>()
            .CreateEditor(PropertyAdapterFactory.CreateAdapter(property, Drawable!));
        if (editor is null) return null;

        editor.Accept(this);
        return editor.DisposeWith(_disposables);
    }

    void IPropertyEditorContextVisitor.Visit(IPropertyEditorContext context)
    {
    }

    public object? GetService(Type serviceType)
        => serviceType == typeof(Element) ? Elements[0]
            : serviceType == typeof(EngineObject) ? Drawable
            : _editor.GetService(serviceType);

    public void Dispose() => _disposables.Dispose();
}

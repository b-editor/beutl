using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Beutl.Animation;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.LibraryTab;
using Beutl.Editor.Components.LibraryTab.ViewModels;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.PropertyEditors;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Graphics;
using Beutl.Graphics.Transformation;
using Beutl.ProjectSystem;
using Beutl.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Services.Tutorials;

public static class TutorialHelpers
{
    public static EditViewModel? GetEditViewModel(EditorService editorService)
    {
        return editorService.SelectedTabItem.Value?.Context.Value as EditViewModel;
    }

    public static bool OpenLibraryTabIfNeeded(EditorService editorService)
    {
        var editVm = GetEditViewModel(editorService);
        if (editVm == null)
            return false;

        // Made as the menu makes it, so its thumbnails show the preview's frame.
        IToolContext? tab = editVm.FindToolTab<LibraryTabViewModel>();
        if (tab == null && !LibraryTabExtension.Instance.TryCreateContext(editVm, out tab))
            return false;

        editVm.OpenToolTab(tab);
        return true;
    }

    public static async Task<bool> EnsureProjectAsync(
        ProjectService projectService,
        EditorService editorService,
        string projectName = "Tutorial"
    )
    {
        Project? currentProject = projectService.CurrentProject.Value;
        if (currentProject == null)
        {
            string tutorialDir = Path.Combine(BeutlEnvironment.GetHomeDirectoryPath(), "tmp", "tutorials");
            Directory.CreateDirectory(tutorialDir);

            string fullProjectName = $"{projectName}_{DateTime.Now:yyyyMMddHHmmss}";

            currentProject = await projectService.CreateProject(
                width: 1920,
                height: 1080,
                framerate: new Rational(30),
                samplerate: 44100,
                name: fullProjectName,
                location: tutorialDir
            );

            if (currentProject == null)
            {
                return false;
            }
        }

        Scene? scene = currentProject.Items.OfType<Scene>().FirstOrDefault();
        if (scene != null)
        {
            editorService.ActivateTabItem(scene);
        }

        // UIの更新を待つ
        await Task.Delay(200);

        return GetEditViewModel(editorService) != null;
    }

    public static IDisposable? SubscribeToElementSelection(EditViewModel? editVm, Action onSelected)
    {
        if (editVm?.GetService<IEditorSelection>() is not { } editorSelection)
            return null;

        // Already selected?
        if (editorSelection.SelectedObject.Value != null)
        {
            Dispatcher.UIThread.Post(onSelected);
            return null;
        }

        return editorSelection
            .SelectedObject.Where(obj => obj != null)
            .Take(1)
            .Subscribe(_ => Dispatcher.UIThread.Post(onSelected));
    }

    public static IDisposable? SubscribeToAnimationEnabled<T>(
        IExpressionProperty<T>? property,
        Action onAnimationEnabled
    )
        where T : struct
    {
        if (property == null)
            return null;

        if (property.GetKeyFrameAnimation() != null)
        {
            Dispatcher.UIThread.Post(onAnimationEnabled);
            return null;
        }

        if (property.IsAnimatable)
        {
            void Handler(IExpression<T>? expression)
            {
                if (property.GetKeyFrameAnimation() != null)
                {
                    Dispatcher.UIThread.Post(onAnimationEnabled);
                }
            }

            property.ExpressionChanged += Handler;
            return Disposable.Create(() => property.ExpressionChanged -= Handler);
        }

        return null;
    }

    public static IDisposable? SubscribeToKeyFrameAdded<T>(
        KeyFrameAnimation<T>? animation,
        int requiredKeyFrameCount,
        Action onKeyFrameAdded
    )
        where T : struct
    {
        if (animation == null)
            return null;

        // すでに十分なキーフレームがある場合
        if (animation.KeyFrames.Count >= requiredKeyFrameCount)
        {
            Dispatcher.UIThread.Post(onKeyFrameAdded);
            return null;
        }

        void Handler(IKeyFrame _)
        {
            if (animation.KeyFrames.Count >= requiredKeyFrameCount)
            {
                Dispatcher.UIThread.Post(onKeyFrameAdded);
            }
        }

        animation.KeyFrames.Attached += Handler;
        return Disposable.Create(() => animation.KeyFrames.Attached -= Handler);
    }

    public static CompositeDisposable SubscribeToEasingChanged<T>(
        KeyFrameAnimation<T>? animation,
        Action onEasingChanged
    )
        where T : struct
    {
        var disposables = new CompositeDisposable();

        if (animation == null)
            return disposables;

        void Handler(IKeyFrame _)
        {
            Dispatcher.UIThread.Post(onEasingChanged);
        }

        void EasingChangedHandler()
        {
            Dispatcher.UIThread.Post(onEasingChanged);
        }

        foreach (KeyFrame item in animation.KeyFrames.OfType<KeyFrame>())
        {
            item.Easing.GetObservable().Skip(1).Subscribe(_ => EasingChangedHandler()).DisposeWith(disposables);
        }

        animation.KeyFrames.Attached += Handler;
        Disposable.Create(() => animation.KeyFrames.Attached -= Handler).DisposeWith(disposables);

        return disposables;
    }

    public static void PrepareForPlayback(EditViewModel? editVm, Element? element, MediaTime? additionalDuration = null)
    {
        var clock = editVm?.GetService<IEditorClock>();
        if (editVm == null || element == null || clock == null)
            return;

        var duration = additionalDuration ?? MediaTime.FromSeconds(1);
        editVm.Scene.Duration.Value = element.Range.End + duration;
        clock.Seek(element.Start.Value);
        editVm.HistoryManager.Commit(CommandNames.ChangeSceneDuration);
    }

    public static Element? FindElementWithObject<TEngineObject>(Scene? scene)
        where TEngineObject : EngineObject
    {
        return scene?.Children.FirstOrDefault(e => e.Objects.OfType<TEngineObject>().Any());
    }

    public static TEngineObject? GetObject<TEngineObject>(Element? element)
        where TEngineObject : EngineObject
    {
        return element?.Objects.OfType<TEngineObject>().FirstOrDefault();
    }

    public static bool HasElementWithObject<TEngineObject>(Scene? scene)
        where TEngineObject : EngineObject
    {
        return scene?.Children.Any(e => e.Objects.OfType<TEngineObject>().Any()) ?? false;
    }

    public static IDisposable? SubscribeToElementAdded<TEngineObject>(Scene? scene, Action onElementAdded)
        where TEngineObject : EngineObject
    {
        if (scene == null)
            return null;

        // Already has element?
        if (HasElementWithObject<TEngineObject>(scene))
        {
            Dispatcher.UIThread.Post(onElementAdded);
            return null;
        }

        Action<Element>? handler = null;
        handler = element =>
        {
            if (element.Objects.OfType<TEngineObject>().Any())
            {
                Dispatcher.UIThread.Post(onElementAdded);
            }
        };

        scene.Children.Attached += handler;
        return Disposable.Create(() => scene.Children.Attached -= handler);
    }

    public static TranslateTransform? GetTranslateTransform(Drawable? drawable)
    {
        if (drawable?.Transform.Value is TransformGroup group)
        {
            return group.Children.OfType<TranslateTransform>().FirstOrDefault();
        }

        return drawable?.Transform.Value as TranslateTransform;
    }

    // Opens the drawable's transform section and one of its rows, so that a step can point at the row's editors.
    public static void OpenTransformRow(EditViewModel editVm, Drawable drawable, Transform row)
    {
        Element? element = drawable.FindHierarchicalParent<Element>();
        ElementPropertyTabViewModel? FindTab() =>
            editVm.FindToolTab<ElementPropertyTabViewModel>(t => t.Element.Value == element);

        // The tab opened with the selection, but it may have been closed since.
        if (FindTab() == null)
        {
            editVm.OpenSelectionInPropertyTabs();
        }

        TransformEditorViewModel? section = FindTab()
            ?.Items.FirstOrDefault(item => item.Model == drawable)
            ?.Properties.SelectMany(Flatten)
            .OfType<TransformEditorViewModel>()
            .FirstOrDefault(editor => ReferenceEquals(editor.PropertyAdapter.GetEngineProperty(), drawable.Transform));
        if (section == null)
            return;

        section.IsExpanded.Value = true;
        section
            .Group.Value?.Items.Select(item => item.Context)
            .OfType<TransformEditorViewModel>()
            .FirstOrDefault(editor => ReferenceEquals(editor.Value.Value, row))
            ?.IsExpanded.Value = true;
    }

    private static IEnumerable<IPropertyEditorContext?> Flatten(IPropertyEditorContext? context) =>
        context is PropertyEditorGroupContext group ? group.Properties.SelectMany(Flatten) : [context];

    public static Drawable? GetDrawable(EditViewModel? editVm)
    {
        if (editVm?.GetService<IEditorSelection>() is not { } editorSelection)
            return null;

        Element? element = editorSelection.SelectedObject.Value as Element;
        element ??= editVm.Scene.Children.FirstOrDefault(e => e.Objects.OfType<Drawable>().Any());

        return element?.Objects.OfType<Drawable>().FirstOrDefault();
    }

    // The float editor that window shows for the named property of a TOwner object.
    internal static Control? FindFloatEditor<TOwner>(TutorialWindow window, string propertyName)
    {
        return window
            .TopLevel?.GetVisualDescendants()
            .OfType<NumberEditor<float>>()
            .FirstOrDefault(c =>
                c.DataContext is PropertyEditorViewModel vm
                && vm.PropertyAdapter.GetEngineProperty() is IProperty prop
                && prop.GetOwnerObject() is TOwner
                && prop.Name == propertyName
            );
    }
}

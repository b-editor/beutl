using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Beutl.Animation;
using Beutl.Editor.Components.GraphEditorTab;
using Beutl.Editor.Components.LibraryTab;
using Beutl.Editor.Components.LibraryTab.Views;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Graphics;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.ProjectSystem;
using Beutl.Services.PrimitiveImpls;
using Beutl.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Services.Tutorials;

public static class AnimationEditTutorial
{
    public const string TutorialId = "animation-edit";

    public static TutorialDefinition Create(EditorService editorService, ProjectService projectService) =>
        Create(
            editorService.AppServices.GetRequiredService<ITutorialService>(),
            new TutorialWindow(() => (editorService, projectService))
        );

    internal static TutorialDefinition Create(ITutorialService tutorials, TutorialWindow window)
    {
        var step1Subscription = new TutorialStepSubscription();
        var step2Subscription = new TutorialStepSubscription();
        var step3Subscription = new TutorialStepSubscription();
        var step4Subscription = new TutorialStepSubscription();
        var step5Subscription = new TutorialStepSubscription();
        var step10Subscription = new TutorialStepSubscription();
        var step11Subscription = new TutorialStepSubscription();

        return new TutorialDefinition
        {
            Id = TutorialId,
            Title = TutorialStrings.Tutorial_AnimationEdit_Title,
            Description = TutorialStrings.Tutorial_AnimationEdit_Description,
            Priority = 20,
            Category = "advanced",
            CanStart = window.OpenLibraryTabIfNeeded,
            FulfillPrerequisites = async () =>
            {
                if (window.Find() is not { } started)
                    return false;

                // プロジェクトを準備（シーンを開くまで）
                bool result = await TutorialHelpers.EnsureProjectAsync(
                    started.Projects,
                    started.Editors,
                    "AnimationTutorial"
                );
                if (!result)
                    return false;

                EditViewModel? editVm = TutorialHelpers.GetEditViewModel(started.Editors);
                var adder = editVm?.GetService<IElementAdder>();
                if (adder == null)
                    return false;

                // 楕円要素を追加
                ElementAddResult addResult = await adder.AddAsync(
                    [
                        new ElementDescription(
                            Start: MediaTime.Zero,
                            Length: MediaTime.FromSeconds(5),
                            Layer: 0,
                            Source: new ElementSource.EngineObject(() => new EllipseShape())
                        ),
                    ],
                    CancellationToken.None
                );

                return addResult.IsSuccess;
            },
            Steps =
            [
                // Step 1: Select the element in the timeline
                new TutorialStep
                {
                    Id = "animation-select-element",
                    Title = TutorialStrings.Tutorial_AnimationEdit_Step1_Title,
                    Content = TutorialStrings.Tutorial_AnimationEdit_Step1_Content,
                    TargetElements =
                    [
                        new TargetElementDefinition { ToolTabType = typeof(TimelineTabExtension), IsPrimary = true },
                    ],
                    PreferredPlacement = TutorialStepPlacement.Top,
                    IsActionRequired = true,
                    OnShown = () =>
                    {
                        EditViewModel? editVm = window.Editor;
                        step1Subscription.Current = TutorialHelpers.SubscribeToElementSelection(editVm, () =>
                            tutorials.AdvanceStep()
                        );
                    },
                    OnDismissed = step1Subscription.Release,
                },
                // Step 2: Add Transform via + button
                new TutorialStep
                {
                    Id = "animation-add-translate",
                    Title = TutorialStrings.Tutorial_AnimationEdit_Step2_Title,
                    Content = TutorialStrings.Tutorial_AnimationEdit_Step2_Content,
                    TargetElements =
                    [
                        new TargetElementDefinition
                        {
                            ElementResolver = () => FindTransformEditor(window),
                            IsPrimary = true,
                        },
                    ],
                    PreferredPlacement = TutorialStepPlacement.Left,
                    IsActionRequired = true,
                    OnShown = () =>
                    {
                        EditViewModel? editVm = window.Editor;
                        if (editVm == null)
                            return;

                        Drawable? drawable = TutorialHelpers.GetDrawable(editVm);
                        if (drawable == null)
                            return;

                        // Already has TranslateTransform?
                        if (TutorialHelpers.GetTranslateTransform(drawable) is { } translate)
                        {
                            // A new drawable holds it in a closed section. The next step points at the X editor,
                            // which appears with the layout after the section and the row open.
                            TutorialHelpers.OpenTransformRow(editVm, drawable, translate);
                            Dispatcher.UIThread.Post(() => tutorials.AdvanceStep(), DispatcherPriority.Loaded);
                            return;
                        }

                        // Transformプロパティの変更を監視
                        if (drawable.Transform.Value is TransformGroup group)
                        {
                            void Handler(Transform t)
                            {
                                if (t is TranslateTransform)
                                {
                                    Dispatcher.UIThread.Post(() => tutorials.AdvanceStep());
                                }
                            }

                            group.Children.Attached += Handler;
                            step2Subscription.Current = Disposable.Create(() => group.Children.Attached -= Handler);
                        }
                    },
                    OnDismissed = step2Subscription.Release,
                },
                // Step 3: Enable animation for X property
                new TutorialStep
                {
                    Id = "animation-enable-x",
                    Title = TutorialStrings.Tutorial_AnimationEdit_Step3_Title,
                    Content = TutorialStrings.Tutorial_AnimationEdit_Step3_Content,
                    TargetElements =
                    [
                        new TargetElementDefinition
                        {
                            ElementResolver = () => FindTranslateTransformXPropertyEditor(window),
                            IsPrimary = true,
                        },
                    ],
                    PreferredPlacement = TutorialStepPlacement.Bottom,
                    IsActionRequired = true,
                    OnShown = () =>
                    {
                        EditViewModel? editVm = window.Editor;
                        if (editVm == null)
                            return;

                        TranslateTransform? translateTransform = TutorialHelpers.GetTranslateTransform(
                            TutorialHelpers.GetDrawable(editVm)
                        );
                        if (translateTransform == null)
                            return;

                        step3Subscription.Current = TutorialHelpers.SubscribeToAnimationEnabled(
                            translateTransform.X,
                            () => tutorials.AdvanceStep()
                        );
                    },
                    OnDismissed = step3Subscription.Release,
                },
                // Step 4: Add keyframe
                new TutorialStep
                {
                    Id = "animation-add-keyframe",
                    Title = TutorialStrings.Tutorial_AnimationEdit_Step4_Title,
                    Content = TutorialStrings.Tutorial_AnimationEdit_Step4_Content,
                    TargetElements =
                    [
                        new TargetElementDefinition
                        {
                            ElementResolver = () => FindTranslateTransformXPropertyEditor(window),
                            IsPrimary = true,
                        },
                    ],
                    PreferredPlacement = TutorialStepPlacement.Bottom,
                    IsActionRequired = true,
                    OnShown = () =>
                    {
                        EditViewModel? editVm = window.Editor;
                        if (editVm == null)
                            return;

                        var editorClock = editVm.GetService<IEditorClock>();
                        if (editorClock == null)
                            return;

                        Element? element = TutorialHelpers.FindElementWithObject<EllipseShape>(editVm.Scene);
                        if (element == null)
                            return;

                        TranslateTransform? translateTransform = TutorialHelpers.GetTranslateTransform(
                            TutorialHelpers.GetDrawable(editVm)
                        );
                        if (translateTransform == null)
                            return;

                        if (translateTransform.X.GetKeyFrameAnimation() is not KeyFrameAnimation<float> animation)
                            return;

                        // Move playhead forward
                        if (animation.KeyFrames.Count >= 2)
                        {
                            editorClock.Seek(animation.ToScene(animation.KeyFrames[1].KeyTime.Value));
                            Dispatcher.UIThread.Post(() => tutorials.AdvanceStep());
                        }
                        else
                        {
                            editorClock.Seek(element.Start.Value + MediaTime.FromSeconds(2));
                            step4Subscription.Current = TutorialHelpers.SubscribeToKeyFrameAdded(animation, 2, () =>
                                tutorials.AdvanceStep()
                            );
                        }
                    },
                    OnDismissed = step4Subscription.Release,
                },
                // Step 5: Drag and drop easing
                new TutorialStep
                {
                    Id = "animation-drag-easing",
                    Title = TutorialStrings.Tutorial_AnimationEdit_Step5_Title,
                    Content = TutorialStrings.Tutorial_AnimationEdit_Step5_Content,
                    TargetElements =
                    [
                        new TargetElementDefinition { ToolTabType = typeof(GraphEditorTabExtension), IsPrimary = true },
                        new TargetElementDefinition { ToolTabType = typeof(LibraryTabExtension) },
                    ],
                    PreferredPlacement = TutorialStepPlacement.Top,
                    IsActionRequired = true,
                    OnShown = () =>
                    {
                        EditViewModel? editVm = window.Editor;
                        if (editVm == null)
                            return;

                        // Set LibraryTab to Easings tab via View's TabStrip
                        Dispatcher.UIThread.Post(
                            () =>
                            {
                                var tabStrip = window
                                    .TopLevel?.GetVisualDescendants()
                                    .OfType<LibraryTabView>()
                                    .FirstOrDefault()
                                    ?.tabStrip;

                                tabStrip?.SelectedIndex = 1; // 0:Search, 1:Easings, 2:Library, 3:Nodes
                            },
                            DispatcherPriority.Loaded
                        );

                        // Monitor easing change
                        TranslateTransform? translateTransform = TutorialHelpers.GetTranslateTransform(
                            TutorialHelpers.GetDrawable(editVm)
                        );
                        if (translateTransform?.X.GetKeyFrameAnimation() is not KeyFrameAnimation<float> animation)
                            return;

                        step5Subscription.Current = TutorialHelpers.SubscribeToEasingChanged(animation, () =>
                            tutorials.AdvanceStep()
                        );
                    },
                    OnDismissed = step5Subscription.Release,
                },
                // Step 6: Graph editor overview
                new TutorialStep
                {
                    Id = "animation-graph-intro",
                    Title = TutorialStrings.Tutorial_AnimationEdit_Step6_Title,
                    Content = TutorialStrings.Tutorial_AnimationEdit_Step6_Content,
                    TargetElements =
                    [
                        new TargetElementDefinition { ToolTabType = typeof(GraphEditorTabExtension), IsPrimary = true },
                    ],
                    PreferredPlacement = TutorialStepPlacement.Top,
                },
                // Step 7: Move keyframe intro
                new TutorialStep
                {
                    Id = "animation-move-keyframe",
                    Title = TutorialStrings.Tutorial_AnimationEdit_Step7_Title,
                    Content = TutorialStrings.Tutorial_AnimationEdit_Step7_Content,
                    TargetElements =
                    [
                        new TargetElementDefinition { ToolTabType = typeof(GraphEditorTabExtension), IsPrimary = true },
                    ],
                    PreferredPlacement = TutorialStepPlacement.Top,
                },
                // Step 8: Preview animation
                new TutorialStep
                {
                    Id = "animation-play-preview",
                    Title = TutorialStrings.Tutorial_AnimationEdit_Step8_Title,
                    Content = TutorialStrings.Tutorial_AnimationEdit_Step8_Content,
                    TargetElements = [new TargetElementDefinition { ElementName = "Player", IsPrimary = true }],
                    PreferredPlacement = TutorialStepPlacement.Bottom,
                    OnShown = () =>
                    {
                        EditViewModel? editVm = window.Editor;
                        Element? element = TutorialHelpers.FindElementWithObject<EllipseShape>(editVm?.Scene);
                        TutorialHelpers.PrepareForPlayback(editVm, element);
                    },
                },
                // Step 9: Copy all keyframes intro
                new TutorialStep
                {
                    Id = "animation-copy-all",
                    Title = TutorialStrings.Tutorial_AnimationEdit_Step9_Title,
                    Content = TutorialStrings.Tutorial_AnimationEdit_Step9_Content,
                    TargetElements =
                    [
                        new TargetElementDefinition { ToolTabType = typeof(GraphEditorTabExtension), IsPrimary = true },
                    ],
                    PreferredPlacement = TutorialStepPlacement.Top,
                },
                // Step 10: Enable animation for Y property
                new TutorialStep
                {
                    Id = "animation-enable-y",
                    Title = TutorialStrings.Tutorial_AnimationEdit_Step10_Title,
                    Content = TutorialStrings.Tutorial_AnimationEdit_Step10_Content,
                    TargetElements =
                    [
                        new TargetElementDefinition
                        {
                            ElementResolver = () => FindTranslateTransformYPropertyEditor(window),
                            IsPrimary = true,
                        },
                    ],
                    PreferredPlacement = TutorialStepPlacement.Bottom,
                    IsActionRequired = true,
                    OnShown = () =>
                    {
                        EditViewModel? editVm = window.Editor;
                        if (editVm == null)
                            return;

                        TranslateTransform? translateTransform = TutorialHelpers.GetTranslateTransform(
                            TutorialHelpers.GetDrawable(editVm)
                        );
                        if (translateTransform == null)
                            return;

                        step10Subscription.Current = TutorialHelpers.SubscribeToAnimationEnabled(
                            translateTransform.Y,
                            () => tutorials.AdvanceStep()
                        );
                    },
                    OnDismissed = step10Subscription.Release,
                },
                // Step 11: Paste animation
                new TutorialStep
                {
                    Id = "animation-paste",
                    Title = TutorialStrings.Tutorial_AnimationEdit_Step11_Title,
                    Content = TutorialStrings.Tutorial_AnimationEdit_Step11_Content,
                    TargetElements =
                    [
                        new TargetElementDefinition { ToolTabType = typeof(GraphEditorTabExtension), IsPrimary = true },
                    ],
                    PreferredPlacement = TutorialStepPlacement.Top,
                    IsActionRequired = true,
                    OnShown = () =>
                    {
                        EditViewModel? editVm = window.Editor;
                        if (editVm == null)
                            return;

                        TranslateTransform? translateTransform = TutorialHelpers.GetTranslateTransform(
                            TutorialHelpers.GetDrawable(editVm)
                        );
                        if (translateTransform?.Y.GetKeyFrameAnimation() is KeyFrameAnimation<float> animation)
                        {
                            step11Subscription.Current = TutorialHelpers.SubscribeToKeyFrameAdded(animation, 2, () =>
                                tutorials.AdvanceStep()
                            );
                        }
                    },
                    OnDismissed = step11Subscription.Release,
                },
                // Step 12: Final preview
                new TutorialStep
                {
                    Id = "animation-final-play",
                    Title = TutorialStrings.Tutorial_AnimationEdit_Step12_Title,
                    Content = TutorialStrings.Tutorial_AnimationEdit_Step12_Content,
                    TargetElements = [new TargetElementDefinition { ElementName = "Player", IsPrimary = true }],
                    PreferredPlacement = TutorialStepPlacement.Bottom,
                    OnShown = () =>
                    {
                        EditViewModel? editVm = window.Editor;
                        Element? element = TutorialHelpers.FindElementWithObject<EllipseShape>(editVm?.Scene);
                        var clock = editVm?.GetService<IEditorClock>();
                        if (editVm != null && element != null && clock != null)
                        {
                            clock.Seek(element.Start.Value);
                        }
                    },
                },
                // Step 13: Complete
                new TutorialStep
                {
                    Id = "animation-complete",
                    Title = TutorialStrings.Tutorial_AnimationEdit_Step13_Title,
                    Content = TutorialStrings.Tutorial_AnimationEdit_Step13_Content,
                    PreferredPlacement = TutorialStepPlacement.Center,
                },
            ],
        };
    }

    private static Control? FindTransformEditor(TutorialWindow window)
    {
        return window
            .TopLevel?.GetVisualDescendants()
            .OfType<TransformEditor>()
            .FirstOrDefault(c =>
                c.DataContext is TransformEditorViewModel vm
                && (vm.GetService(typeof(Element)) as Element)?.Objects.OfType<EllipseShape>().Any() == true
            );
    }

    private static Control? FindTranslateTransformXPropertyEditor(TutorialWindow window) =>
        TutorialHelpers.FindFloatEditor<TranslateTransform>(window, nameof(TranslateTransform.X));

    private static Control? FindTranslateTransformYPropertyEditor(TutorialWindow window) =>
        TutorialHelpers.FindFloatEditor<TranslateTransform>(window, nameof(TranslateTransform.Y));
}

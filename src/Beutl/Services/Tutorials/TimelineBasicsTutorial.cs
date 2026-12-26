using Avalonia.Controls;
using Avalonia.Threading;
using Beutl.Animation;
using Beutl.Editor.Components.ElementPropertyTab;
using Beutl.Editor.Components.LibraryTab;
using Beutl.Engine;
using Beutl.Graphics.Shapes;
using Beutl.ProjectSystem;
using Beutl.Services.PrimitiveImpls;
using Beutl.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Services.Tutorials;

public static class TimelineBasicsTutorial
{
    public const string TutorialId = "timeline-basics";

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

        return new TutorialDefinition
        {
            Id = TutorialId,
            Title = TutorialStrings.Tutorial_SceneEdit_Title,
            Description = TutorialStrings.Tutorial_SceneEdit_Description,
            Priority = 10,
            Category = "basics",
            CanStart = window.OpenLibraryTabIfNeeded,
            FulfillPrerequisites = async () =>
                window.Find() is { } started
                && await TutorialHelpers.EnsureProjectAsync(started.Projects, started.Editors, "Tutorial"),
            Steps =
            [
                // Step 1: Add an ellipse to the timeline
                new TutorialStep
                {
                    Id = "scene-add-ellipse",
                    Title = TutorialStrings.Tutorial_SceneEdit_Step1_Title,
                    Content = TutorialStrings.Tutorial_SceneEdit_Step1_Content,
                    TargetElements =
                    [
                        new TargetElementDefinition { ToolTabType = typeof(TimelineTabExtension), IsPrimary = true },
                        new TargetElementDefinition { ToolTabType = typeof(LibraryTabExtension) },
                    ],
                    PreferredPlacement = TutorialStepPlacement.Top,
                    IsActionRequired = true,
                    OnShown = () =>
                    {
                        EditViewModel? editVm = window.Editor;
                        if (editVm == null)
                            return;

                        step1Subscription.Current = TutorialHelpers.SubscribeToElementAdded<EllipseShape>(
                            editVm.Scene,
                            () => tutorials.AdvanceStep()
                        );
                    },
                    OnDismissed = step1Subscription.Release,
                },
                // Step 2: Select the element in the timeline
                new TutorialStep
                {
                    Id = "scene-select-element",
                    Title = TutorialStrings.Tutorial_SceneEdit_Step2_Title,
                    Content = TutorialStrings.Tutorial_SceneEdit_Step2_Content,
                    TargetElements =
                    [
                        new TargetElementDefinition { ToolTabType = typeof(TimelineTabExtension), IsPrimary = true },
                    ],
                    PreferredPlacement = TutorialStepPlacement.Top,
                    IsActionRequired = true,
                    OnShown = () =>
                    {
                        EditViewModel? editVm = window.Editor;
                        step2Subscription.Current = TutorialHelpers.SubscribeToElementSelection(editVm, () =>
                            tutorials.AdvanceStep()
                        );
                    },
                    OnDismissed = step2Subscription.Release,
                },
                // Step 3: Introduce the Source Operators tab
                new TutorialStep
                {
                    Id = "scene-element-properties",
                    Title = TutorialStrings.Tutorial_SceneEdit_Step3_Title,
                    Content = TutorialStrings.Tutorial_SceneEdit_Step3_Content,
                    TargetElements =
                    [
                        new TargetElementDefinition
                        {
                            ToolTabType = typeof(ElementPropertyTabExtension),
                            IsPrimary = true,
                        },
                    ],
                    PreferredPlacement = TutorialStepPlacement.Left,
                },
                // Step 4: Highlight Width property and prompt to enable animation
                new TutorialStep
                {
                    Id = "scene-enable-animation",
                    Title = TutorialStrings.Tutorial_SceneEdit_Step4_Title,
                    Content = TutorialStrings.Tutorial_SceneEdit_Step4_Content,
                    PreferredPlacement = TutorialStepPlacement.Bottom,
                    IsActionRequired = true,
                    TargetElements =
                    [
                        new TargetElementDefinition
                        {
                            ElementResolver = () => FindWidthPropertyEditor(window),
                            IsPrimary = true,
                        },
                    ],
                    OnShown = () =>
                    {
                        EditViewModel? editVm = window.Editor;
                        if (editVm == null)
                            return;

                        Element? element = TutorialHelpers.FindElementWithObject<EllipseShape>(editVm.Scene);
                        EllipseShape? ellipseOp = TutorialHelpers.GetObject<EllipseShape>(element);
                        if (ellipseOp == null)
                            return;

                        step3Subscription.Current = TutorialHelpers.SubscribeToAnimationEnabled(ellipseOp.Width, () =>
                            tutorials.AdvanceStep()
                        );
                    },
                    OnDismissed = step3Subscription.Release,
                },
                // Step 5: Move current time and prompt to add a keyframe
                new TutorialStep
                {
                    Id = "scene-add-keyframe",
                    Title = TutorialStrings.Tutorial_SceneEdit_Step5_Title,
                    Content = TutorialStrings.Tutorial_SceneEdit_Step5_Content,
                    PreferredPlacement = TutorialStepPlacement.Bottom,
                    IsActionRequired = true,
                    TargetElements =
                    [
                        new TargetElementDefinition
                        {
                            ElementResolver = () => FindWidthPropertyEditor(window),
                            IsPrimary = true,
                        },
                    ],
                    OnShown = () =>
                    {
                        EditViewModel? editVm = window.Editor;
                        if (editVm == null)
                            return;

                        var clock = editVm.GetService<IEditorClock>();
                        if (clock == null)
                            return;

                        Element? element = TutorialHelpers.FindElementWithObject<EllipseShape>(editVm.Scene);
                        EllipseShape? ellipseOp = TutorialHelpers.GetObject<EllipseShape>(element);
                        if (ellipseOp == null || element == null)
                            return;

                        IProperty<float> widthProp = ellipseOp.Width;
                        if (widthProp.GetKeyFrameAnimation() is not KeyFrameAnimation<float> animation)
                            return;

                        // すでにキーフレームが2つ以上ある場合は現在時間を変更し、次のステップに進む
                        if (animation.KeyFrames.Count >= 2)
                        {
                            clock.Seek(animation.ToScene(animation.KeyFrames[1].KeyTime.Value));
                            Dispatcher.UIThread.Post(() => tutorials.AdvanceStep());
                        }
                        else
                        {
                            clock.Seek(element.Start.Value + MediaTime.FromSeconds(2));
                            step4Subscription.Current = TutorialHelpers.SubscribeToKeyFrameAdded(animation, 2, () =>
                                tutorials.AdvanceStep()
                            );
                        }
                    },
                    OnDismissed = step4Subscription.Release,
                },
                // Step 6: Change the value (auto-change if default)
                new TutorialStep
                {
                    Id = "scene-change-value",
                    Title = TutorialStrings.Tutorial_SceneEdit_Step6_Title,
                    Content = TutorialStrings.Tutorial_SceneEdit_Step6_Content,
                    PreferredPlacement = TutorialStepPlacement.Bottom,
                    TargetElements =
                    [
                        new TargetElementDefinition
                        {
                            ElementResolver = () => FindWidthPropertyEditor(window),
                            IsPrimary = true,
                        },
                    ],
                    OnDismissed = () =>
                    {
                        EditViewModel? editVm = window.Editor;
                        if (editVm == null)
                            return;

                        Element? element = TutorialHelpers.FindElementWithObject<EllipseShape>(editVm.Scene);
                        EllipseShape? ellipseOp = TutorialHelpers.GetObject<EllipseShape>(element);
                        if (ellipseOp != null)
                        {
                            IProperty<float> widthProp = ellipseOp.Width;
                            if (
                                widthProp.GetKeyFrameAnimation() is KeyFrameAnimation<float> animation
                                && animation.KeyFrames.LastOrDefault() is { Value: <= 100f } lastKeyFrame
                            )
                            {
                                lastKeyFrame.Value = 300f;
                                editVm.HistoryManager.Commit(CommandNames.EditKeyFrame);
                            }
                        }
                    },
                },
                // Step 7: Highlight the Player and prompt to play
                new TutorialStep
                {
                    Id = "scene-preview-animation",
                    Title = TutorialStrings.Tutorial_SceneEdit_Step7_Title,
                    Content = TutorialStrings.Tutorial_SceneEdit_Step7_Content,
                    TargetElements = [new TargetElementDefinition { ElementName = "Player", IsPrimary = true }],
                    PreferredPlacement = TutorialStepPlacement.Bottom,
                    OnShown = () =>
                    {
                        EditViewModel? editVm = window.Editor;
                        Element? element = TutorialHelpers.FindElementWithObject<EllipseShape>(editVm?.Scene);
                        TutorialHelpers.PrepareForPlayback(editVm, element);
                    },
                },
                // Step 8: Completion
                new TutorialStep
                {
                    Id = "scene-complete",
                    Title = TutorialStrings.Tutorial_SceneEdit_Step8_Title,
                    Content = TutorialStrings.Tutorial_SceneEdit_Step8_Content,
                    PreferredPlacement = TutorialStepPlacement.Center,
                },
            ],
        };
    }

    private static Control? FindWidthPropertyEditor(TutorialWindow window) =>
        TutorialHelpers.FindFloatEditor<EllipseShape>(window, nameof(EllipseShape.Width));
}

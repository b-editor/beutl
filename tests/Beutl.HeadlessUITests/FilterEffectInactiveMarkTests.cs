using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using Beutl.Api.Services;
using Beutl.Collections;
using Beutl.Editor;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.ElementPropertyTab.Views;
using Beutl.Editor.Components.PropertyEditors.Services;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.Language;
using Beutl.ProjectSystem;
using Beutl.PropertyAdapters;
using Beutl.Testing.Headless;
using FluentIcons.Avalonia.Fluent;
using Moq;
using static Beutl.HeadlessUITests.PropertyEditorTestHost;

namespace Beutl.HeadlessUITests;

// Echo, Stepped Motion and Motion Blur work only where their drawable evaluates its input, which it cannot do for the
// effect of a Delay Animation, so the property editor marks them there (#4921).
[TestFixture]
[NonParallelizable]
public sealed class FilterEffectInactiveMarkTests
{
    [AvaloniaTest]
    public async Task An_effect_that_evaluates_its_input_is_marked_inside_a_Delay_Animation()
    {
        var outside = new Echo();
        var echo = new Echo();
        var stepped = new SteppedMotion();
        var motionBlur = new MotionBlur();
        var blur = new Blur();
        var delay = new DelayAnimationEffect
        {
            Effect = { Value = new FilterEffectGroup { Children = { echo, stepped, motionBlur, blur } } },
        };
        using var history = new HistoryManager(new OperationSequenceGenerator());
        using var tab = new ElementPropertyTabViewModel(Host(history)) { ShowsAllProperties = { Value = true } };
        var window = new Window
        {
            Content = new ElementPropertyTabView { DataContext = tab },
            Width = 360,
            Height = 900,
        };
        try
        {
            tab.Element.Value = NewElement(new FilterEffectGroup { Children = { outside, delay } });
            window.Show();
            FilterEffectEditorViewModel chain = Expand(
                Flatten(tab.Items.Single().Properties, includeGroups: false)
                    .OfType<FilterEffectEditorViewModel>()
                    .Single()
            );
            FilterEffectEditorViewModel delayEffect = DelayEffectEditor(Item(chain, delay));
            await Task.Delay(350);
            HeadlessTestHelpers.Render(3);

            string expected = Reason(delay);
            Assert.Multiple(() =>
            {
                Assert.That(Item(delayEffect, echo).InactiveReason.Value, Is.EqualTo(expected));
                Assert.That(Item(delayEffect, stepped).InactiveReason.Value, Is.EqualTo(expected));
                Assert.That(Item(delayEffect, motionBlur).InactiveReason.Value, Is.EqualTo(expected));
                Assert.That(
                    Item(delayEffect, blur).InactiveReason.Value,
                    Is.Null,
                    "an effect that does not evaluate the input works"
                );
                Assert.That(
                    Item(chain, outside).InactiveReason.Value,
                    Is.Null,
                    "the drawable evaluates the input outside"
                );
                Assert.That(Item(chain, delay).InactiveReason.Value, Is.Null);
                Assert.That(delayEffect.InactiveReason.Value, Is.Null);
                Assert.That(Mark(Row(window, echo)).IsEffectivelyVisible, Is.True);
                Assert.That(ToolTip.GetTip(Mark(Row(window, echo))), Is.EqualTo(expected));
                Assert.That(Mark(Row(window, blur)).IsEffectivelyVisible, Is.False);
                Assert.That(Mark(Row(window, outside)).IsEffectivelyVisible, Is.False);
            });
        }
        finally
        {
            window.Close();
        }
    }

    // Effects are usually added to a Delay Animation's group after it is open.
    [AvaloniaTest]
    public void An_effect_added_to_an_open_Delay_Animation_is_marked()
    {
        var delay = new DelayAnimationEffect();
        using var history = new HistoryManager(new OperationSequenceGenerator());
        using var tab = new ElementPropertyTabViewModel(Host(history)) { ShowsAllProperties = { Value = true } };
        tab.Element.Value = NewElement(new FilterEffectGroup { Children = { delay } });
        FilterEffectEditorViewModel delayEffect = DelayEffectEditor(
            Item(
                Expand(
                    Flatten(tab.Items.Single().Properties, includeGroups: false)
                        .OfType<FilterEffectEditorViewModel>()
                        .Single()
                ),
                delay
            )
        );

        delayEffect.AddItem(typeof(Echo));
        HeadlessTestHelpers.Settle();

        Echo echo = ((FilterEffectGroup)delay.Effect.Value!).Children.OfType<Echo>().Single();
        Assert.That(Item(delayEffect, echo).InactiveReason.Value, Is.EqualTo(Reason(delay)));
    }

    // The Delay Animation's effect can be a single effect instead of a group; the header marks it then.
    [AvaloniaTest]
    public void The_Delay_Animations_own_effect_is_marked_in_its_header()
    {
        var delay = new DelayAnimationEffect { Effect = { Value = new MotionBlur() } };
        using var history = new HistoryManager(new OperationSequenceGenerator());
        using var tab = new ElementPropertyTabViewModel(Host(history)) { ShowsAllProperties = { Value = true } };
        var window = new Window
        {
            Content = new ElementPropertyTabView { DataContext = tab },
            Width = 360,
            Height = 700,
        };
        try
        {
            tab.Element.Value = NewElement(new FilterEffectGroup { Children = { delay } });
            window.Show();
            FilterEffectEditorViewModel delayEffect = DelayEffectEditor(
                Item(
                    Expand(
                        Flatten(tab.Items.Single().Properties, includeGroups: false)
                            .OfType<FilterEffectEditorViewModel>()
                            .Single()
                    ),
                    delay
                )
            );
            HeadlessTestHelpers.Render(3);

            FilterEffectEditor header = window
                .GetVisualDescendants()
                .OfType<FilterEffectEditor>()
                .Single(editor => editor.DataContext == delayEffect);
            Assert.Multiple(() =>
            {
                Assert.That(delayEffect.InactiveReason.Value, Is.EqualTo(Reason(delay)));
                Assert.That(Mark(header).IsEffectivelyVisible, Is.True);
            });
        }
        finally
        {
            window.Close();
        }
    }

    // "Replace effect" sets the property, which notifies its new value before it becomes the Delay Animation's child.
    [AvaloniaTest]
    public void An_effect_that_replaces_the_Delay_Animations_own_effect_is_marked()
    {
        var delay = new DelayAnimationEffect { Effect = { Value = new Blur() } };
        using var history = new HistoryManager(new OperationSequenceGenerator());
        using var tab = new ElementPropertyTabViewModel(Host(history)) { ShowsAllProperties = { Value = true } };
        tab.Element.Value = NewElement(new FilterEffectGroup { Children = { delay } });
        FilterEffectEditorViewModel delayEffect = DelayEffectEditor(
            Item(
                Expand(
                    Flatten(tab.Items.Single().Properties, includeGroups: false)
                        .OfType<FilterEffectEditorViewModel>()
                        .Single()
                ),
                delay
            )
        );
        Assert.That(delayEffect.InactiveReason.Value, Is.Null);

        delayEffect.ChangeType(typeof(Echo));

        Assert.Multiple(() =>
        {
            Assert.That(delay.Effect.Value, Is.TypeOf<Echo>());
            Assert.That(delayEffect.InactiveReason.Value, Is.EqualTo(Reason(delay)));
        });
    }

    [AvaloniaTest]
    public void An_effect_moved_out_of_a_Delay_Animation_has_no_mark()
    {
        var echo = new Echo();
        var delay = new DelayAnimationEffect { Effect = { Value = new FilterEffectGroup { Children = { echo } } } };
        var chain = new FilterEffectGroup { Children = { delay } };
        using var history = new HistoryManager(new OperationSequenceGenerator());
        using var tab = new ElementPropertyTabViewModel(Host(history)) { ShowsAllProperties = { Value = true } };
        tab.Element.Value = NewElement(chain);
        FilterEffectEditorViewModel chainEditor = Expand(
            Flatten(tab.Items.Single().Properties, includeGroups: false).OfType<FilterEffectEditorViewModel>().Single()
        );
        FilterEffectEditorViewModel delayEffect = DelayEffectEditor(Item(chainEditor, delay));
        Assert.That(Item(delayEffect, echo).InactiveReason.Value, Is.EqualTo(Reason(delay)));

        ((FilterEffectGroup)delay.Effect.Value!).Children.Remove(echo);
        chain.Children.Add(echo);
        HeadlessTestHelpers.Settle();

        Assert.That(Item(chainEditor, echo).InactiveReason.Value, Is.Null);
    }

    // A group's list keeps the editors of its effects while the group itself moves.
    [AvaloniaTest]
    public void An_open_editor_follows_its_effect_into_and_out_of_a_Delay_Animation()
    {
        var echo = new Echo();
        var group = new FilterEffectGroup { Children = { echo } };
        var delayGroup = new FilterEffectGroup();
        var delay = new DelayAnimationEffect { Effect = { Value = delayGroup } };
        var chain = new FilterEffectGroup { Children = { group, delay } };
        _ = new RectShape { FilterEffect = { Value = chain } };
        using var history = new HistoryManager(new OperationSequenceGenerator());
        using var list = new ListEditorViewModel<FilterEffect>(
            new EnginePropertyAdapter<ICoreList<FilterEffect>>(group.Children, group)
        );
        list.Accept(
            new ServiceVisitor(
                (typeof(HistoryManager), history),
                (typeof(IPropertyEditorFactory), new PropertyEditorFactoryAdapter(TestShell.Extensions)),
                (typeof(ExtensionProvider), TestShell.Extensions)
            )
        );
        list.IsExpanded.Value = true;
        HeadlessTestHelpers.Settle();
        var editor = (FilterEffectEditorViewModel)list.Items.Single().Context!;
        Assert.That(editor.InactiveReason.Value, Is.Null);

        chain.Children.Remove(group);
        delayGroup.Children.Add(group);
        string? inside = editor.InactiveReason.Value;
        delayGroup.Children.Remove(group);
        chain.Children.Add(group);

        Assert.Multiple(() =>
        {
            Assert.That(inside, Is.EqualTo(Reason(delay)));
            Assert.That(editor.InactiveReason.Value, Is.Null);
        });
    }

    private static string Reason(DelayAnimationEffect delay) =>
        string.Format(MessageStrings.EffectDoesNothingInside, TypeDisplayHelpers.GetLocalizedName(delay.GetType()));

    private static Element NewElement(FilterEffect effect) =>
        new()
        {
            Uri = new Uri(Path.Combine(BeutlHomeIsolation.CurrentHome!, $"inactive-mark-{Guid.NewGuid():N}.belm")),
            Objects = { new RectShape { FilterEffect = { Value = effect } } },
        };

    private static FilterEffectEditorViewModel Expand(FilterEffectEditorViewModel editor)
    {
        editor.IsExpanded.Value = true;
        HeadlessTestHelpers.Settle();
        return editor;
    }

    // The editor of the effect in the group that the given editor shows, expanded.
    private static FilterEffectEditorViewModel Item(FilterEffectEditorViewModel group, FilterEffect effect) =>
        Expand(
            group
                .Group.Value!.Items.Select(item => item.Context)
                .OfType<FilterEffectEditorViewModel>()
                .Single(editor => ReferenceEquals(editor.Value.Value, effect))
        );

    // The editor of the Delay Animation's Effect property, expanded.
    private static FilterEffectEditorViewModel DelayEffectEditor(FilterEffectEditorViewModel delay) =>
        Expand(
            Flatten(delay.Properties.Value!.Properties, includeGroups: false)
                .OfType<FilterEffectEditorViewModel>()
                .Single()
        );

    private static FilterEffectListItemEditor Row(Window window, FilterEffect effect) =>
        window
            .GetVisualDescendants()
            .OfType<FilterEffectListItemEditor>()
            .Single(row => ReferenceEquals((row.DataContext as FilterEffectEditorViewModel)?.Value.Value, effect));

    private static FluentIcon Mark(Control editor) => editor.FindControl<FluentIcon>("inactiveMark")!;

    private static IEditorContext Host(HistoryManager history)
    {
        Mock<IEditorContext> host = TestShell.CreateEditorContextMock();
        host.Setup(h => h.GetService(typeof(IPropertyEditorFactory)))
            .Returns(new PropertyEditorFactoryAdapter(TestShell.Extensions));
        host.Setup(h => h.GetService(typeof(ExtensionProvider))).Returns(TestShell.Extensions);
        host.Setup(h => h.GetService(typeof(HistoryManager))).Returns(history);
        return host.Object;
    }
}

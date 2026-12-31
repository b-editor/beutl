using System.Globalization;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Beutl.Audio.Effects;
using Beutl.Collections;
using Beutl.Controls;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.LibraryTab.ViewModels;
using Beutl.Editor.Components.LibraryTab.Views;
using Beutl.Editor.Components.LibraryThumbnails;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Editor.Services;
using Beutl.Graphics.Effects;
using Beutl.Language;
using Beutl.Services;
using Beutl.Testing.Headless;
using static Avalonia.VisualExtensions;

namespace Beutl.HeadlessUITests;

[TestFixture]
public sealed class LibraryEffectCategoryTests
{
    [AvaloniaTest]
    public void Reverb_follows_delay_in_the_audio_library()
    {
        using var library = new LibraryService();
        LibraryRegistrar.RegisterAll(library);
        using var viewModel = new LibraryTabViewModel(TestShell.FontManager, library, TestShell.Configuration.EditorConfig);
        viewModel.SelectedKind.Value = LibraryKind.Audio;
        var items = viewModel.Kinds[(int)LibraryKind.Audio].Sections
            .Single(s => s.Key.Id == KnownLibraryGroupIds.AudioEffectDelayAndModulation).Items;
        var reverb = items.SkipWhile(item => item.Type != typeof(DelayEffect)).Skip(1).First();
        Assert.That(reverb.Type, Is.EqualTo(typeof(ReverbEffect)));
        Assert.That(reverb.DisplayName, Is.EqualTo(AudioStrings.ReverbEffect));
        Assert.That(reverb.Description, Is.EqualTo(AudioStrings.ReverbEffect_LibraryDescription));
        Assert.That(reverb.Drawing, Is.Not.Null);
    }

    [AvaloniaTest]
    public void The_Effects_tab_shows_categories_from_the_library_and_keeps_ungrouped_effects()
    {
        using var library = new LibraryService();
        LibraryRegistrar.RegisterAll(library);
        using var viewModel = new LibraryTabViewModel(TestShell.FontManager, library, TestShell.Configuration.EditorConfig);
        viewModel.SelectedKind.Value = LibraryKind.Effects;
        var view = new LibraryTabView { DataContext = viewModel };
        var window = new Window { Content = view, Width = 480, Height = 640 };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(3);

            string?[] headings = Headings(view).Select(text => text.Text).ToArray();
            Assert.Multiple(() =>
            {
                Assert.That(headings, Is.EqualTo(Sections(viewModel).Select(section => section.Title)));
                Assert.That(Sections(viewModel).First().Key.Id, Is.EqualTo(KnownLibraryGroupIds.FilterEffectBlurAndSharpen));
                Assert.That(headings.Take(2), Is.EqualTo(new[]
                {
                    GraphicsStrings.FilterEffectCategory_BlurAndSharpen,
                    GraphicsStrings.FilterEffectCategory_ColorCorrection,
                }));
                Assert.That(Sections(viewModel).Where(section => section.Key.Id != KnownLibraryGroupIds.Transform)
                        .SelectMany(section => section.Items).Select(entry => entry.Type),
                    Is.EquivalentTo(library.GetTypesFromFormat(KnownLibraryItemFormats.FilterEffect)));
            });

            library.Register<FilterEffectGroup>(KnownLibraryItemFormats.FilterEffect, "Extension effect");
            HeadlessTestHelpers.Render(3);
            // After the transforms too.
            LibrarySection others = Sections(viewModel)[^1];
            Assert.Multiple(() =>
            {
                Assert.That(others.Title, Is.EqualTo(Strings.Others));
                Assert.That(others.Items.Single().Type, Is.EqualTo(typeof(FilterEffectGroup)));
                Assert.That(Headings(view).Any(text => text.Text == Strings.Others), Is.True);
            });
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest, SetUICulture("en-US")]
    public void The_Effects_tab_recognizes_built_in_categories_registered_in_another_language()
    {
        using var library = new LibraryService();
        CultureInfo previousCulture = CultureInfo.CurrentUICulture;
        string registeredTitle;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ja-JP");
            LibraryRegistrar.RegisterAll(library);
            registeredTitle = GraphicsStrings.FilterEffectCategory_BlurAndSharpen;
        }
        finally
        {
            CultureInfo.CurrentUICulture = previousCulture;
        }

        using var viewModel = new LibraryTabViewModel(TestShell.FontManager, library, TestShell.Configuration.EditorConfig);
        LibrarySection section = Sections(viewModel).Single(section =>
            section.Key.Id == KnownLibraryGroupIds.FilterEffectBlurAndSharpen);
        Assert.Multiple(() =>
        {
            Assert.That(registeredTitle, Is.Not.EqualTo(GraphicsStrings.FilterEffectCategory_BlurAndSharpen));
            Assert.That(section.Title, Is.EqualTo(registeredTitle));
            Assert.That(section.Items.Select(item => item.Type), Does.Contain(typeof(Blur)));
        });
    }

    [AvaloniaTest, SetUICulture("en-US")]
    [TestCase(false, TestName = "An_extension_without_ids_joins_the_built_in_groups_by_name")]
    [TestCase(true, TestName = "An_extension_with_built_in_ids_joins_groups_with_different_display_names")]
    public void An_extension_joins_built_in_effect_categories(bool useIds)
    {
        using var library = new LibraryService();
        LibraryRegistrar.RegisterAll(library);
        using var viewModel = new LibraryTabViewModel(TestShell.FontManager, library, TestShell.Configuration.EditorConfig);
        int initialSectionCount = Sections(viewModel).Count;

        if (useIds)
        {
            library.RegisterGroup("Extension's effect heading", null, KnownLibraryGroupIds.FilterEffect, root => root
                .AddGroup("Extension's blur heading", null, KnownLibraryGroupIds.FilterEffectBlurAndSharpen, group => group
                    .Add<FilterEffectGroup>(KnownLibraryItemFormats.FilterEffect, "Extension effect")));
        }
        else
        {
            library.RegisterGroup(GraphicsStrings.FilterEffect, root => root
                .AddGroup(GraphicsStrings.FilterEffectCategory_BlurAndSharpen, group => group
                    .Add<FilterEffectGroup>(KnownLibraryItemFormats.FilterEffect, "Extension effect")));
        }

        Dispatcher.UIThread.RunJobs();
        var root = library.Items.OfType<GroupLibraryItem>().Single(group => group.Id == KnownLibraryGroupIds.FilterEffect);
        var category = root.Items.OfType<GroupLibraryItem>().Single(group => group.Id == KnownLibraryGroupIds.FilterEffectBlurAndSharpen);
        LibrarySection section = Sections(viewModel).Single(section =>
            section.Key.Id == KnownLibraryGroupIds.FilterEffectBlurAndSharpen);
        Assert.Multiple(() =>
        {
            Assert.That(category.Items.OfType<SingleTypeLibraryItem>().Select(item => item.ImplementationType),
                Does.Contain(typeof(FilterEffectGroup)));
            Assert.That(Sections(viewModel), Has.Count.EqualTo(initialSectionCount));
            Assert.That(section.Title, Is.EqualTo(GraphicsStrings.FilterEffectCategory_BlurAndSharpen));
            Assert.That(section.Items.Select(item => item.Type), Does.Contain(typeof(FilterEffectGroup)));
        });
    }

    [AvaloniaTest]
    public async Task Categories_with_different_ids_stay_separate_when_their_titles_match()
    {
        using var library = new LibraryService();
        const string title = "Adjustments";
        library.RegisterGroup(title, null, "Test.Blur", group => group.Add<Blur>(KnownLibraryItemFormats.FilterEffect, "Blur"));
        library.RegisterGroup(title, null, "Test.Sharpen", group => group.Add<Sharpen>(KnownLibraryItemFormats.FilterEffect, "Sharpen"));
        using var viewModel = new LibraryTabViewModel(TestShell.FontManager, library, TestShell.Configuration.EditorConfig);
        LibrarySection[] sections = [.. Sections(viewModel)];
        library.Register<FilterEffectGroup>(KnownLibraryItemFormats.FilterEffect, "Extension effect");
        Dispatcher.UIThread.RunJobs();

        Assert.Multiple(() =>
        {
            Assert.That(Sections(viewModel), Has.Count.EqualTo(3));
            Assert.That(Sections(viewModel)[0], Is.SameAs(sections[0]));
            Assert.That(Sections(viewModel)[1], Is.SameAs(sections[1]));
            Assert.That(sections[0].Items.Single().Type, Is.EqualTo(typeof(Blur)));
            Assert.That(sections[1].Items.Single().Type, Is.EqualTo(typeof(Sharpen)));
        });

        var picker = new SelectLibraryItemDialogViewModel(TestShell.FontManager, library,
            KnownLibraryItemFormats.FilterEffect, typeof(FilterEffect));
        try
        {
            await picker.SearchTask;
            Assert.That(picker.Items.OrderBy(item => item.Section!.Order).Select(item => (item.Section!.Title, TypeOf(item))),
                Is.EqualTo(new[] { (title, typeof(Blur)), (title, typeof(Sharpen)), (Strings.Others, typeof(FilterEffectGroup)) }));
            Assert.That(picker.Items.Select(item => item.Section).Distinct().Count(), Is.EqualTo(3));
        }
        finally
        {
            picker.ReleaseThumbnails();
        }
    }

    [AvaloniaTest, SetUICulture("en-US")]
    [TestCase(null)]
    [TestCase("")]
    public async Task The_Effects_tab_shows_a_tooltip_only_for_a_registered_category_description(string? missingDescription)
    {
        const string description = "Soften details, add motion blur, or sharpen edges.";
        using var library = new LibraryService();
        library.RegisterGroup(GraphicsStrings.FilterEffect, root => root
            .AddGroup(GraphicsStrings.FilterEffectCategory_BlurAndSharpen, description, group => group
                .Add<Blur>(KnownLibraryItemFormats.FilterEffect, GraphicsStrings.Blur)
                .Add<Sharpen>(KnownLibraryItemFormats.FilterEffect, GraphicsStrings.Sharpen)
                .Add<MotionBlur>(KnownLibraryItemFormats.FilterEffect, GraphicsStrings.MotionBlur))
            .AddGroup(GraphicsStrings.FilterEffectCategory_ColorCorrection, missingDescription, group => group
                .Add<Brightness>(KnownLibraryItemFormats.FilterEffect, GraphicsStrings.Brightness)
                .Add<Curves>(KnownLibraryItemFormats.FilterEffect, GraphicsStrings.Curves)
                .Add<Saturate>(KnownLibraryItemFormats.FilterEffect, GraphicsStrings.Saturate)));
        using var viewModel = new LibraryTabViewModel(TestShell.FontManager, library, TestShell.Configuration.EditorConfig);
        viewModel.SelectedKind.Value = LibraryKind.Effects;
        var view = new LibraryTabView { DataContext = viewModel };
        var window = new Window { Content = view, Width = 490, Height = 350 };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(3);

            Button[] headings = view.GetVisualDescendants().OfType<Button>()
                .Where(button => button.Classes.Contains("librarySectionTitle"))
                .ToArray();
            Button described = headings.Single(button =>
                HeadingText(button).Text == GraphicsStrings.FilterEffectCategory_BlurAndSharpen);
            Button undescribed = headings.Single(button =>
                HeadingText(button).Text == GraphicsStrings.FilterEffectCategory_ColorCorrection);
            Assert.Multiple(() =>
            {
                Assert.That(ToolTip.GetTip(described), Is.EqualTo(description));
                Assert.That(ToolTip.GetTip(undescribed), Is.Null);
                Assert.That(view.GetVisualDescendants().OfType<TextBlock>()
                    .Any(text => text.IsVisible && text.Text == description), Is.False);
            });

            bool capture = HeadlessCapture.IsRequested && missingDescription == null;
            if (capture)
            {
                await HeadlessTestHelpers.WaitUntilAsync(() =>
                {
                    HeadlessTestHelpers.Render();
                    AnimatedThumbnail[] shown = view.GetVisualDescendants().OfType<AnimatedThumbnail>()
                        .Where(thumbnail => thumbnail.IsOnScreen && thumbnail.Source != null).ToArray();
                    return shown.Length > 0 && shown.All(thumbnail =>
                        thumbnail.Source!.Still != null || thumbnail.Source is LibraryThumbnailSource { Failed: true });
                });
            }

            var hoverPoint = described.TranslatePoint(new Avalonia.Point(12, described.Bounds.Height / 2), window)!.Value;
            window.MouseMove(hoverPoint, RawInputModifiers.None);
            await HeadlessTestHelpers.WaitUntilAsync(() => ToolTip.GetIsOpen(described));
            HeadlessTestHelpers.Render();
            ToolTip tooltip = window.GetVisualDescendants().OfType<ToolTip>().Single();
            Assert.That(tooltip.Content, Is.EqualTo(description));

            if (capture)
            {
                await HeadlessTestHelpers.WaitUntilAsync(() =>
                {
                    HeadlessTestHelpers.Render();
                    return tooltip.Opacity >= 0.99;
                });
                HeadlessCapture.SaveIfRequested(window, nameof(LibraryEffectCategoryTests), "library-effects-tooltip");
            }
        }
        finally
        {
            window.Close();
        }
    }

    private static CoreList<LibrarySection> Sections(LibraryTabViewModel viewModel)
        => viewModel.Kinds[(int)LibraryKind.Effects].Sections;

    private static TextBlock HeadingText(Button heading)
        => heading.GetVisualDescendants().OfType<TextBlock>().Single();

    private static IEnumerable<TextBlock> Headings(LibraryTabView view)
        => view.GetVisualDescendants().OfType<Button>()
            .Where(button => button.IsEffectivelyVisible && button.Classes.Contains("librarySectionTitle"))
            .Select(HeadingText);

    private static Type TypeOf(PinnableLibraryItem item) => ((SingleTypeLibraryItem)item.UserData).ImplementationType;

    private static string?[] PickerHeadings(LibraryItemPickerFlyoutPresenter presenter)
        => [.. presenter.Groups?.Select(group => group.Title) ?? []];

    [AvaloniaTest, SetUICulture("en-US")]
    public async Task The_filter_effect_picker_lists_the_categories_until_something_is_searched_for()
    {
        using var library = new LibraryService();
        LibraryRegistrar.RegisterAll(library);
        var viewModel = new SelectLibraryItemDialogViewModel(TestShell.FontManager, library,
            KnownLibraryItemFormats.FilterEffect, typeof(FilterEffect));
        viewModel.InitializeReferences([new TargetObjectInfo("Existing blur", new Blur())]);
        using var tab = new LibraryTabViewModel(TestShell.FontManager, library, TestShell.Configuration.EditorConfig);
        var host = new Button { Content = "Pick" };
        var window = new Window { Content = host, Width = 540, Height = 640 };
        try
        {
            window.Show();
            Task<object?> picked = LibraryItemPickerHelper.ShowAsync(host, viewModel, KnownLibraryItemFormats.FilterEffect);
            await viewModel.SearchTask;
            HeadlessTestHelpers.Render(3);
            var presenter = window.GetVisualDescendants().OfType<LibraryItemPickerFlyoutPresenter>().Single();
            // The tab has the transforms as well.
            LibrarySection[] sections = [.. Sections(tab).Where(section => section.Items[0].Type.IsAssignableTo(typeof(FilterEffect)))];

            Assert.Multiple(() =>
            {
                Assert.That(PickerHeadings(presenter), Is.EqualTo(sections.Select(section => section.Title)));
                Assert.That(presenter.ListedItems!.Select(TypeOf),
                    Is.EqualTo(sections.SelectMany(section => section.Items).Select(item => item.Type)));
            });

            window.KeyTextInput(nameof(RadialBlur));
            Press(Key.Down, PhysicalKey.ArrowDown);
            Assert.That(PickerHeadings(presenter), Is.Empty);
            Press(Key.Enter, PhysicalKey.Enter);
            Assert.That(await picked.WaitAsync(TestLimits.Hang), Is.EqualTo(typeof(RadialBlur)));
        }
        finally
        {
            window.Close();
        }

        void Press(Key key, PhysicalKey physical, RawInputModifiers modifiers = RawInputModifiers.None)
        {
            window.KeyPress(key, modifiers, physical, null);
            window.KeyRelease(key, modifiers, physical, null);
            HeadlessTestHelpers.Render();
        }
    }

    [AvaloniaTest]
    public async Task The_expanded_effect_picker_lists_the_other_types_last()
    {
        using var library = new LibraryService();
        LibraryRegistrar.RegisterAll(library);
        const string format = KnownLibraryItemFormats.FilterEffect;
        var viewModel = new SelectLibraryItemDialogViewModel(TestShell.FontManager, library, format, typeof(FilterEffect));
        var host = new Button { Content = "Pick" };
        var window = new Window { Content = host, Width = 540, Height = 640 };
        var flyout = new LibraryItemPickerFlyout(viewModel);
        try
        {
            window.Show();
            flyout.ShowAt(host, true);
            await viewModel.SearchTask;
            HeadlessTestHelpers.Render(3);
            var presenter = (LibraryItemPickerFlyoutPresenter)flyout.Popup.Child!;
            string?[] categories = PickerHeadings(presenter);
            Assert.That(categories, Does.Not.Contain(Strings.Others));

            presenter.ShowAll = true;
            await viewModel.SearchTask.WaitAsync(TestLimits.Hang);
            HeadlessTestHelpers.Render();
            Assert.That(PickerHeadings(presenter), Is.EqualTo(categories.Append(Strings.Others)));
            IReadOnlySet<Type> registered = library.GetTypesFromFormat(format);
            Type[] otherTypes = [.. presenter.ListedItems!.Skip(presenter.Groups![^1].Start).Select(TypeOf)];
            Assert.That(otherTypes, Does.Contain(typeof(FilterEffectGroup)));
            Assert.That(otherTypes.Any(registered.Contains), Is.False);

            presenter.ShowAll = false;
            await viewModel.SearchTask;
            HeadlessTestHelpers.Render();
            Assert.That(PickerHeadings(presenter), Is.EqualTo(categories));
            Assert.That(viewModel.Items.Select(TypeOf), Is.EquivalentTo(registered));
        }
        finally
        {
            flyout.Hide();
            window.Close();
            viewModel.ReleaseThumbnails();
        }
    }

    [AvaloniaTest]
    public async Task The_audio_effect_picker_has_the_categories_of_the_audio_catalog()
    {
        using var library = new LibraryService();
        LibraryRegistrar.RegisterAll(library);
        var viewModel = new SelectLibraryItemDialogViewModel(TestShell.FontManager, library,
            KnownLibraryItemFormats.AudioEffect, typeof(AudioEffect));
        await viewModel.SearchTask;

        Assert.That(viewModel.Items.Where(item => item.Section!.Title == AudioStrings.AudioEffectCategory_Dynamics).Select(TypeOf),
            Is.EquivalentTo(new[] { typeof(CompressorEffect), typeof(DuckingEffect), typeof(LimiterEffect), typeof(GateEffect), typeof(FadeEffect) }));
    }
}

using System.Globalization;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using Beutl.Collections;
using Beutl.Controls;
using Beutl.Editor.Components.LibraryTab.ViewModels;
using Beutl.Editor.Components.LibraryTab.Views;
using Beutl.Editor.Components.LibraryThumbnails;
using Beutl.Editor.Services;
using Beutl.Graphics.Transitions;
using Beutl.Language;
using Beutl.Services;
using Beutl.Testing.Headless;

namespace Beutl.HeadlessUITests;

[TestFixture]
public sealed class LibraryTransitionCategoryTests
{
    private static readonly (string Id, Type[] Types)[] s_categories =
    [
        (KnownLibraryGroupIds.ClipTransitionFadesAndDissolves,
            [typeof(CrossDissolveTransition), typeof(FadeTransition), typeof(DipToColorTransition)]),
        (KnownLibraryGroupIds.ClipTransitionWipes,
            [typeof(WipeTransition), typeof(IrisTransition), typeof(SplitTransition), typeof(BlindsTransition), typeof(CheckerboardTransition)]),
        (KnownLibraryGroupIds.ClipTransitionMotion,
            [typeof(PushTransition), typeof(SlideTransition), typeof(ZoomTransition), typeof(ZoomBlurTransition), typeof(WhipPanTransition)]),
        (KnownLibraryGroupIds.ClipTransitionStylized,
            [typeof(GlitchTransition), typeof(LightLeakTransition)]),
    ];

    [AvaloniaTest, SetUICulture("en")]
    [TestCase("en")]
    [TestCase("ja")]
    [TestCase("es")]
    [TestCase("ko-KR")]
    [TestCase("zh-CN")]
    public async Task The_Transitions_tab_sections_use_the_same_ids_in_every_registration_language(string language)
    {
        using var library = new LibraryService();
        CultureInfo previousCulture = CultureInfo.CurrentUICulture;
        string[] localizedTitles;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(language);
            LibraryRegistrar.RegisterAll(library);
            localizedTitles =
            [
                GraphicsStrings.ClipTransitionCategory_FadesAndDissolves,
                GraphicsStrings.ClipTransitionCategory_Wipes,
                GraphicsStrings.ClipTransitionCategory_Motion,
                GraphicsStrings.ClipTransitionCategory_Stylized,
            ];
        }
        finally
        {
            CultureInfo.CurrentUICulture = previousCulture;
        }

        const string format = KnownLibraryItemFormats.ClipTransition;
        using var viewModel = new LibraryTabViewModel(TestShell.FontManager, library, TestShell.Configuration.EditorConfig);
        CoreList<LibrarySection> sections = viewModel.Kinds[(int)LibraryKind.Transitions].Sections;
        Assert.That(sections.Select(section => section.Key.Id), Is.EqualTo(s_categories.Select(category => category.Id)));
        Assert.That(library.GetTypesFromFormat(format), Is.EquivalentTo(s_categories.SelectMany(category => category.Types)));

        viewModel.SelectedKind.Value = LibraryKind.Transitions;
        var view = new LibraryTabView { DataContext = viewModel };
        var window = new Window { Content = view, Width = 640, Height = 880 };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(3);
            string?[] headings = view.GetVisualDescendants().OfType<Button>()
                .Where(button => button.IsEffectivelyVisible && button.Classes.Contains("librarySectionTitle"))
                .Select(button => button.GetVisualDescendants().OfType<TextBlock>().Single().Text)
                .ToArray();
            Assert.Multiple(() =>
            {
                Assert.That(headings, Is.EqualTo(localizedTitles));
                for (int i = 0; i < s_categories.Length; i++)
                {
                    Assert.That(sections[i].Items.Select(entry => entry.Type),
                        Is.EqualTo(s_categories[i].Types), s_categories[i].Id);
                }
            });

            if (HeadlessCapture.IsRequested && language == "en")
            {
                await HeadlessTestHelpers.WaitUntilAsync(() =>
                {
                    HeadlessTestHelpers.Render();
                    AnimatedThumbnail[] shown = view.GetVisualDescendants().OfType<AnimatedThumbnail>()
                        .Where(thumbnail => thumbnail.IsOnScreen && thumbnail.Source != null)
                        .ToArray();
                    return shown.Length > 0 && shown.All(thumbnail =>
                        thumbnail.Source!.Still != null || thumbnail.Source is LibraryThumbnailSource { Failed: true });
                }, TimeSpan.FromSeconds(30), "The transition thumbnails did not settle.");
                HeadlessCapture.SaveIfRequested(view, nameof(LibraryTransitionCategoryTests), "transitions-all-categories");
            }
        }
        finally
        {
            window.Close();
        }
    }
}

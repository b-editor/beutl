using Avalonia.Headless.NUnit;
using Avalonia.Threading;
using Beutl.Editor.Components.LibraryTab.ViewModels;
using Beutl.Graphics.Shapes;
using Beutl.Services;

namespace Beutl.HeadlessUITests;

[TestFixture]
public sealed class LibraryTabSearchLifetimeTests
{
    [AvaloniaTest]
    public void A_search_puts_the_best_matches_first()
    {
        using var library = new LibraryService();
        library.Register<GeometryShape>(KnownLibraryItemFormats.EngineObject, "Another", "Rect");
        library.Register<RectShape>(KnownLibraryItemFormats.EngineObject, "Other");
        library.Register<EllipseShape>(KnownLibraryItemFormats.EngineObject, "Rect");
        using var viewModel = new LibraryTabViewModel(TestShell.FontManager, library, TestShell.Configuration.EditorConfig);

        viewModel.SearchText.Value = "Rect";

        // By name, then by the name of the type, then by the description.
        Assert.That(viewModel.SearchResults.Single().Items.Select(entry => entry.Type),
            Is.EqualTo(new[] { typeof(EllipseShape), typeof(RectShape), typeof(GeometryShape) }));
    }

    [AvaloniaTest]
    public void A_library_change_that_arrives_after_the_tab_closes_does_not_fill_it()
    {
        using var library = new LibraryService();
        using var viewModel = new LibraryTabViewModel(TestShell.FontManager, library, TestShell.Configuration.EditorConfig);
        viewModel.SearchText.Value = "Needle";

        // The change is queued for the UI thread while the tab is open.
        library.Register<RectShape>(KnownLibraryItemFormats.EngineObject, "Needle");
        viewModel.Dispose();
        Dispatcher.UIThread.RunJobs();

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.SearchResults, Is.Empty);
            Assert.That(viewModel.Kinds.SelectMany(kind => kind.Sections), Is.Empty);
        });
    }
}

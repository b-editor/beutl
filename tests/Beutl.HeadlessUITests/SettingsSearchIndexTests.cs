using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Headless.NUnit;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Controls;
using Beutl.Pages;
using Beutl.Pages.SettingsPages;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.ViewModels.SettingsPages;

namespace Beutl.HeadlessUITests;

// SettingsSearchIndex lists by hand what is on the settings pages. A row that is added to a page, or that changes there,
// has to change in the index too.
[TestFixture]
public sealed class SettingsSearchIndexTests
{
    [AvaloniaTest]
    [TestCase(typeof(AccountSettingsScreen), typeof(AccountSettingsPageViewModel))]
    [TestCase(typeof(ViewSettingsPage), typeof(ViewSettingsPageViewModel))]
    [TestCase(typeof(EditorSettingsPage), typeof(EditorSettingsPageViewModel))]
    [TestCase(typeof(PreviewSettingsPage), typeof(PreviewSettingsPageViewModel))]
    [TestCase(typeof(PerformanceSettingsPage), typeof(PerformanceSettingsPageViewModel))]
    [TestCase(typeof(VersionControlSettingsPage), typeof(VersionControlSettingsPageViewModel))]
    [TestCase(typeof(FontSettingsPage), typeof(FontSettingsPageViewModel))]
    [TestCase(typeof(ExtensionsSettingsPage), typeof(ExtensionsSettingsPageViewModel))]
    [TestCase(typeof(AiAgentSettingsPage), typeof(AiAgentSettingsPageViewModel))]
    [TestCase(typeof(BrowserSettingsPage), typeof(BrowserSettingsPageViewModel))]
    [TestCase(typeof(TerminalSettingsPage), typeof(TerminalSettingsPageViewModel))]
    [TestCase(typeof(PrivacySettingsPage), typeof(PrivacySettingsPageViewModel))]
    [TestCase(typeof(InformationPage), typeof(InformationPageViewModel))]
    public async Task The_index_has_the_rows_of_the_page(Type pageType, Type contextType)
    {
        await TestReset.ResetShellAsync();
        using SettingsDialogViewModel settings = TestShell.MainViewModel.CreateSettingsDialog();
        var page = (Control)Activator.CreateInstance(pageType)!;
        page.DataContext = typeof(SettingsDialogViewModel).GetProperties().Single(property => property.PropertyType == contextType)
            .GetValue(settings);
        var window = new Window { Width = 800, Height = 800, Content = page };
        window.Show();
        try
        {
            HeadlessTestHelpers.Render(3);
            // A section of a service that the tests do not have hides itself, and is in the index all the same.
            foreach (UserControl section in page.GetVisualDescendants().OfType<UserControl>().ToArray())
                section.IsVisible = true;
            HeadlessTestHelpers.Render(3);
            Dictionary<(string?, string), SettingsSearchRow> index = SettingsSearchIndex.Read().Single(item => item.Context == contextType)
                .Rows.ToDictionary(row => (row.Section, row.Title));
            // Without those of lists, whose names are not known before the page is there, and those inside another row.
            OptionsDisplayItem[] rows = [.. page.GetVisualDescendants().OfType<OptionsDisplayItem>()
                .Where(row => row.IsEffectivelyVisible && row.FindAncestorOfType<ItemsControl>() is null
                    && row.FindAncestorOfType<OptionsDisplayItem>() is null)];
            // The account's rows are all there, without an account too, as the test shows the screen by itself.
            string[] expected = [.. index.Values
                .Where(row => contextType == typeof(AccountSettingsPageViewModel) || row.IsShown?.Invoke(settings) != false)
                .Select(row => row.Title)];
            string[] shown = [.. rows.Select(row => SettingsDialog.FindTitle(row) ?? "")];
            Assert.That(shown, Is.EqualTo(expected),
                $"The titles of the rows, in their order. SettingsSearchIndex lacks [{string.Join(", ", shown.Except(expected))}] "
                + $"and has [{string.Join(", ", expected.Except(shown))}] that the page does not show.");

            ControlTheme sectionTheme = (ControlTheme)Application.Current!.FindResource("BodyStrongTextBlockStyle")!;
            bool hasSyncedSettings = page.GetVisualDescendants().OfType<SettingsSyncScopeSelector>().Any();
            string? sectionTitle = null;
            Assert.Multiple(() =>
            {
                foreach (Visual visual in page.GetVisualDescendants())
                {
                    if (visual is TextBlock { Theme: { } theme } title && theme == sectionTheme && title.FindAncestorOfType<OptionsDisplayItem>() is null)
                        sectionTitle = title.Text;
                    if (visual is not OptionsDisplayItem row || !rows.Contains(row))
                        continue;

                    SettingsSearchRow found = index[(sectionTitle, SettingsDialog.FindTitle(row)!)];
                    Assert.That(found.Section, Is.EqualTo(sectionTitle), $"The section of {found.Title}");
                    Assert.That(found.ThisEnvironmentOnly, Is.EqualTo(hasSyncedSettings && SettingsSyncRow.GetKeys(row) is null),
                        $"Whether {found.Title} is about this environment only");
                    // A description that changes with the value is not in the index.
                    if (row.Description is string { Length: > 0 } description
                        && BindingOperations.GetBindingExpressionBase(row, OptionsDisplayItem.DescriptionProperty) is null)
                    {
                        Assert.That(found.Description, Is.EqualTo(description), $"The description of {found.Title}");
                    }

                    if (row.ActionButton is ComboBox choices)
                    {
                        Assert.That(choices.Items.OfType<ComboBoxItem>().Select(choice => choice.Content), Is.SubsetOf(found.Choices),
                            $"The choices of {found.Title}");
                    }
                }
            });
        }
        finally
        {
            window.Close();
            page.DataContext = null;
        }
    }
}

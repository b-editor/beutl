using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using Beutl.Configuration;
using Beutl.Editor;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.MissingMediaTab;
using Beutl.Editor.Components.MissingMediaTab.ViewModels;
using Beutl.Editor.Components.MissingMediaTab.Views;
using Beutl.Graphics;
using Beutl.Language;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Testing.Headless;
using FluentAvalonia.UI.Controls;
using Moq;
using static Beutl.HeadlessUITests.SharedMediaFolderCloneTestSupport;
using static Beutl.HeadlessUITests.SharedMediaRepositoryServiceTests;

namespace Beutl.HeadlessUITests;

public partial class MissingMediaTests
{
    [AvaloniaTest]
    public async Task Missing_media_tab_shows_an_absent_shared_folder_as_one_row_and_chooses_it()
    {
        await TestReset.ResetShellAsync();
        string directory = NewDirectory();
        string footage = Directory.CreateDirectory(Path.Combine(directory, "footage")).FullName;
        string first = Path.Combine(footage, "first.png");
        string second = Path.Combine(footage, "second.png");
        File.WriteAllBytes(first, s_png);
        File.WriteAllBytes(second, s_png);
        string otherMissing = Path.Combine(directory, "other", "other.png");
        string moved = Path.Combine(directory, "moved-footage");
        var configuration = TestShell.Configuration;
        configuration.EditorConfig.SharedMediaFolders["footage"] = footage;
        var editor = await CreateEditorAsync();
        try
        {
            using (editor.HistoryManager.SuppressRecording())
            {
                AddImage(editor.Scene, first, "FolderFirst");
                AddImage(editor.Scene, second, "FolderSecond");
                AddImage(editor.Scene, otherMissing, "Other");
            }

            Directory.Move(footage, moved);
            using var viewModel = new MissingMediaViewModel(editor);
            Assert.Multiple(() =>
            {
                MissingMediaFolderRowViewModel folder = viewModel.FolderRows.Single();
                Assert.That(folder.Name, Is.EqualTo("footage"));
                Assert.That(folder.ExpectedLocation, Is.EqualTo(Path.TrimEndingDirectorySeparator(footage)));
                Assert.That(folder.FileCount, Is.EqualTo(2));
                Assert.That(folder.FileCountText, Is.EqualTo(string.Format(MissingMediaStrings.FilesCount, 2)));
                Assert.That(viewModel.Rows.Select(row => row.Name), Is.EqualTo(new[] { "other.png" }));
                Assert.That(viewModel.IsEmpty.Value, Is.False);
                Assert.That(viewModel.RowCount.Value, Is.EqualTo(2));
                // The folder's two files and the other file are all missing.
                Assert.That(
                    viewModel.Summary.Value,
                    Is.EqualTo(string.Format(MissingMediaStrings.CandidateSummary, 3, 0, 0, 0))
                );
            });

            var view = new MissingMediaView { DataContext = viewModel };
            var window = new Window
            {
                Content = view,
                Width = 360,
                Height = 600,
            };
            var folder = new Mock<IStorageFolder>();
            folder.Setup(item => item.Path).Returns(new Uri(moved));
            var storage = new Mock<IStorageProvider>();
            storage
                .Setup(provider => provider.OpenFolderPickerAsync(It.IsAny<FolderPickerOpenOptions>()))
                .ReturnsAsync(() => new[] { folder.Object });
            TestStorageProviderFactory.SetProvider(window, storage.Object);
            try
            {
                window.Show();
                HeadlessTestHelpers.Render(3);
                viewModel.UseAllCandidates();
                Assert.That(viewModel.FolderRows, Has.Count.EqualTo(1));
                MissingMediaFolderRowViewModel folderRow = viewModel.FolderRows.Single();
                Border rowView = view.GetVisualDescendants()
                    .OfType<Border>()
                    .Single(border => border.Name == "MissingMediaFolderRow");
                Button chooseFolder = rowView
                    .GetVisualDescendants()
                    .OfType<Button>()
                    .Single(button => button.Name == "ChooseFolderButton");
                Assert.Multiple(() =>
                {
                    Assert.That(chooseFolder.DataContext, Is.SameAs(folderRow));
                    Assert.That(
                        rowView.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Text == "footage"),
                        Is.True
                    );
                    Assert.That(
                        rowView
                            .GetVisualDescendants()
                            .OfType<TextBlock>()
                            .Any(text => text.Text == MissingMediaStrings.FolderNotOnThisComputer),
                        Is.True
                    );
                    Assert.That(
                        rowView
                            .GetVisualDescendants()
                            .OfType<TextBlock>()
                            .Any(text => text.Text == MissingMediaStrings.FilesCount.Replace("{0}", "2")),
                        Is.True
                    );
                });

                chooseFolder.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await HeadlessTestHelpers.WaitUntilAsync(() =>
                    viewModel.FolderRows.Count == 0 && !viewModel.IsBusy.Value
                );
                Assert.Multiple(() =>
                {
                    Assert.That(
                        configuration.EditorConfig.SharedMediaFolders["footage"],
                        Is.EqualTo(Path.TrimEndingDirectorySeparator(moved))
                    );
                    Assert.That(viewModel.Rows.Select(row => row.Name), Is.EqualTo(new[] { "other.png" }));
                    Assert.That(
                        editor.Scene.Children.Select(element =>
                            ((SourceImage)element.Objects.Single()).Source.Value!.Uri.LocalPath
                        ),
                        Is.EquivalentTo(
                            new[] { Path.Combine(moved, "first.png"), Path.Combine(moved, "second.png"), otherMissing }
                        )
                    );
                });
                storage.Verify(
                    provider =>
                        provider.OpenFolderPickerAsync(
                            It.Is<FolderPickerOpenOptions>(options => !options.AllowMultiple)
                        ),
                    Times.Once
                );

                string replacement = Path.Combine(directory, "replacement.png");
                File.WriteAllBytes(replacement, s_png);
                await viewModel.SetReplacementAsync(viewModel.Rows.Single(), replacement);
                await viewModel.WaitForCandidatesAsync();
                Assert.That(await viewModel.ApplyAsync(), Is.True, viewModel.Error.Value);
                Assert.Multiple(() =>
                {
                    Assert.That(viewModel.Rows, Is.Empty);
                    Assert.That(viewModel.FolderRows, Is.Empty);
                    Assert.That(viewModel.IsEmpty.Value, Is.True);
                });
                using var folders = SharedMediaFolders.Use(configuration.EditorConfig.CreateSharedMediaFolders());
                Scene saved = CoreSerializer.RestoreFromUri<Scene>(editor.Scene.Uri!);
                Assert.That(
                    saved
                        .Children.SelectMany(element => element.Objects)
                        .OfType<SourceImage>()
                        .Select(source => source.Source.Value!.Uri.LocalPath),
                    Is.EquivalentTo(
                        new[] { Path.Combine(moved, "first.png"), Path.Combine(moved, "second.png"), replacement }
                    )
                );
            }
            finally
            {
                window.Close();
            }
        }
        finally
        {
            configuration.EditorConfig.SharedMediaFolders.Remove("footage");
            await TestReset.ResetShellAsync();
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [AvaloniaTest]
    public async Task Missing_media_tab_row_clones_an_absent_shared_folder_from_its_remote()
    {
        await using RealGitScope git = await RealGitScope.StartAsync(
            autoCommitOnSave: false,
            autoCommitOnClose: false,
            useLfsWhenAvailable: false
        );
        string work = Directory.CreateTempSubdirectory("beutl-shared-row-clone-").FullName;
        try
        {
            string origin = await CreateBareRepositoryAsync(git.GitPath, Path.Combine(work, "origin.git"));
            SharedMediaFolderCloneFixture fixture = await PrepareAsync(
                git.GitPath,
                work,
                "SharedRowClone",
                [("logo.png", Png)],
                (scene, editor, footage) =>
                {
                    using (editor.HistoryManager.SuppressRecording())
                        AddImageElement(scene, Path.Combine(footage, "logo.png"));
                },
                gitOrigin: origin,
                listedRemote: origin
            );
            using var viewModel = new MissingMediaViewModel(fixture.Editor);
            MissingMediaFolderRowViewModel folder = viewModel.FolderRows.Single();
            Assert.Multiple(() =>
            {
                Assert.That(folder.Name, Is.EqualTo("footage"));
                Assert.That(folder.Remote, Is.EqualTo(origin));
                Assert.That(folder.CanClone, Is.True);
            });
            IReadOnlyList<string> destinations = viewModel.GetDownloadDestinations("footage");
            string destination = destinations[0];
            Assert.That(destination, Is.EqualTo(Path.TrimEndingDirectorySeparator(fixture.Footage)));

            var view = new MissingMediaView { DataContext = viewModel };
            var window = new Window
            {
                Content = view,
                Width = 360,
                Height = 600,
            };
            try
            {
                window.Show();
                HeadlessTestHelpers.Render(3);
                Border rowView = view.GetVisualDescendants()
                    .OfType<Border>()
                    .Single(border => border.Name == "MissingMediaFolderRow");
                DropDownButton cloneFolder = rowView
                    .GetVisualDescendants()
                    .OfType<DropDownButton>()
                    .Single(button => button.Name == "CloneFolderButton");
                Button chooseFolder = rowView
                    .GetVisualDescendants()
                    .OfType<Button>()
                    .Single(button => button.Name == "ChooseFolderButton");
                Assert.Multiple(() =>
                {
                    Assert.That(cloneFolder.IsEffectivelyVisible, Is.True);
                    Assert.That(chooseFolder.IsEffectivelyVisible, Is.True);
                    Assert.That(cloneFolder.Bounds.Height, Is.GreaterThan(0));
                    Assert.That(chooseFolder.Bounds.Height, Is.GreaterThan(0));
                    Assert.That(
                        cloneFolder.Bounds.Height,
                        Is.EqualTo(chooseFolder.Bounds.Height),
                        $"CloneFolderButton={cloneFolder.Bounds.Height:0.##}, ChooseFolderButton={chooseFolder.Bounds.Height:0.##}"
                    );
                });
                var menu = (FAMenuFlyout)cloneFolder.Flyout!;
                menu.ShowAt(cloneFolder);
                HeadlessTestHelpers.Render(3);
                FAMenuFlyoutItem header = menu.Items.OfType<FAMenuFlyoutItem>().First();
                FAMenuFlyoutItem[] destinationItems = menu
                    .Items.OfType<FAMenuFlyoutItem>()
                    .Where(item => item.Tag is string)
                    .ToArray();
                Assert.Multiple(() =>
                {
                    Assert.That(cloneFolder.IsEffectivelyVisible, Is.True);
                    Assert.That(cloneFolder.DataContext, Is.SameAs(folder));
                    Assert.That(
                        cloneFolder
                            .GetVisualDescendants()
                            .OfType<TextBlock>()
                            .Any(text => text.Text == MissingMediaStrings.CloneFolder),
                        Is.True
                    );
                    Assert.That(chooseFolder.IsEffectivelyVisible, Is.True);
                    Assert.That(header.Text, Is.EqualTo(Strings.SharedMediaFolder_DownloadTo));
                    Assert.That(header.IsEnabled, Is.False);
                    Assert.That(destinationItems.Select(item => item.Tag), Is.EqualTo(destinations));
                    Assert.That(
                        destinationItems.Select(item => item.Text),
                        Is.EqualTo(SharedMediaDownloadMenu.FormatDestinations(destinations))
                    );
                    Assert.That(
                        menu.Items.OfType<FAMenuFlyoutItem>().Last().Text,
                        Is.EqualTo(Strings.SharedMediaFolder_DownloadElsewhere)
                    );
                });

                FAMenuFlyoutItem chosen = destinationItems.Single(item => Equals(item.Tag, destination));
                chosen.RaiseEvent(new RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
                await HeadlessTestHelpers.WaitUntilAsync(
                    () =>
                        Directory.Exists(destination)
                        && File.Exists(Path.Combine(destination, "logo.png"))
                        && viewModel.FolderRows.Count == 0
                        && !viewModel.IsBusy.Value,
                    TimeSpan.FromSeconds(30),
                    "The row did not clone the folder."
                );
                HeadlessTestHelpers.Settle();
                IReadOnlyList<MissingMedia> missing = await ((IMediaRepairHost)fixture.Editor).FindMissingMediaAsync(
                    CancellationToken.None
                );
                Assert.Multiple(() =>
                {
                    Assert.That(File.ReadAllBytes(Path.Combine(destination, "logo.png")), Is.EqualTo(Png));
                    Assert.That(viewModel.Error.Value, Is.Null);
                    Assert.That(viewModel.Rows, Is.Empty);
                    Assert.That(viewModel.FolderRows, Is.Empty);
                    Assert.That(missing, Is.Empty);
                    Assert.That(Service.Current.GetRemote("footage"), Is.EqualTo(origin));
                    Assert.That(
                        TestShell.Configuration.EditorConfig.SharedMediaFolders["footage"],
                        Is.EqualTo(destination)
                    );
                });
                menu.Hide();
            }
            finally
            {
                window.Close();
            }
        }
        finally
        {
            await CleanupAsync(work);
        }
    }
}

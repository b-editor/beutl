using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Beutl.AgentHost;
using Beutl.Audio;
using Beutl.Audio.Effects;
using Beutl.Configuration;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Components.TimelineTab.Views;
using Beutl.Editor.Components.TranscriptTab;
using Beutl.Editor.Components.TranscriptTab.ViewModels;
using Beutl.Editor.Components.TranscriptTab.Views;
using Beutl.Editor.Services;
using Beutl.Editor.Services.Captions;
using Beutl.Editor.VersionControl;
using Beutl.Engine.Expressions;
using Beutl.Extensibility;
using Beutl.Graphics.Shapes;
using Beutl.Language;
using Beutl.Matting;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.RuntimeComponents;
using Beutl.Serialization;
using Beutl.Speech;
using Beutl.Speech.Editing;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using FluentAvalonia.UI.Controls;
using ModelContextProtocol.Client;
using TextBlock = Beutl.Graphics.Shapes.TextBlock;

namespace Beutl.HeadlessUITests;

// Words with known times in place of the models, which are too large for a test.
[TestFixture]
public class TranscriptTabTests
{
    private static readonly SpeechWord[] s_words =
    [
        new("えーと、", 0.5, 1, IsFiller: true), new("今日は", 1, 2), new("晴れです。", 2, 3), new("あの、", 5, 5.5, IsFiller: true),
        new("明日も", 5.5, 6.5), new("晴れです。", 6.5, 8),
    ];

    // The language that is chosen is there for the next tab, and so for the next test.
    [SetUp]
    [TearDown]
    public void ForgetTheLanguage() => Preferences.Default.Set(TranscriptTabViewModel.LanguageKey, "");

    [AvaloniaTest]
    public async Task DeletingFillers_CutsPictureAndSound_AndStrikesTheWords()
    {
        await using Host host = await Host.OpenAsync();

        host.Click(host.Find<Control>("FillersButton"));
        Assert.That(host.Selected, Is.EqualTo("えーと、あの、"));
        host.Window.KeyPressQwerty(PhysicalKey.Delete, RawInputModifiers.None);
        HeadlessTestHelpers.Render(3);

        Assert.That(host.CutWords, Is.EqualTo("えーと、あの、"));
        Assert.That(host.Sounds.Select(static element => element.Range), Is.EqualTo(host.Pictures.Select(static element => element.Range)));
        Assert.That(host.Sounds.Sum(static element => element.Length.Value.ToSeconds()), Is.EqualTo(9).Within(0.05));
        Assert.That(host.Title.Start.Value.ToSeconds(), Is.EqualTo(7).Within(0.05), "what comes later moves up on every layer");
        HeadlessCapture.SaveIfRequested(host.View, nameof(TranscriptTabTests), "fillers-deleted");

        host.Editor.HistoryManager.Undo();
        HeadlessTestHelpers.Render(3);
        Assert.That(host.CutWords, Is.Empty);
        Assert.That(host.Sounds, Has.Length.EqualTo(1));
    }

    [AvaloniaTest]
    public async Task DraggingAndDelete_CutWords_AndOneOfThemComesBack()
    {
        await using Host host = await Host.OpenAsync();

        host.Window.MouseDown(host.PointAt("今日は"), MouseButton.Left);
        host.Window.MouseMove(host.PointAt("晴れです。"), RawInputModifiers.LeftMouseButton);
        host.Window.MouseUp(host.PointAt("晴れです。"), MouseButton.Left);
        Assert.That(host.Selected, Is.EqualTo("今日は晴れです。"));
        host.Window.KeyPressQwerty(PhysicalKey.Delete, RawInputModifiers.None);
        HeadlessTestHelpers.Render(3);
        Assert.That(host.CutWords, Is.EqualTo("今日は晴れです。"));

        // The list has put the new text into the views that it had.
        host.Click(host.PointAt("今日は"));
        host.Click(host.Find<Button>("MainButton"));

        Assert.That(host.CutWords, Is.EqualTo("晴れです。"));
        Assert.That(host.Sounds.Sum(static element => element.Length.Value.ToSeconds()), Is.EqualTo(9).Within(0.05));
    }

    [AvaloniaTest]
    [TestCase("最初", 1)]
    [TestCase("最後", 0)]
    public async Task WordAtAnEdge_StaysInTheText_AndComesBack(string word, double offset)
    {
        await using Host host = await Host.OpenAsync([new("最初", 0, 1), new("途中", 1, 9), new("最後", 9, 10)]);

        host.Click(host.PointAt(word));
        host.Window.KeyPressQwerty(PhysicalKey.Delete, RawInputModifiers.None);
        HeadlessTestHelpers.Render(3);

        Assert.That(host.Text, Is.EqualTo("最初途中最後"));
        Assert.That(host.CutWords, Is.EqualTo(word));
        Assert.That(host.Sounds.Single().Length.Value.ToSeconds(), Is.EqualTo(9).Within(0.01));
        Assert.That(GetOffset(), Is.EqualTo(offset).Within(0.01));

        host.Click(host.PointAt(word));
        host.Click(host.Find<Button>("MainButton"));

        Assert.That(host.CutWords, Is.Empty);
        Assert.That(host.Sounds.Single().Range, Is.EqualTo(new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(10))));
        Assert.That(host.Pictures.Single().Range, Is.EqualTo(host.Sounds.Single().Range));
        Assert.That(GetOffset(), Is.Zero);

        double GetOffset() => host.Sounds.Single().Objects.OfType<SourceSound>().Single().OffsetPosition.Value.ToSeconds();
    }

    [AvaloniaTest]
    public async Task RestoringAWord_LeavesItCut_InTheOtherPlaceOfTheRecording()
    {
        await using Host host = await Host.OpenAsync([new("最初", 0, 1), new("途中", 1, 9), new("最後", 9, 10)]);
        host.AddSound(host.Sounds[0].Objects.OfType<SourceSound>().Single().Source.Value!);
        HeadlessTestHelpers.Render(3);
        host.Model.Select(host.Model.Timeline.Items.Where(static item => item.Text == "最初"));
        host.Model.CutSelection();
        Assert.That(host.CutWords, Is.EqualTo("最初最初"));

        host.Model.Select([host.Model.Timeline.Items.First(static item => item.IsCut)]);
        host.Model.RestoreSelection();

        Assert.That(host.CutWords, Is.EqualTo("最初"));
        Assert.That(host.Sounds[0].Length.Value.ToSeconds(), Is.EqualTo(10).Within(0.01));
    }

    [AvaloniaTest]
    public async Task CutsOfAnAgent_ShowInTheTab_AndAreOneStepToUndo()
    {
        await using Host host = await Host.OpenAsync();
        await using AgentHostEndpoint endpoint = AgentHostTestHelpers.CreateHost(TestShell.Editor, host.Home, "transcript-test");
        await endpoint.StartAsync();
        await using McpClient client = await AgentHostTestHelpers.ConnectAsync(endpoint);
        var scene = new Dictionary<string, object?> { ["sceneId"] = host.Editor.Scene.Id.Value };
        JsonObject read = AgentHostTestHelpers.Success(await client.CallToolAsync("read_transcript", scene));
        string name = read["recordings"]![0]!["id"]!.GetValue<string>();

        AgentHostTestHelpers.Success(await client.CallToolAsync(
            "cut_transcript_words", new Dictionary<string, object?>(scene) { ["words"] = new[] { $"{name}:1" }, ["fillers"] = true }));

        await HeadlessTestHelpers.WaitUntilAsync(() => host.CutWords.Length > 0);
        Assert.That(host.CutWords, Is.EqualTo("えーと、今日はあの、"));
        Assert.That(host.Sounds.Select(static element => element.Range), Is.EqualTo(host.Pictures.Select(static element => element.Range)));

        host.Editor.HistoryManager.Undo();
        await HeadlessTestHelpers.WaitUntilAsync(() => host.CutWords.Length == 0);
        Assert.That(host.Sounds, Has.Length.EqualTo(1));
    }

    [AvaloniaTest]
    public async Task AnEarlierVersionOfTheProject_HasItsWords()
    {
        await using RealGitScope git = await RealGitScope.StartAsync(autoCommitOnSave: true, autoCommitOnClose: false, useLfsWhenAvailable: false);
        await using Host host = await Host.OpenAsync();
        foreach (Element element in host.Editor.Scene.Children)
            element.Uri = UriHelper.CreateFromPath(Path.Combine(TestShell.ProjectRoot(host.Editor), $"{element.Id.Value:N}.belm"));
        Assert.That(await GitTestSupport.InitializeCurrentProjectAsync(
            TestShell.Project.CurrentProject.Value!, static _ => Task.FromResult<GitIdentity?>(new GitIdentity("Test", "test@example.invalid"))), Is.True);
        string first = (await TestShell.VersionControl.CurrentService!.GetHistoryAsync(0, 1, CancellationToken.None)).Single().Sha;
        string heard = host.Text;
        host.Change(static known => known.Replace([known.Words[0]], [known.Words[0] with { Text = "ところで、" }]));
        await TestShell.MainViewModel.MenuBar.SaveAll.ExecuteAsync();
        await HeadlessTestHelpers.WaitUntilAsync(() => host.Text != heard);
        host.Model.Dispose();

        TestShell.VersionControl.ConfirmRestoreAsync = static _ => Task.FromResult(true);
        Assert.That(await TestShell.VersionControl.RestoreAsync(first), Is.True);

        TestShell.Editor.ActivateTabItem(TestShell.Project.CurrentProject.Value!.Items.OfType<Scene>().Single());
        HeadlessTestHelpers.Settle();
        host.View.DataContext = new TranscriptTabViewModel((EditViewModel)TestShell.Editor.SelectedTabItem.Value!.Context.Value);
        await HeadlessTestHelpers.WaitUntilAsync(() => host.Text == heard);
    }

    [AvaloniaTest]
    public async Task ShiftAndArrows_MoveTheEndOfTheSelection()
    {
        await using Host host = await Host.OpenAsync();
        host.Click(host.PointAt("今日は"));

        host.Window.KeyPressQwerty(PhysicalKey.ArrowRight, RawInputModifiers.Shift);
        host.Window.KeyPressQwerty(PhysicalKey.ArrowRight, RawInputModifiers.Shift);
        Assert.That(host.Model.Selection, Has.Count.EqualTo(3));
        host.Window.KeyPressQwerty(PhysicalKey.ArrowLeft, RawInputModifiers.Shift);

        Assert.That(host.Selected, Is.EqualTo("今日は晴れです。"));
    }

    [AvaloniaTest]
    public async Task Search_KeepsTheFocus_AndItsWordInANewView()
    {
        await using Host host = await Host.OpenAsync();
        Point word = host.PointAt("明日も");
        host.Click(word);
        host.Click(word);
        host.Window.KeyTextInput("あさっても");
        TextBox search = host.Find<TextBox>("SearchBox");
        host.Click(search);
        Assert.That(host.Text, Does.Contain("あさっても"), "leaving the box keeps the correction");
        Assert.That(search.IsFocused, Is.True);
        host.Window.KeyTextInput("晴れ");
        HeadlessTestHelpers.Render(3);

        var view = new TranscriptTabView { DataContext = host.Model };
        host.Window.Content = view;
        HeadlessTestHelpers.Render(3);

        Assert.That(view.FindControl<TextBox>("SearchBox")!.Text, Is.EqualTo("晴れ"));
    }

    [AvaloniaTest]
    public async Task WhatIsKnown_IsNotHeardAgain_WithWhatIsMissingAroundIt()
    {
        await using Host host = await Host.OpenAsync();
        Transcript known = Transcript.Empty.With(new SpeechRange(4, 6), [new("直した", 4.5, 5)]);

        SpeechTimeline timeline = SpeechTimeline.Create(host.Editor.Scene, _ => known);

        Assert.That(timeline.Missing.Select(static request => request.Range), Is.EqualTo(new[] { new SpeechRange(0, 4), new SpeechRange(6, 10) }));
    }

    [AvaloniaTest]
    public async Task Correcting_AWordThatWasScrolledAway_BringsItBack()
    {
        await using Host host = await Host.OpenAsync([.. Enumerable.Range(0, 900).Select(static i => new SpeechWord($"言葉{i}。", i * 0.01, (i + 1) * 0.01))]);
        host.Click(host.PointAt("言葉0。"));
        ScrollViewer scroll = host.Find<ScrollViewer>("Scroll");
        scroll.Offset = scroll.Offset.WithY(scroll.Extent.Height);
        HeadlessTestHelpers.Render(3);

        host.Click(host.Find<Button>("CorrectButton"));

        Assert.That(host.Find<TextBox>("CorrectionBox").IsEffectivelyVisible, Is.True);
        Assert.That(host.Find<TextBox>("CorrectionBox").Text, Is.EqualTo("言葉0。"));
        Assert.That(scroll.Offset.Y, Is.LessThan(50));
    }

    // A Time Stretch effect plays the words sooner or later than the speed of the sound says (#6851).
    [AvaloniaTest]
    public async Task Words_AreWhereTheyAreHeard_ThroughATimeStretch()
    {
        await using Host host = await Host.OpenAsync();
        SourceSound sound = host.Sounds[0].Objects.OfType<SourceSound>().Single();
        double before = StartOf("今日は");
        Assert.That(before, Is.GreaterThan(0.1));
        var stretch = new TimeStretchEffect { Speed = { Value = 200 } };

        host.Editor.HistoryManager.ExecuteInTransaction(() => sound.Effect.Value = new AudioEffectGroup { Children = { stretch, new TimeStretchEffect { Speed = { Value = 125 } } } }, "Stretch");
        HeadlessTestHelpers.Render(3);

        Assert.That(StartOf("今日は"), Is.EqualTo(before / 2.5).Within(0.001));

        stretch.Speed.Expression = new StringExpression<float>("200f");
        Assert.That(SpeechTimeline.FindClip(host.Sounds[0], isLocked: false), Is.Null, "Nobody can tell where the words are then.");

        double StartOf(string word) => host.Model.Timeline.Items.Single(item => item.Text == word).SceneStart;
    }

    [AvaloniaTest]
    public async Task Words_AreWhereTheyAreHeard_InEveryPlaceOfTheRecording()
    {
        await using Host host = await Host.OpenAsync();
        SourceSound first = host.Sounds[0].Objects.OfType<SourceSound>().Single();
        // The recording starts two seconds into this element, which plays it a second time.
        Element second = host.AddSound(first.Source.Value!, offset: -2);
        HeadlessTestHelpers.Render(3);

        TranscriptItem[] twice = [.. host.Model.Timeline.Items.Where(static item => item.Text == "今日は")];
        Assert.That(twice.Select(static item => item.SceneStart), Is.EqualTo(new[] { 1, second.Start.Value.ToSeconds() + 3 }).Within(0.001));

        host.Click(host.PointAt("今日は"));
        host.Editor.HistoryManager.ExecuteInTransaction(() => second.Length.Value -= MediaTime.FromSeconds(1), "Something else");
        HeadlessTestHelpers.Render(3);
        TranscriptItem selected = host.Model.Selection.Single();
        Assert.That(selected.Clip.Element, Is.SameAs(host.Sounds[0]), "the same word of the other element is not selected");
    }

    // As much as the tab that splits at silences.
    [AvaloniaTest]
    [TestCase(150)]
    [TestCase(400)]
    public async Task DeletingASilence_LeavesABreath(int milliseconds)
    {
        IProperty<int> padding = TestShell.Configuration.EditorConfig.SilencePaddingMilliseconds;
        try
        {
            await using Host host = await Host.OpenAsync();
            padding.Value = milliseconds;
            HeadlessTestHelpers.Render(3);
            Assert.That(ToolTip.GetTip(host.Find<Control>("SilencesButton")), Is.EqualTo(string.Format(Strings.Transcript_Silences_Tip, (milliseconds / 500d).ToString("0.#"))));

            host.Click(host.Find<Control>("SilencesButton"));
            host.Click(host.Find<Button>("MainButton"));

            // The two seconds between the sentences and the two at the end.
            Assert.That(host.Sounds.Sum(static element => element.Length.Value.ToSeconds()), Is.EqualTo(10 - 2 * (2 - milliseconds / 500d)).Within(0.1));
        }
        finally
        {
            padding.Value = EditorConfig.DefaultSilencePaddingMilliseconds;
        }
    }

    [AvaloniaTest]
    public async Task AWordBesideASilence_IsCutWhole_WhenMoreThanTheSilenceIsToBeLeft()
    {
        IProperty<int> padding = TestShell.Configuration.EditorConfig.SilencePaddingMilliseconds;
        try
        {
            await using Host host = await Host.OpenAsync();
            padding.Value = 3000;
            TranscriptItem silence = host.Model.Timeline.Items.First(static item => item.IsSilence);
            TranscriptItem word = host.Model.Timeline.FindNext(silence)!;
            host.Model.Select([silence, word]);

            Assert.That(host.Model.SelectedSeconds, Is.GreaterThanOrEqualTo(word.MediaEnd - word.MediaStart).Within(0.001));
        }
        finally
        {
            padding.Value = EditorConfig.DefaultSilencePaddingMilliseconds;
        }
    }

    // Each of the two silences lost less than what makes a silence of the usual breath.
    [AvaloniaTest]
    public async Task ADeletedSilence_StaysInTheText_WhenLessIsToBeLeft()
    {
        IProperty<int> padding = TestShell.Configuration.EditorConfig.SilencePaddingMilliseconds;
        try
        {
            await using Host host = await Host.OpenAsync();
            padding.Value = 850;
            host.Model.ToggleGroup(TranscriptGroup.Silences);
            host.Model.CutSelection();
            padding.Value = EditorConfig.DefaultSilencePaddingMilliseconds;
            HeadlessTestHelpers.Render(3);

            Assert.That(host.Model.Timeline.Items.Count(static item => item is { IsSilence: true, IsCut: true }), Is.EqualTo(2));
        }
        finally
        {
            padding.Value = EditorConfig.DefaultSilencePaddingMilliseconds;
        }
    }

    [AvaloniaTest]
    public async Task DoubleClick_CorrectsAWord_WhichCanBeUndone()
    {
        await using Host host = await Host.OpenAsync();

        Point word = host.PointAt("明日も");
        host.Click(word);
        host.Click(word);
        Assert.That(host.Find<TextBox>("CorrectionBox").IsEffectivelyVisible, Is.True);
        host.Window.KeyTextInput("あさっても");
        host.Window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        HeadlessTestHelpers.Render(3);

        Assert.That(host.Text, Does.Contain("あさっても晴れです。"));
        Assert.That(host.Sounds, Has.Length.EqualTo(1), "picture and sound stay as they are");

        host.Editor.HistoryManager.Undo();
        HeadlessTestHelpers.Render(3);
        Assert.That(host.Text, Does.Contain("明日も晴れです。"));
    }

    [AvaloniaTest]
    public async Task HiddenWords_ComeBackIntoTheText()
    {
        await using Host host = await Host.OpenAsync();
        host.Model.ToggleGroup(TranscriptGroup.Fillers);
        host.Model.CutSelection();

        host.Model.SetShowsCutWords(false);
        HeadlessTestHelpers.Render(3);
        Assert.That(host.Text, Does.Contain("今日は").And.Not.Contain("えーと"));
        host.Model.SetShowsCutWords(true);
        HeadlessTestHelpers.Render(3);
        Assert.That(host.Text, Does.Contain("えーと、今日は"));
    }

    [AvaloniaTest]
    public async Task Subtitles_FollowTheWords_ThroughCutsAndUndo()
    {
        await using Host host = await Host.OpenAsync();
        host.AddSubtitles();
        Assert.That(host.Subtitles, Is.EqualTo(new[] { ("えーと、今日は晴れです", 0.5, 3.2), ("あの、明日も晴れです", 5, 8.2) }));

        host.Model.ToggleGroup(TranscriptGroup.Fillers);
        host.Model.CutSelection();

        // Each begins with the word that is its first one now, and the second one has moved up with its words.
        Assert.That(host.Subtitles, Is.EqualTo(new[] { ("今日は晴れです", 0.5, 2.7), ("明日も晴れです", 4.5, 7.2) }));
        Assert.That(host.Model.CanAddSubtitles, Is.False);
        Assert.That(host.SubtitleElements[0].Name.Value, Is.EqualTo("今日は晴れです"), "the timeline shows the words");

        host.Editor.HistoryManager.Undo();
        Assert.That(host.Subtitles, Is.EqualTo(new[] { ("えーと、今日は晴れです", 0.5, 3.2), ("あの、明日も晴れです", 5, 8.2) }));
        host.Editor.HistoryManager.Undo();
        HeadlessTestHelpers.Render(3);
        Assert.That(host.Subtitles, Is.Empty);
        Assert.That(host.Model.CanAddSubtitles, Is.True);
    }

    [AvaloniaTest]
    [SetUICulture("en-US")]
    public async Task ChoosingATemplate_AddsSubtitles_AndThenChangesTheirLook()
    {
        await using Host host = await Host.OpenAsync();
        Button button = host.Find<Button>("MainButton");
        Assert.That(button.Content, Is.EqualTo(Strings.Transcript_AddSubtitles));

        host.Click(button);
        HeadlessTestHelpers.Click(FindTemplate());
        await HeadlessTestHelpers.WaitUntilAsync(() => host.Model.HasSubtitles);
        Element[] added = host.SubtitleElements;
        Assert.That(added, Has.Length.EqualTo(2));
        Assert.That(button.Content, Is.EqualTo(Strings.Transcript_SubtitleTemplate));

        host.Click(button);
        Assert.That(FindTemplate().IsSelected, Is.True, "the current one has a mark");
        HeadlessTestHelpers.Click(FindTemplate());
        await HeadlessTestHelpers.WaitUntilAsync(() => !host.SubtitleElements.Contains(added[0]));
        Assert.That(host.SubtitleElements, Has.Length.EqualTo(2));

        ListBoxItem FindTemplate() => host.Window.GetVisualDescendants().OfType<LibraryItemPickerFlyoutPresenter>().Single()
            .GetVisualDescendants().OfType<ListBoxItem>().Single(
                static item => item.DataContext is PinnableLibraryItem { DisplayName: var name } && name == Strings.Subtitle_DefaultTemplate);
    }

    [AvaloniaTest]
    public async Task Subtitle_WithoutWords_IsGone_AndComesBackWithThem()
    {
        await using Host host = await Host.OpenAsync();
        host.AddSubtitles();

        host.Model.Select(host.Model.Timeline.Items.Where(static item => item.Word is { Start: < 3 }));
        host.Model.CutSelection();
        Assert.That(host.Subtitles.Select(static line => line.Text), Is.EqualTo(new[] { "あの、明日も晴れです" }));
        Assert.That(host.Model.CanAddSubtitles, Is.False);

        host.Model.Select(host.Model.Timeline.Items.Where(static item => item is { IsCut: true, Word.Start: >= 1 }));
        host.Model.RestoreSelection();

        Assert.That(host.Subtitles.Select(static line => line.Text), Is.EqualTo(new[] { "今日は晴れです", "あの、明日も晴れです" }));
        Assert.That(host.Subtitles[0].End, Is.LessThan(host.Subtitles[1].Start));
    }

    [AvaloniaTest]
    public async Task Subtitle_EditedByHand_KeepsItsText_AndOneThatWasOnlyMovedFollows()
    {
        await using Host host = await Host.OpenAsync();
        host.AddSubtitles();
        TextBlock[] texts = [.. host.SubtitleElements.Select(static element => (TextBlock)element.Objects[0])];
        texts[0].Text.Value = "天気の話";
        texts[1].Fill.Value = Brushes.Red;
        host.Editor.HistoryManager.Commit("By hand");

        host.Model.Select(host.Model.Timeline.Items.Where(static item => item.Text is "今日は" or "明日も"));
        host.Model.CutSelection();
        Assert.That(host.Subtitles.Select(static line => line.Text), Is.EqualTo(new[] { "天気の話", "あの、晴れです" }));

        host.Model.Select([host.Model.Timeline.Items.Last(static item => item is { IsCut: false, IsSilence: false })]);
        host.Model.CorrectSelection("雨です。");
        Assert.That(host.Subtitles.Select(static line => line.Text), Is.EqualTo(new[] { "天気の話", "あの、雨です" }));
        Assert.That(((SolidColorBrush)((TextBlock)host.SubtitleElements[1].Objects[0]).Fill.Value!).Color.Value, Is.EqualTo(Colors.Red));
    }

    [AvaloniaTest]
    public async Task RestoringASilence_InASubtitle_ShowsItUntilItsLastWord()
    {
        await using Host host = await Host.OpenAsync([new("一つ、", 0, 1), new("二つ。", 3, 4)]);
        host.Model.ToggleGroup(TranscriptGroup.Silences);
        host.Model.CutSelection();
        host.AddSubtitles();
        Assert.That(host.Subtitles, Is.EqualTo(new[] { ("一つ、二つ", 0, 2.5) }));

        host.Model.Select([host.Model.Timeline.Items.First(static item => item.IsCut)]);
        host.Model.RestoreSelection();

        Assert.That(host.Subtitles, Is.EqualTo(new[] { ("一つ、二つ", 0, 4.2) }));
    }

    [AvaloniaTest]
    public async Task CorrectingTheWordsOfTwoSubtitles_LeavesThemInTheFirstOne()
    {
        await using Host host = await Host.OpenAsync([new("一。", 0, 1), new("二。", 1.4, 2.4), new("三。", 2.4, 3)]);
        host.AddSubtitles();
        (string, double, double)[] before = host.Subtitles;
        Assert.That(before, Has.Length.EqualTo(3));
        var elsewhere = Guid.NewGuid();
        host.Change(transcript => transcript with
        {
            Subtitles = [.. transcript.Subtitles, .. transcript.Subtitles.Select(line => line with { Scene = elsewhere, Elements = [Guid.NewGuid()] })],
        });
        SpeechSubtitle[] others = [.. host.Known.Subtitles.Where(line => line.Scene == elsewhere)];

        host.Model.Select(host.Model.Timeline.Items.Where(static item => item.Text is "一。" or "二。"));
        host.Model.CorrectSelection("一と二。");

        Assert.That(host.Subtitles, Is.EqualTo(new[] { ("一と二", 0, 2.4), ("三", 2.4, 3.2) }));
        host.Editor.HistoryManager.Undo();
        Assert.That(host.Subtitles, Is.EqualTo(before));
        Assert.That(host.Known.Subtitles.Where(line => line.Scene == elsewhere), Is.EqualTo(others));
    }

    [AvaloniaTest]
    public async Task CuttingAllThatIsSaid_LeavesNoSubtitle()
    {
        await using Host host = await Host.OpenAsync([new("全部", 0, 10)]);
        host.AddSubtitles();
        Assert.That(host.Subtitles, Has.Length.EqualTo(1));

        host.Model.Select(host.Model.Timeline.Items);
        host.Model.CutSelection();

        Assert.That(host.Sounds, Is.Empty);
        Assert.That(host.Subtitles, Is.Empty);
    }

    [AvaloniaTest]
    public async Task Undo_LeavesTheSubtitlesOfAnotherScene()
    {
        await using Host host = await Host.OpenAsync();
        host.AddSubtitles();
        var other = new SpeechSubtitle(Guid.NewGuid(), [Guid.NewGuid()], 0.5, 3, "ほかのシーン", 2, 0, "");
        host.Change(transcript => transcript with { Subtitles = [.. transcript.Subtitles, other] });

        host.Editor.HistoryManager.Undo();

        Assert.That(host.Known.Subtitles, Is.EqualTo(new[] { other }));
    }

    [AvaloniaTest]
    public async Task LockedSubtitle_StaysAsItIs()
    {
        await using Host host = await Host.OpenAsync();
        host.AddSubtitles();
        Element locked = host.SubtitleElements[0];
        locked.IsLocked.Value = true;
        host.Editor.HistoryManager.Commit("Lock");
        HeadlessTestHelpers.Render(3);

        host.Model.ToggleGroup(TranscriptGroup.Fillers);
        host.Model.CutSelection();
        host.Model.SetSubtitles(host.Model.GetTemplates()[0]);
        HeadlessTestHelpers.Render(3);

        Assert.That(host.SubtitleElements[0], Is.SameAs(locked));
        Assert.That(host.Subtitles.Select(static line => line.Text), Is.EqualTo(new[] { "えーと、今日は晴れです", "明日も晴れです" }));
    }

    [AvaloniaTest]
    public async Task VoicesAtTheSameTime_HaveTheirOwnSubtitles()
    {
        await using Host host = await Host.OpenAsync([new("一つ", 0, 1), new("二つ", 3, 4), new("三つ", 5, 6), new("四つ", 9, 10)]);
        host.Sounds[0].Length.Value = MediaTime.FromSeconds(5);
        Element other = host.AddSound(host.Sounds[0].Objects.OfType<SourceSound>().Single().Source.Value!, 5);
        other.Start.Value = MediaTime.FromSeconds(2);
        other.Length.Value = MediaTime.FromSeconds(5);
        other.ZIndex.Value = 2;
        host.Editor.HistoryManager.Commit("Beside it");
        HeadlessTestHelpers.Render(3);

        host.AddSubtitles();

        Assert.That(host.Subtitles.Select(static line => (line.Text, line.Start)), Is.EqualTo(new[] { ("一つ", 0.0), ("三つ", 2), ("二つ", 3), ("四つ", 6) }));

        // The other voice goes on over the cut and stays where it is, and so do its subtitles.
        host.Model.Select(host.Model.Timeline.Items.Where(static item => item.Text == "二つ"));
        host.Model.CutSelection();
        Assert.That(host.Subtitles.Select(static line => (line.Text, line.Start)), Is.EqualTo(new[] { ("一つ", 0.0), ("三つ", 2), ("四つ", 6) }));
    }

    [AvaloniaTest]
    public async Task AnotherTemplate_ReplacesAllButTheEditedOnes_AndItsPartsFollowTogether()
    {
        await using Host host = await Host.OpenAsync();
        host.AddSubtitles();
        Element edited = host.SubtitleElements[0];
        ((TextBlock)edited.Objects[0]).Text.Value = "天気の話";
        host.Editor.HistoryManager.Commit("By hand");
        HeadlessTestHelpers.Render(3);
        Element replaced = host.SubtitleElements[1];

        host.Model.SetSubtitles(new CaptionTemplate(
            new CaptionTemplateDescriptor(new CaptionTemplateId("band"), CaptionTemplateProviders.User, "Band"), new BandFactory(), PreserveCaptionPlacementPolicy.Instance));
        HeadlessTestHelpers.Render(3);

        Assert.That(host.SubtitleElements[0], Is.SameAs(edited));
        Assert.That(host.Editor.Scene.Children, Has.None.SameAs(replaced));
        Element text = host.SubtitleElements[1];
        Element band = host.Editor.Scene.Children.Single(static element => element.Name.Value == "Band");
        Assert.That(band.Range, Is.EqualTo(text.Range));
        Assert.That(host.Subtitles[1], Is.EqualTo(("あの、明日も晴れです", 5, 8.2)));

        host.Model.Select(host.Model.Timeline.Items.Where(static item => item.Text == "あの、"));
        host.Model.CutSelection();

        Assert.That(host.Subtitles[1].Text, Is.EqualTo("明日も晴れです"));
        Assert.That(band.Range, Is.EqualTo(text.Range), "the band behind the words is as long as they are");
    }

    // A text on a band, which are two elements.
    private sealed class BandFactory : ICaptionElementFactory
    {
        public IReadOnlyList<ElementDescription> CreateElements(CaptionCue cue, CaptionElementContext context) =>
        [
            context.CreateDescription(cue, static () => new RectShape(), name: "Band"),
            context.CreateDescription(cue, () => new TextBlock { Text = { Value = cue.Text } }, layerOffset: 1),
        ];
    }

    [AvaloniaTest]
    public async Task LongSentence_IsDividedAfterACommaIntoPartsOfOneLength()
    {
        SpeechWord[] words =
        [
            .. "お湯は|三回に|分けて|注ぎますが、|最初は|少しだけ|注いで、|三十秒|待ってから|残りを|ゆっくり|回しながら|注いでください。".Split('|')
                .Select(static (word, i) => new SpeechWord(word, i * 0.7, (i + 1) * 0.7)),
        ];
        await using Host host = await Host.OpenAsync(words);

        host.AddSubtitles();

        Assert.That(host.Subtitles.Select(static line => line.Text), Is.EqualTo(new[] { "お湯は三回に分けて注ぎますが、最初は少しだけ注いで", "三十秒待ってから残りをゆっくり回しながら注いでください" }));
        Assert.That(host.Subtitles[0].End, Is.EqualTo(host.Subtitles[1].Start).Within(0.001));
    }

    [AvaloniaTest]
    public async Task Layers_LeaveOutTheMusic()
    {
        await using Host host = await Host.OpenAsync();
        Element music = host.AddSound(host.Sounds[0].Objects.OfType<SourceSound>().Single().Source.Value!);
        music.ZIndex.Value = 2;
        host.Editor.HistoryManager.Commit("Music");
        HeadlessTestHelpers.Render(3);
        Assert.That(host.Model.SoundLayers, Is.EqualTo(new[] { 1, 2 }));
        Assert.That(host.Model.Timeline.Clips, Has.Count.EqualTo(2));

        host.Model.ToggleLayer(2);
        host.AddSubtitles();

        Assert.That(host.Model.Timeline.Clips.Single().Element, Is.SameAs(host.Sounds[0]));
        Assert.That(host.Subtitles, Has.Length.EqualTo(2));
        host.Model.ToggleLayer(1);
        Assert.That(host.Model.Layers, Is.EquivalentTo(new[] { 1 }), "one layer is always wanted");
        var state = new JsonObject();
        host.Model.WriteToJson(state);
        using var other = new TranscriptTabViewModel(host.Editor);
        other.ReadFromJson(state);
        Assert.That(other.Layers, Is.EquivalentTo(new[] { 1 }));
    }

    [AvaloniaTest]
    public async Task SavedText_IsReadFromTheProject_WithoutHoldingUpTheEditor()
    {
        await using Host host = await Host.OpenAsync();
        using TranscriptionService later = host.CreateService();
        using var tab = new TranscriptTabViewModel(host.Editor, later);
        Assert.That(tab.State, Is.EqualTo(TranscriptTabState.Loading));

        await HeadlessTestHelpers.WaitUntilAsync(() => tab.State != TranscriptTabState.Loading);

        Assert.That(tab.State, Is.EqualTo(TranscriptTabState.Text));
        Assert.That(tab.Timeline.Items.Count(static item => !item.IsSilence), Is.EqualTo(s_words.Length));
    }

    [AvaloniaTest]
    public async Task CancelingTheDownload_StopsAllOfIt()
    {
        await using Host host = await Host.OpenAsync();
        // The words of the saved text are all there is, so an element with another file is needed for something to listen to.
        host.AddSoundWithoutText();
        using TranscriptionService service = host.CreateService(static () => new Silent());
        using var tab = new TranscriptTabViewModel(host.Editor, service);
        await HeadlessTestHelpers.WaitUntilAsync(() => tab.State != TranscriptTabState.Loading);

        tab.ChooseLanguage(SpeechLanguages.Japanese);
        Task listening = tab.ListenAsync();
        await HeadlessTestHelpers.WaitUntilAsync(() => tab.IsDownloading && service.GetModelStatus(SpeechLanguages.Japanese).State == SpeechModelState.Downloading);
        tab.StopListening();
        await listening;

        await HeadlessTestHelpers.WaitUntilAsync(() => service.GetModelStatus(SpeechLanguages.Japanese).State == SpeechModelState.Missing);
        await HeadlessTestHelpers.WaitUntilAsync(() => tab.State == TranscriptTabState.Text);
    }

    [AvaloniaTest]
    [SetUICulture("en-US")]
    public async Task FailedDownload_OffersAnotherTry()
    {
        await using Host host = await Host.OpenAsync([]);
        using TranscriptionService service = host.CreateService(static () => new Broken());
        host.Editor.Scene.Children.Remove(host.Sounds[0]);
        host.AddSoundWithoutText();
        using var tab = new TranscriptTabViewModel(host.Editor, service);
        host.Window.Content = new TranscriptTabView { DataContext = tab };
        await HeadlessTestHelpers.WaitUntilAsync(() => tab.State == TranscriptTabState.Empty);

        await tab.ListenAsync();

        await HeadlessTestHelpers.WaitUntilAsync(() => tab.State == TranscriptTabState.Failed);
        HeadlessTestHelpers.Render(3);
        var button = ((TranscriptTabView)host.Window.Content).FindControl<Button>("EmptyButton")!;
        Assert.That(button.IsEffectivelyVisible, Is.True);
        Assert.That(button.Content, Is.EqualTo(ComponentStrings.Retry));

        // Another try listens to something, also when nothing was chosen before.
        host.AddSoundWithoutText();
        host.Editor.Scene.Children[^1].ZIndex.Value = 5;
        host.Editor.HistoryManager.Commit("Another layer");
        await HeadlessTestHelpers.WaitUntilAsync(() => tab.SoundLayers.Count == 2);
        tab.ChooseLayer(null);
        Assert.That(tab.Layers, Is.Null);
    }

    [AvaloniaTest]
    [SetUICulture("en-US")]
    public async Task FirstTranscription_ListensToTheLayersThatArePicked()
    {
        await using Host host = await Host.OpenAsync([]);
        using TranscriptionService service = host.CreateService(static () => new Silent());
        host.Editor.Scene.Children.Remove(host.Sounds[0]);
        foreach ((string name, int layer) in new[] { ("Camera", 1), ("Guest", 2), ("Music", 5) })
        {
            host.AddSoundWithoutText();
            Element added = host.Editor.Scene.Children[^1];
            added.Name.Value = name;
            added.ZIndex.Value = layer;
        }

        host.Editor.Scene.Layers.Add(new TimelineLayer { ZIndex = { Value = 5 }, Name = { Value = "BGM" } });
        using var tab = new TranscriptTabViewModel(host.Editor, service);
        var view = new TranscriptTabView { DataContext = tab };
        host.Window.Content = view;
        await HeadlessTestHelpers.WaitUntilAsync(() => tab.State == TranscriptTabState.Empty);
        HeadlessTestHelpers.Render(3);
        SplitButton button = view.FindControl<SplitButton>("FirstButton")!;
        (string own, string other) = (SpeechLanguages.GetName("en"), SpeechLanguages.GetName("fr"));
        Assert.That(GetTarget(), Is.EqualTo($"To transcribe: All layers ・ {own}"));

        // The language that is chosen closes the list, and is the first one in the next tab too.
        host.Click(GetPart("PART_SecondaryButton"));
        host.Click(GetLogical<Button>("LanguageButton"));
        host.Click(GetLogical<StackPanel>("LanguageList").Children.Single(static row => row.Tag is "fr"));
        Assert.That(GetTarget(), Is.EqualTo($"To transcribe: All layers ・ {other}"));
        Assert.That(button.Flyout!.IsOpen, Is.False);
        using (var next = new TranscriptTabViewModel(host.Editor, service))
            Assert.That(next.Language, Is.EqualTo("fr"));

        host.Click(GetPart("PART_SecondaryButton"));
        host.Click(GetBox("All layers"));
        Assert.That(GetTarget(), Is.EqualTo($"To transcribe: None ・ {other}"));
        Assert.That(GetPart("PART_PrimaryButton").IsEffectivelyEnabled, Is.False);
        host.Click(GetBox("1 · Camera"));
        host.Click(GetBox("5 · BGM"));
        host.Click(GetBox("2 · Guest"));
        Assert.That(GetTarget(), Is.EqualTo($"To transcribe: All layers ・ {other}"));
        host.Click(GetBox("5 · BGM"));
        Assert.That(GetTarget(), Is.EqualTo($"To transcribe: 1 · Camera, 2 · Guest ・ {other}"));
        Assert.That(GetBox("All layers").IsChecked, Is.Null);

        // The list is still open, and a press on the button is enough to start.
        host.Click(GetPart("PART_PrimaryButton"));
        await HeadlessTestHelpers.WaitUntilAsync(() => tab.State == TranscriptTabState.Downloading && service.GetModelStatus("fr").State == SpeechModelState.Downloading);
        tab.StopListening();
        await HeadlessTestHelpers.WaitUntilAsync(() => tab.State == TranscriptTabState.Empty);
        Assert.That(tab.Layers, Is.EquivalentTo(new[] { 1, 2 }));
        // What is still missing in these is what is listened to.
        Assert.That(tab.Timeline.Clips.Select(static clip => clip.Element.Name.Value), Is.EquivalentTo(new[] { "Camera", "Guest" }));
        Assert.That(tab.Timeline.Missing, Is.Not.Empty);

        tab.ChooseLayer(null);
        tab.ChooseLayer(null);
        Assert.That(tab.Layers, Is.Empty);
        foreach (Element element in host.Editor.Scene.Children.Where(static element => element.Objects.Any(static value => value is SourceSound)).ToArray())
            host.Editor.Scene.Children.Remove(element);
        host.Editor.HistoryManager.Commit("Remove");
        await HeadlessTestHelpers.WaitUntilAsync(() => tab.State == TranscriptTabState.NoSound);

        string? GetTarget() => view.FindControl<Avalonia.Controls.TextBlock>("TargetText")!.Text;
        T GetLogical<T>(string name) where T : Control => view.FindControl<T>(name)!;
        Button GetPart(string name) => button.GetVisualDescendants().OfType<Button>().Single(part => part.Name == name);
        CheckBox GetBox(string text) => host.Window.GetVisualDescendants().OfType<CheckBox>()
            .Single(box => (box.Content as string ?? (box.Content as Avalonia.Controls.TextBlock)?.Text) == text);
    }

    [AvaloniaTest]
    public async Task ClosingTheTabWhileListeningAgain_KeepsWhatWasHeard_AsOneStepToUndo()
    {
        await using Host host = await Host.OpenAsync();
        host.AddSubtitles();
        int steps = host.Editor.HistoryManager.UndoCount;
        Task listening = host.ListenAgainUntilStopped();

        host.Model.Dispose();
        await listening;

        Assert.That(host.Editor.HistoryManager.UndoCount, Is.EqualTo(steps + 1));
        Assert.That(host.Subtitles[0].Text, Is.EqualTo("雨です"));
        host.Editor.HistoryManager.Undo();
        Assert.That(host.Known.Words, Is.EqualTo(s_words));
        Assert.That(host.Subtitles[0].Text, Is.EqualTo("えーと、今日は晴れです"));
    }

    [AvaloniaTest]
    public async Task ClosingTheEditorWhileListeningAgain_RecordsNothing()
    {
        await using Host host = await Host.OpenAsync();
        host.AddSubtitles();
        Element subtitle = host.SubtitleElements[0];
        var history = host.Editor.HistoryManager;
        Task listening = host.ListenAgainUntilStopped();

        Assert.That(TestShell.Editor.TryGetTabItem(host.Editor.Scene, out var tab), Is.True);
        await TestShell.Editor.CloseTabItem(tab!, saveChanges: false);
        int steps = history.UndoCount;
        host.Model.Dispose();
        await listening;

        Assert.That(history.UndoCount, Is.EqualTo(steps));
        Assert.That(((TextBlock)subtitle.Objects[0]).Text.Value, Is.EqualTo("えーと、今日は晴れです"));
    }

    [AvaloniaTest]
    public async Task AnotherLanguage_KeepsTheText_UntilItsModelsAreThere()
    {
        await using Host host = await Host.OpenAsync();
        using TranscriptionService service = host.CreateService(static () => new Broken());
        using var tab = new TranscriptTabViewModel(host.Editor, service);
        var view = new TranscriptTabView { DataContext = tab };
        host.Window.Content = view;
        await HeadlessTestHelpers.WaitUntilAsync(() => tab.State == TranscriptTabState.Text);
        Assert.That(tab.UsedLanguages, Is.EqualTo(new[] { SpeechLanguages.Japanese }), "text from before there was a choice");

        await tab.ListenAgainAsync("en");

        await HeadlessTestHelpers.WaitUntilAsync(() => tab.HasFailedDownload);
        HeadlessTestHelpers.Render(3);
        Assert.That(tab.Timeline.Items.Count(static item => !item.IsSilence), Is.EqualTo(s_words.Length));
        Assert.That(view.FindControl<Button>("RetryButton")!.IsEffectivelyVisible, Is.True);
        Assert.That(tab.UsedLanguages, Is.EqualTo(new[] { SpeechLanguages.Japanese }));

        // Another language is another try.
        tab.ChooseLanguage("ja");
        Assert.That(tab.HasFailedDownload, Is.False);
    }

    [AvaloniaTest]
    public async Task WordsWithSpaces_AreCorrectedFoundAndShown_AsText()
    {
        string[] text = ["Um, ", "today ", "we ", "make ", "coffee, ", "the ", "way ", "that ", "Dr. ", "Bean ", "has ", "shown ", "us ", "in ", "his ", "little ", "book. ", "Enjoy! "];
        await using Host host = await Host.OpenAsync([.. text.Select((word, i) => new SpeechWord(word, i * 0.5, (i + 1) * 0.5, IsFiller: i == 0))]);

        host.Model.Search("we make");
        Assert.That(host.Model.Timeline.Items.Where(host.Model.IsFound).Select(static item => item.Text), Is.EqualTo(new[] { "we ", "make " }));
        host.Model.Select([host.Model.Timeline.Items.Single(static item => item.Text == "coffee, ")]);
        host.Model.CorrectSelection("tea,");
        host.AddSubtitles();

        Assert.That(host.Model.GetText(), Does.StartWith("Um, today we make tea, the way"));
        // A sentence of a length that is common in English is not divided, nor after a title.
        Assert.That(host.Subtitles.Select(static subtitle => subtitle.Text), Is.EqualTo(new[]
        {
            "Um, today we make tea, the way that Dr. Bean has shown us in his little book.", "Enjoy!",
        }));
    }

    [AvaloniaTest]
    public async Task CanceledDownload_Stops()
    {
        await using Host host = await Host.OpenAsync();
        using TranscriptionService service = host.CreateService(static () => new Silent());
        using var cancellation = new CancellationTokenSource();

        // Off the UI thread, where the wait for the download ends within the call that cancels it.
        await Task.Run(async () =>
        {
            Task<bool> installing = service.InstallModelAsync(SpeechLanguages.Japanese, cancellation.Token);
            cancellation.Cancel();
            Assert.That(async () => await installing, Throws.InstanceOf<OperationCanceledException>());
        });

        await HeadlessTestHelpers.WaitUntilAsync(() => service.GetModelStatus(SpeechLanguages.Japanese).State == SpeechModelState.Missing);
    }

    [AvaloniaTest]
    public async Task CanceledDownload_GoesOnForAnotherThatNeedsIt()
    {
        await using Host host = await Host.OpenAsync();
        int requests = 0;
        int stoppedRequests = 0;
        using TranscriptionService service = host.CreateService(() => new Silent(token =>
        {
            Interlocked.Increment(ref requests);
            token.Register(() => Interlocked.Increment(ref stoppedRequests));
        }));
        using var first = new CancellationTokenSource();
        using var second = new CancellationTokenSource();
        Task<bool> stopped = service.InstallModelAsync(SpeechLanguages.Japanese, first.Token);
        Task<bool> needed = service.InstallModelAsync(SpeechLanguages.Japanese, second.Token);
        // ONNX Runtime and the model.
        await HeadlessTestHelpers.WaitUntilAsync(() => Volatile.Read(ref requests) == 2);

        first.Cancel();
        await HeadlessTestHelpers.WaitUntilAsync(() => stopped.IsCanceled);

        Assert.That((Volatile.Read(ref stoppedRequests), needed.IsCompleted), Is.EqualTo((0, false)));

        second.Cancel();
        await HeadlessTestHelpers.WaitUntilAsync(() => needed.IsCanceled && Volatile.Read(ref stoppedRequests) == 2);
        await HeadlessTestHelpers.WaitUntilAsync(() => service.GetModelStatus(SpeechLanguages.Japanese).State == SpeechModelState.Missing);
    }

    private sealed class Broken : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => throw new HttpRequestException(HttpRequestError.ConnectionError, "There is no network.");
    }

    // A server that never answers.
    private sealed class Silent(Action<CancellationToken>? onRequest = null) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            onRequest?.Invoke(cancellationToken);
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException();
        }
    }

    [AvaloniaTest]
    public async Task ElementMenu_OpensTheTab_ForSoundOnly()
    {
        await using Host host = await Host.OpenAsync();
        using var timeline = new TimelineTabViewModel(host.Editor);
        var view = new TimelineTabView { DataContext = timeline };
        var window = new Window { Content = view, Width = 1000, Height = 420 };
        window.Show();
        try
        {
            Assert.That(Offers(host.Pictures[0]), Is.Null);
            FAMenuFlyoutItem item = Offers(host.Sounds[0])!;
            item.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
            HeadlessTestHelpers.Render(3);
            TranscriptTabViewModel? tab = host.Editor.FindToolTab<TranscriptTabViewModel>();
            Assert.That(tab?.State, Is.EqualTo(TranscriptTabState.Text));
            host.Editor.CloseToolTab(tab!);
        }
        finally
        {
            TimelineTestHost.Close(view, window);
        }

        FAMenuFlyoutItem? Offers(Element target)
        {
            HeadlessTestHelpers.Render();
            ElementView element = view.GetVisualDescendants().OfType<ElementView>()
                .Single(view => view.DataContext is ElementViewModel model && model.Model == target);
            var menu = (FAMenuFlyout)element.FindControl<Border>("border")!.ContextFlyout!;
            menu.ShowAt(element);
            HeadlessTestHelpers.Render(3);
            FAMenuFlyoutItem item = element.FindControl<FAMenuFlyoutItem>("transcribe")!;
            bool isOffered = menu.Items.Contains(item);
            menu.Hide();
            return isOffered ? item : null;
        }
    }

    // Ten seconds of a picture and its sound, which are linked, and a title after eight.
    private sealed class Host : IAsyncDisposable
    {
        private readonly string _home = Directory.CreateTempSubdirectory("beutl_transcript_").FullName;
        private readonly List<RuntimeComponentManager> _components = [];
        private readonly TranscriptionService _service;

        private string _folder = "";
        private string _media = "";

        private Host() => _service = CreateService();

        public string Home => _home;

        public Transcript Known => _service.TryFind(_folder, _media, out Transcript? known) ? known! : throw new InvalidOperationException("It is still being read.");

        public void Change(Func<Transcript, Transcript> change) => _service.Update(_folder, _media, change);

        public EditViewModel Editor { get; private set; } = null!;

        public TranscriptTabViewModel Model { get; private set; } = null!;

        public TranscriptTabView View { get; private set; } = null!;

        public Window Window { get; private set; } = null!;

        public Element Title { get; private set; } = null!;

        public Element[] Sounds => GetLayer(1);

        public Element[] Pictures => GetLayer(0);

        public Element[] SubtitleElements
            => [.. Editor.Scene.Children.Where(static element => element.Objects.Any(static value => value is TextBlock)).OrderBy(static element => element.Start.Value)];

        public (string Text, double Start, double End)[] Subtitles
            => [.. SubtitleElements.Select(static element => (((TextBlock)element.Objects[0]).Text.Value!,
                Math.Round(element.Start.Value.ToSeconds(), 3), Math.Round(element.Range.End.ToSeconds(), 3)))];

        public string Selected => Join(static (host, item) => host.Model.Selection.Contains(item));

        public string CutWords => Join(static (_, item) => item.IsCut);

        // As the views on the screen have it.
        public string Text => string.Concat(Views.SelectMany(static view => view.Paragraph.Items).Select(static item => item.Text));

        private IEnumerable<TranscriptParagraphView> Views
            => View.GetVisualDescendants().OfType<TranscriptParagraphView>().Where(static view => view.IsVisible).OrderBy(static view => view.Paragraph.Index);

        public static async Task<Host> OpenAsync(SpeechWord[]? words = null)
        {
            var host = new Host();
            ((TestApp)Application.Current!).Transcription = host._service;
            (Project project, Scene scene, EditViewModel editor) = await TestShell.OpenNewSceneAsync("transcript");
            string folder = Path.GetDirectoryName(project.Uri!.LocalPath)!;
            string media = Path.Combine(folder, "talk.wav");
            await File.WriteAllTextAsync(media, "speech");
            var length = MediaTime.FromSeconds(10);
            var picture = new Element { Length = { Value = length }, Objects = { new RectShape() } };
            var sound = new Element
            {
                Length = { Value = length },
                ZIndex = { Value = 1 },
                Objects = { new SourceSound { Source = { Value = SoundSource.Open(media) } } },
            };
            var title = new Element { Start = { Value = MediaTime.FromSeconds(8) }, Length = { Value = MediaTime.FromSeconds(1) }, ZIndex = { Value = 3 } };
            foreach (Element element in new[] { picture, sound, title })
                scene.AddChild(element, ElementOverlapHandling.Auto, true);
            scene.Groups.Add([picture.Id.Value, sound.Id.Value]);
            editor.HistoryManager.Commit("Setup");

            (host.Editor, host.Title) = (editor, title);
            (host._folder, host._media) = (folder, media);
            host._service.Update(folder, media, known => known.With(new SpeechRange(0, 10), words ?? s_words));
            host.Model = new TranscriptTabViewModel(editor);
            host.View = new TranscriptTabView { DataContext = host.Model };
            host.Window = new Window { Content = host.View, Width = 400, Height = 480 };
            host.Window.Show();
            HeadlessTestHelpers.Render(3);
            return host;
        }

        // As after a restart, with nothing in memory.
        public TranscriptionService CreateService(Func<HttpMessageHandler>? server = null)
        {
            var components = new RuntimeComponentManager(
                _home, server ?? (static () => throw new InvalidOperationException("Nothing is to be downloaded.")));
            _components.Add(components);
            components.Register(new OnnxRuntimeComponent(_home, OnnxRuntimeDistribution.Current));
            return TranscriptionService.Create(components, () => TestShell.Decoders, _home);
        }

        public void AddSubtitles()
        {
            Model.SetSubtitles(Model.GetTemplates()[0]);
            HeadlessTestHelpers.Render(3);
        }

        // Hears other words, and then goes on until it is stopped.
        public Task ListenAgainUntilStopped()
        {
            Model.TranscribeForTesting = async token =>
            {
                Change(known => known.With(new SpeechRange(0, 10), [new SpeechWord("雨です。", 1, 3)]));
                var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using (token.Register(() => stopped.TrySetCanceled(token)))
                    await stopped.Task;
            };
            Task listening = Model.ListenAsync(again: true);
            Assert.That(Known.Words.Length, Is.EqualTo(1));
            return listening;
        }

        public void AddSoundWithoutText()
        {
            string media = Path.Combine(TestShell.ProjectRoot(Editor), "other.wav");
            File.WriteAllText(media, "another speech");
            AddSound(SoundSource.Open(media));
        }

        public Element AddSound(SoundSource source, double offset = 0)
        {
            var element = new Element
            {
                Start = { Value = MediaTime.FromSeconds(20) },
                Length = { Value = MediaTime.FromSeconds(12) },
                Objects = { new SourceSound { Source = { Value = source }, OffsetPosition = { Value = MediaTime.FromSeconds(offset) } } },
            };
            Editor.Scene.AddChild(element, ElementOverlapHandling.Auto, true);
            Editor.HistoryManager.Commit("Add");
            return element;
        }

        public T Find<T>(string name) where T : Control => View.FindControl<T>(name)!;

        public void Click(Control control)
            => Click(control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), Window)!.Value);

        public void Click(Point point)
        {
            Window.MouseDown(point, MouseButton.Left);
            Window.MouseUp(point, MouseButton.Left);
            HeadlessTestHelpers.Render(3);
        }

        public Point PointAt(string word)
        {
            foreach (TranscriptParagraphView view in Views)
            {
                if (view.Paragraph.Items.FirstOrDefault(item => item.Text == word) is { } item && view.GetBounds(item, item) is { } bounds)
                    return view.TranslatePoint(bounds.Center, Window)!.Value;
            }

            throw new InvalidOperationException($"{word} is not in the text.");
        }

        public ValueTask DisposeAsync()
        {
            Window.Close();
            Model.Dispose();
            ((TestApp)Application.Current!).Transcription = null;
            _service.Dispose();
            _components.ForEach(static components => components.Dispose());
            Directory.Delete(_home, recursive: true);
            return ValueTask.CompletedTask;
        }

        private Element[] GetLayer(int layer)
            => [.. Editor.Scene.Children.Where(element => element.ZIndex.Value == layer).OrderBy(static element => element.Start.Value)];

        private string Join(Func<Host, TranscriptItem, bool> takes)
            => string.Concat(Model.Timeline.Items.Where(item => takes(this, item)).Select(static item => item.Text));
    }
}

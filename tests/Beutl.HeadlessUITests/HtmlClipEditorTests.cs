using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Layout;
using Avalonia.Styling;
using Beutl.Api.Services;
using Beutl.Collections;
using Beutl.Controls.PropertyEditors;
using Beutl.Controls.Styling.Themes;
using Beutl.Editor;
using Beutl.Editor.Components.PropertyEditors.Services;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Editor.Observers;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.Graphics;
using Beutl.Html;
using Beutl.Language;
using Beutl.Media.Source;
using Beutl.PropertyAdapters;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels.Dialogs;
using Beutl.Views.Dialogs;
using Reactive.Bindings;
using static Beutl.HeadlessUITests.PropertyEditorTestHost;

namespace Beutl.HeadlessUITests;

/// <summary>The editor of an HTML clip: picking a page, the variables that come with it, and the install dialog.</summary>
[TestFixture]
public sealed class HtmlClipEditorTests
{
    private string _directory = null!;

    [SetUp]
    public void SetUp()
    {
        _directory = Directory.CreateTempSubdirectory("html-clip-editor-").FullName;
        WritePage(
            "first",
            """[{"id":"title","type":"string","label":"Title","default":"Hello"},{"id":"size","type":"number","default":48},{"id":"accent","type":"color","default":"#ff8800"},{"id":"mode","type":"choice","default":"a"},{"id":"on","type":"boolean","default":true}]""");
        WritePage("second", """[{"id":"accent","type":"color","default":"#0088ff"},{"id":"count","type":"number","default":3}]""");
    }

    [TearDown]
    public void TearDown() => Directory.Delete(_directory, recursive: true);

    private string WritePage(string name, string declarations)
    {
        string folder = Path.Combine(_directory, name);
        Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, "index.html");
        File.WriteAllText(path, $"<!doctype html>\n<html data-composition-variables='{declarations}'>\n<body></body>\n</html>\n");
        return path;
    }

    private static void Pick(HtmlSourceEditor view, string path)
    {
        var editor = view.FindControl<StorageFileEditor>("FileEditor")!;
        editor.Value = new FileInfo(path);
        editor.RaiseEvent(new PropertyEditorValueChangedEventArgs<FileInfo?>(editor.Value, null, PropertyEditor.ValueConfirmedEvent));
    }

    [AvaloniaTest]
    public void Picking_a_page_gives_the_clip_the_variables_it_declares_and_one_undo_takes_both_back()
    {
        var clip = new HtmlClip();
        var sequence = new OperationSequenceGenerator();
        using var history = new HistoryManager(sequence);
        using var observer = new CoreObjectOperationObserver(null, clip, sequence);
        using var subscription = history.Subscribe(observer);
        using var vm = new HtmlSourceEditorViewModel(new EnginePropertyAdapter<HtmlSource?>(clip.Source, clip));
        vm.Accept(ServiceVisitor.For(history));
        var view = new HtmlSourceEditor { DataContext = vm };

        Pick(view, Path.Combine(_directory, "first", "index.html"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(clip.Source.Value!.Uri.LocalPath, Is.EqualTo(Path.Combine(_directory, "first", "index.html")));
            Assert.That(clip.Variables.Select(v => v.Name.Value), Is.EqualTo(new[] { "title", "size", "accent", "mode", "on" }));
            Assert.That(clip.Variables.Select(v => v.GetType().Name), Is.EqualTo(new[]
            {
                nameof(HtmlTextVariable), nameof(HtmlNumberVariable), nameof(HtmlColorVariable), nameof(HtmlTextVariable), nameof(HtmlBooleanVariable),
            }));
            Assert.That(((HtmlNumberVariable)clip.Variables[1]).Value.Value, Is.EqualTo(48f));
            Assert.That(history.UndoCount, Is.EqualTo(1), "The page and its variables are one step.");
        }

        Assert.That(history.Undo(), Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(clip.Source.Value, Is.Null);
            Assert.That(clip.Variables, Is.Empty);
        }

        Assert.That(history.Redo(), Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(clip.Source.Value, Is.Not.Null);
            Assert.That(clip.Variables, Has.Count.EqualTo(5));
        }
    }

    [AvaloniaTest]
    public void Picking_another_page_keeps_the_values_that_still_apply_and_drops_the_rest()
    {
        var clip = new HtmlClip();
        var sequence = new OperationSequenceGenerator();
        using var history = new HistoryManager(sequence);
        using var observer = new CoreObjectOperationObserver(null, clip, sequence);
        using var subscription = history.Subscribe(observer);
        using var vm = new HtmlSourceEditorViewModel(new EnginePropertyAdapter<HtmlSource?>(clip.Source, clip));
        vm.Accept(ServiceVisitor.For(history));
        var view = new HtmlSourceEditor { DataContext = vm };
        Pick(view, Path.Combine(_directory, "first", "index.html"));
        ((HtmlColorVariable)clip.Variables.Single(v => v.Name.Value == "accent")).Value.Value = Beutl.Media.Colors.Red;

        Pick(view, Path.Combine(_directory, "second", "index.html"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(clip.Variables.Select(v => v.Name.Value), Is.EquivalentTo(new[] { "accent", "count" }));
            Assert.That(
                ((HtmlColorVariable)clip.Variables.Single(v => v.Name.Value == "accent")).Value.Value,
                Is.EqualTo(Beutl.Media.Colors.Red),
                "The variable the new page also declares keeps the value that was set.");
            Assert.That(history.UndoCount, Is.EqualTo(2));
        }
    }

    [AvaloniaTest]
    public void The_picker_offers_html_files()
    {
        var view = new HtmlSourceEditor();
        var picker = view.FindControl<StorageFileEditor>("FileEditor")!;

        Assert.That(picker.OpenOptions.FileTypeFilter!.Single().Patterns, Is.EqualTo(new[] { "*.html", "*.htm" }));
    }

    [AvaloniaTest]
    public async Task The_properties_of_a_clip_with_variables_are_shown()
    {
        ThemeCaptureTests.UseCaptureTheme(ThemeVariant.Dark, BeutlDarkBorderTheme.AccentColor);
        var clip = new HtmlClip { Source = { Value = HtmlSource.Open(Path.Combine(_directory, "first")) } };
        clip.SyncVariables(Beutl.Media.Html.HtmlVariableDeclaration.ReadFile(Path.Combine(_directory, "first", "index.html")));
        var panel = new StackPanel { Spacing = 4, Margin = new Avalonia.Thickness(12), HorizontalAlignment = HorizontalAlignment.Stretch };
        ListEditorViewModel<HtmlVariable>? variables = null;
        foreach (IPropertyAdapter adapter in PropertyAdapterFactory.CreateAdapters(clip))
        {
            if (ReferenceEquals(adapter.GetEngineProperty(), clip.Variables))
            {
                // The list of the variables, open, as the person sees it.
                variables = new ListEditorViewModel<HtmlVariable>(new EnginePropertyAdapter<ICoreList<HtmlVariable>>(clip.Variables, clip));
                variables.Accept(new ServiceVisitor(
                    (typeof(IPropertyEditorFactory), new PropertyEditorFactoryAdapter(TestShell.Extensions)),
                    (typeof(ExtensionProvider), TestShell.Extensions)));
                variables.IsExpanded.Value = true;
                panel.Children.Add(new ListEditor { DataContext = variables });
                continue;
            }

            panel.Children.Add(CreateControl(adapter).Control);
        }

        var window = new Window
        {
            Width = 380,
            Height = 820,
            Content = new ScrollViewer { Content = panel },
        };
        using var host = new ControlHost(window);
        await Task.Delay(350);
        HeadlessTestHelpers.Render(3);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(variables, Is.Not.Null);
            Assert.That(variables!.Items.Count, Is.EqualTo(5), "One row for each variable the page declares.");
        }

        // Two of the variables open, to show what each holds.
        foreach (int index in new[] { 0, 1 })
        {
            if (variables!.Items[index].Context?.GetType().GetProperty("IsExpanded")?.GetValue(variables.Items[index].Context)
                is ReactivePropertySlim<bool> expanded)
            {
                expanded.Value = true;
            }
        }

        await Task.Delay(350);
        HeadlessTestHelpers.Render(3);
        HeadlessCapture.SaveIfRequested(window, "HtmlClip", "properties");
    }

    [AvaloniaTest]
    public async Task An_installation_that_was_cancelled_or_failed_says_so_to_be_offered_again()
    {
        int notInstalled = 0;
        using var cancelled = new HtmlRendererInstallDialogViewModel(
            static (progress, cancellationToken) => Task.Delay(Timeout.Infinite, cancellationToken), () => notInstalled++);
        cancelled.Start();
        cancelled.Cancel();
        await cancelled.Installation!;
        Assert.That(notInstalled, Is.EqualTo(1), "a cancelled installation");

        using var failed = new HtmlRendererInstallDialogViewModel(
            static (progress, cancellationToken) => throw new IOException("There is no room left."), () => notInstalled++);
        failed.Start();
        await failed.Installation!;
        Assert.That(notInstalled, Is.EqualTo(2), "a failed installation");

        using var installed = new HtmlRendererInstallDialogViewModel(static (progress, cancellationToken) => Task.CompletedTask, () => notInstalled++);
        installed.Start();
        await installed.Installation!;
        Assert.That(notInstalled, Is.EqualTo(2), "an installation that succeeded is not offered again");
    }

    [AvaloniaTest]
    public void The_install_notification_comes_again_after_an_installation_that_ended_without_the_browser()
    {
        if (!CefInstaller.IsSupported)
        {
            Assert.Ignore("CEF is not offered for this operating system and processor.");
        }

        using var notifications = new NotificationCapture();
        var policy = new HtmlRendererInstallPolicy(notifications);
        string? previous = Environment.GetEnvironmentVariable(CefInstallation.OverrideVariable);
        // A folder that holds no CEF, so that none is installed.
        Environment.SetEnvironmentVariable(CefInstallation.OverrideVariable, _directory);
        try
        {
            Assert.That(policy.TryEnsureInstalled(CancellationToken.None, out _), Is.False);
            Assert.That(policy.TryEnsureInstalled(CancellationToken.None, out _), Is.False);
            Assert.That(notifications.All, Has.Count.EqualTo(1), "One notification, however many frames ask.");

            policy.OfferAgain();
            Assert.That(policy.TryEnsureInstalled(CancellationToken.None, out _), Is.False);
            Assert.That(notifications.All, Has.Count.EqualTo(2), "After an installation that did not finish, the next page asks again.");
        }
        finally
        {
            Environment.SetEnvironmentVariable(CefInstallation.OverrideVariable, previous);
        }
    }

    [AvaloniaTest]
    public void The_install_notification_comes_again_when_no_window_could_show_it()
    {
        if (!CefInstaller.IsSupported)
        {
            Assert.Ignore("CEF is not offered for this operating system and processor.");
        }

        var notifications = new HostlessNotifications();
        var policy = new HtmlRendererInstallPolicy(notifications);
        string? previous = Environment.GetEnvironmentVariable(CefInstallation.OverrideVariable);
        // A folder that holds no CEF, so that none is installed.
        Environment.SetEnvironmentVariable(CefInstallation.OverrideVariable, _directory);
        try
        {
            // The first page asks, but nothing can show the question, which the service reports to the notification.
            Assert.That(policy.TryEnsureInstalled(CancellationToken.None, out _), Is.False);
            Assert.That(policy.TryEnsureInstalled(CancellationToken.None, out _), Is.False);

            Assert.That(notifications.Shown, Is.EqualTo(2), "Nobody was asked by the first, so the next page asks again.");
        }
        finally
        {
            Environment.SetEnvironmentVariable(CefInstallation.OverrideVariable, previous);
        }
    }

    // The real notification service with nothing behind it: it cannot show a notification, and says so to the notification.
    private sealed class HostlessNotifications : INotificationService
    {
        private readonly NotificationService _service = new();

        public int Shown { get; private set; }

        public void Show(Notification notification)
        {
            Shown++;
            _service.Show(notification);
        }
    }

    [AvaloniaTest]
    public void The_install_dialog_shows_the_progress_of_a_download()
    {
        ThemeCaptureTests.UseCaptureTheme(ThemeVariant.Dark, BeutlDarkBorderTheme.AccentColor);
        var window = new Window { Width = 640, Height = 360 };
        using var host = new ControlHost(window);
        // The dialog disposes the model when it closes.
        var viewModel = new HtmlRendererInstallDialogViewModel();
        viewModel.IsIndeterminate.Value = false;
        viewModel.ProgressMax.Value = 312_500_000;
        viewModel.ProgressValue.Value = 112_400_000;
        viewModel.ProgressText.Value = string.Format(Strings.HtmlRendererDownloading, "107.2", "298");
        var dialog = new HtmlRendererInstallDialog { DataContext = viewModel };

        _ = dialog.ShowAsync(window);
        HeadlessTestHelpers.Settle();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(dialog.Title, Is.EqualTo(Strings.HtmlRendererInstallTitle));
            Assert.That(dialog.CloseButtonText, Is.EqualTo(Strings.Cancel));
        }

        HeadlessCapture.SaveIfRequested(window, "HtmlClip", "install-dialog");
        dialog.Hide();
        HeadlessTestHelpers.Settle();
    }
}

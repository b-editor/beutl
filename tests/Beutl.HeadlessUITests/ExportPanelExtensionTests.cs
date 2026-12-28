using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using Beutl.Api.Services;
using Beutl.Controls.PropertyEditors;
using Beutl.Extensibility;
using Beutl.Language;
using Beutl.Media.Encoding;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels.Export;
using Beutl.Views.Export;
using Reactive.Bindings;

namespace Beutl.HeadlessUITests;

// The outputs of extensions in the export panel (#6191): each is a purpose of its own, with the control that the extension gives
// it, and is exported by the queue.
[TestFixture, NonParallelizable]
[SetUICulture("en-US")]
public sealed class ExportPanelExtensionTests
{
    private const int PackageId = 619101;
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(20);

    [TearDown]
    public void RemoveExtension()
    {
        TestShell.Extensions.RemoveExtensions(PackageId);
        TestShell.Extensions.RemoveExtensions(PackageId + 1);
    }

    [AvaloniaTest]
    public async Task An_output_of_an_extension_is_a_purpose_with_the_control_of_the_extension()
    {
        var extension = new FakeOutput();
        TestShell.Extensions.AddExtensions(PackageId, [extension]);
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("extension-purpose");
        ExportPanelViewModel panel = harness.Panel;
        using PanelWindow window = new(panel);

        await SelectAsync(harness, extension);
        FakeOutput.Context first = extension.Contexts.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(panel.Purposes.Single(purpose => purpose.IsSelected.Value).Name, Is.EqualTo("Fake"));
            Assert.That((panel.CanExport.Value, panel.Notices.Count, panel.HasPresets.Value), Is.EqualTo((true, 0, false)));
            Assert.That(window.ExtensionControl?.DataContext, Is.SameAs(first));
        }

        first.Setting = 7;
        panel.AddToQueue();
        HeadlessTestHelpers.Render();
        using (Assert.EnterMultipleScope())
        {
            Assert.That((panel.Page.Value, panel.ActiveJobs.Single().Item.Context), Is.EqualTo((ExportPage.Queue, first)));
            Assert.That(panel.ActiveJobs.Single().Title.Value, Is.EqualTo("Fake"));
            // The page goes on with another output that is set the same way.
            Assert.That(extension.Contexts.Select(context => context.Setting), Is.EqualTo(new[] { 7, 7 }));
            Assert.That(window.ExtensionControl?.DataContext, Is.SameAs(extension.Contexts[1]));
        }

        first.Finish();
        panel.ExportAll();
        await harness.WaitUntilIdleAsync();
        Assert.That((first.Runs, panel.PastJobs.Single().IsCompleted.Value, extension.Contexts[1].Runs), Is.EqualTo((1, true, 0)));

        // Its settings open like those of any other entry.
        await harness.SelectAsync(ExportPurpose.Mp4);
        Assert.That(window.ExtensionControl, Is.Null);
        panel.PastJobs.Single().Edit();
        Assert.That((panel.HasExtension.Value, extension.Contexts[^1].Setting, extension.Contexts[^1]), Is.EqualTo((true, 7, extension.Contexts[^1])));
        Assert.That(extension.Contexts[1].IsDisposed, Is.True, "The one before was let go of.");
    }

    [AvaloniaTest]
    public async Task An_output_that_its_own_control_starts_waits_for_its_turn([Values] bool stopped)
    {
        var extension = new FakeOutput();
        TestShell.Extensions.AddExtensions(PackageId, [extension]);
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("extension-start");
        ExportPanelViewModel panel = harness.Panel;
        using PanelWindow window = new(panel);
        TaskCompletionSource release = harness.Hold();
        await harness.AddSoundAsync("first.mp3");
        panel.ExportAll();
        await harness.WaitUntilHalfWayAsync();
        await SelectAsync(harness, extension);
        FakeOutput.Context context = extension.Contexts.Single();
        IOutputExecutionController execution = extension.Execution!;

        Assert.That(execution.TryStart(out Task? run), Is.True);
        Assert.That((panel.ActiveJobs.Select(job => job.State), execution.IsRunning.Value, run!.IsCompleted),
            Is.EqualTo((new[] { ExportJobState.Running, ExportJobState.Waiting }, false, false)));
        release.SetResult();
        await HeadlessTestHelpers.WaitUntilAsync(() => execution.IsRunning.Value, s_timeout);

        if (stopped) execution.Cancel();
        else context.Finish();
        await Task.WhenAny(run).WaitAsync(s_timeout);
        await harness.WaitUntilIdleAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That((run.IsCanceled, run.IsCompletedSuccessfully), Is.EqualTo((stopped, !stopped)));
            Assert.That(panel.PastJobs.Select(job => job.Title.Value), Is.EqualTo(new[] { "Fake", "first.mp3" }));
            Assert.That(panel.PastJobs[0].IsCompleted.Value, Is.EqualTo(!stopped));
        }
    }

    [AvaloniaTest]
    public async Task An_output_that_its_own_control_takes_back_can_be_exported_again()
    {
        var extension = new FakeOutput();
        TestShell.Extensions.AddExtensions(PackageId, [extension]);
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("extension-take-back");
        ExportPanelViewModel panel = harness.Panel;
        using PanelWindow window = new(panel);
        TaskCompletionSource release = harness.Hold();
        await harness.AddSoundAsync("first.mp3");
        panel.ExportAll();
        await harness.WaitUntilHalfWayAsync();
        await SelectAsync(harness, extension);
        FakeOutput.Context context = extension.Contexts.Single();
        IOutputExecutionController execution = extension.Execution!;

        execution.TryStart(out Task? run);
        execution.Cancel();
        Assert.That((run!.IsCanceled, context.IsDisposed, panel.ActiveJobs.Count), Is.EqualTo((true, false, 1)), "The page still shows it.");

        context.Finish();
        panel.AddToQueue();
        panel.ExportAll();
        release.SetResult();
        await harness.WaitUntilIdleAsync();
        Assert.That((context.Runs, panel.PastJobs[0].IsCompleted.Value), Is.EqualTo((1, true)));
    }

    [AvaloniaTest]
    public async Task An_extension_whose_control_throws_shows_none_and_its_package_is_turned_off()
    {
        var extension = new FakeOutput { ControlFailure = new InvalidOperationException("control") };
        ExtensionGuard.SetPackage(extension, new LocalPackage { Name = "Throwing.Package" });
        TestShell.Extensions.AddExtensions(PackageId, [extension]);
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("extension-throws");
        using var notifications = new NotificationCapture(TestShell.Notifications);
        using PanelWindow window = new(harness.Panel);

        await SelectAsync(harness, extension);
        await harness.SelectAsync(ExportPurpose.Mp4);
        harness.Panel.Close();
        await harness.OpenPanelAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(window.ExtensionControl, Is.Null);
            Assert.That(notifications.Single().Title, Is.EqualTo(string.Format(ExtensionsStrings.ExtensionFailed, "Fake")));
            Assert.That(harness.Panel.Purposes.Any(purpose => purpose.Extension is not null), Is.False);
        }
    }

    [AvaloniaTest]
    public async Task An_output_that_fails_to_clean_up_does_not_stop_the_panel()
    {
        var extension = new FakeOutput { DisposeFailure = new InvalidOperationException("The output is stuck.") };
        TestShell.Extensions.AddExtensions(PackageId, [extension]);
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("extension-dispose");
        using var notifications = new NotificationCapture(TestShell.Notifications);
        await SelectAsync(harness, extension);
        harness.Panel.AddToQueue();

        harness.Panel.ActiveJobs.Single().Remove();
        await harness.SelectAsync(ExportPurpose.Mp4);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(harness.Panel.IsQueueEmpty.Value, Is.True);
            Assert.That((harness.Panel.Purpose.Value, harness.Panel.CanExport.Value), Is.EqualTo((ExportPurpose.Mp4, true)));
            Assert.That(notifications.All.Select(notification => (notification.Type, notification.Message)),
                Is.EqualTo(new[] { (NotificationType.Error, "The output is stuck."), (NotificationType.Error, "The output is stuck.") }));
        }
    }

    // Extensions can be turned on and off while Beutl runs.
    [AvaloniaTest]
    public async Task The_purposes_follow_the_extensions_that_are_there()
    {
        var first = new FakeOutput();
        TestShell.Extensions.AddExtensions(PackageId, [first]);
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("extension-gone");
        ExportPanelViewModel panel = harness.Panel;
        await SelectAsync(harness, first);
        panel.Close();

        TestShell.Extensions.RemoveExtensions(PackageId);
        TestShell.Extensions.AddExtensions(PackageId + 1, [new FakeOutput { Title = "Other" }, new FakeOutput { Title = "For nothing", Supports = false }]);
        await harness.OpenPanelAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(panel.Purposes.Where(purpose => purpose.Extension is not null).Select(purpose => purpose.Name), Is.EqualTo(new[] { "Other" }));
            Assert.That((panel.Purpose.Value, panel.HasExtension.Value, panel.CanExport.Value), Is.EqualTo((ExportPurpose.Mp4, false, true)));
        }
    }

    public enum ContextSource
    {
        Inherited,
        Local,
        NestedBinding,
        RootBinding
    }

    [AvaloniaTest]
    public async Task Details_bind_the_extension_control_to_the_current_editor([Values] ContextSource source)
    {
        TestShell.Extensions.AddExtensions(PackageId, [new TextEditor(source)]);
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("extension-editor");
        harness.Panel.Draft.Value.SelectedEncoder.Value = new TextEncoder();
        var settings = (TextEncoder.TextSettings)harness.Video;
        harness.Panel.ShowDetails();
        using PanelWindow window = new(harness.Panel);
        ExportEditorHost host = window.Editors.Single(item => item.Editor is TextEditor.Context { Inner.Value: "first" });
        var first = (ExportEditorFieldViewModel)host.DataContext!;
        var second = (ExportEditorFieldViewModel)window.Editors.Single(item => item.Editor is TextEditor.Context { Inner.Value: "second" }).DataContext!;

        Edit(settings.First, settings.Second, "edited");
        host.DataContext = second;
        Edit(settings.Second, settings.First, "changed");
        host.DataContext = null;
        Assert.That(host.Child, Is.Null);
        host.DataContext = first;
        Edit(settings.First, settings.Second, "restored");

        void Edit(IProperty<string> current, IProperty<string> other, string value)
        {
            string previous = other.Value;
            var box = host.GetVisualDescendants().OfType<TextBox>().Single();
            Assert.That(box.Text, Is.EqualTo(current.Value), value);
            box.SetCurrentValue(TextBox.TextProperty, value);
            Assert.That((current.Value, other.Value), Is.EqualTo((value, previous)), value);
        }
    }

    [AvaloniaTest]
    public async Task Details_give_a_plain_extension_control_its_editor_and_apply_edits_to_the_encoder()
    {
        var row = new StringEditor();
        TestShell.Extensions.AddExtensions(PackageId, [new TextEditor(ContextSource.Inherited, row)]);
        using ExportPanelHarness harness = await ExportPanelHarness.OpenAsync("extension-plain-control");
        harness.Panel.Draft.Value.SelectedEncoder.Value = new TextEncoder();
        var settings = (TextEncoder.TextSettings)harness.Video;
        harness.Panel.ShowDetails();
        using PanelWindow window = new(harness.Panel);

        ExportEditorHost host = window.Editors.Single(item => item.Editor is TextEditor.Context { Inner.Value: "first" });
        var box = host.GetVisualDescendants().OfType<TextBox>().Single();
        Assert.That(box.IsEffectivelyVisible, Is.True);
        Assert.That(box.DataContext, Is.SameAs(host.Editor));
        Assert.That(box.Text, Is.EqualTo(settings.First.Value));
        Assert.That(row.EditorStyle, Is.EqualTo(PropertyEditorStyle.Field));

        box.SetCurrentValue(TextBox.TextProperty, "edited");
        Assert.That(settings.First.Value, Is.EqualTo("edited"));
        Assert.That(settings.Second.Value, Is.EqualTo("second"));
    }

    private sealed class TextEncoder : ControllableEncodingExtension
    {
        public override IEnumerable<string> SupportExtensions() => [".mp4"];

        public override EncodingController CreateController(string file) => new Controller(file);

        public sealed class TextSettings : VideoEncoderSettings
        {
            public TextSettings() => ScanProperties<TextSettings>();

            public IProperty<string> First { get; } = Property.CreateValue("first");

            public IProperty<string> Second { get; } = Property.CreateValue("second");
        }

        private sealed class Controller(string file) : EncodingController(file)
        {
            public override VideoEncoderSettings VideoSettings { get; } = new TextSettings();

            public override AudioEncoderSettings AudioSettings { get; } = new();

            public override ValueTask Encode(IFrameProvider frames, ISampleProvider samples, CancellationToken token) => ValueTask.CompletedTask;
        }
    }

    private sealed class TextEditor(ContextSource source, StringEditor? secondEditor = null) : PropertyEditorExtension
    {
        protected internal override void RegisterEditors(PropertyEditorRegistry registry)
            => registry.Register<string, Context>(property => new Context(this, property), CreateControl,
                new PropertyEditorOptions { Match = property => property.ImplementedType == typeof(TextEncoder.TextSettings) });

        private Control CreateControl(Context context)
        {
            if (secondEditor is not null && context.Inner.Value == "second")
                return secondEditor;

            var box = new TextBox();
            string path = source == ContextSource.Inherited ? "Inner.Value" : nameof(Setting.Value);
            box.Bind(TextBox.TextProperty, new Binding(path) { Mode = BindingMode.TwoWay });
            if (source == ContextSource.Local)
                box.DataContext = context.Inner;
            if (source is ContextSource.RootBinding or ContextSource.NestedBinding)
                box.Bind(Control.DataContextProperty, new Binding(nameof(Context.Inner)));
            return source == ContextSource.NestedBinding ? new Border { Child = box } : box;
        }

        public sealed class Setting(IPropertyAdapter<string> property)
        {
            public string? Value
            {
                get => property.GetValue();
                set => property.SetValue(value);
            }
        }

        public sealed class Context(TextEditor extension, IPropertyAdapter<string> property) : IPropertyEditorContext
        {
            public PropertyEditorExtension Extension => extension;

            public Setting Inner { get; } = new(property);

            public void Accept(IPropertyEditorContextVisitor visitor) => visitor.Visit(this);

            public void ReadFromJson(JsonObject json) { }

            public void WriteToJson(JsonObject json) { }

            public void Dispose() { }
        }
    }

    private static async Task SelectAsync(ExportPanelHarness harness, OutputExtension extension)
    {
        harness.Panel.ShowExport();
        harness.Panel.Purposes.Single(purpose => purpose.Extension == extension).Select();
        await harness.SettleAsync();
        HeadlessTestHelpers.Render();
    }

    private sealed class PanelWindow : IDisposable
    {
        private readonly Window _window;
        private readonly ExportPanelView _view;

        public PanelWindow(ExportPanelViewModel panel)
        {
            _view = new ExportPanelView { DataContext = panel };
            _window = new Window { Content = _view, Width = 500, Height = 800 };
            _window.Show();
            HeadlessTestHelpers.Render();
        }

        public IEnumerable<ExportEditorHost> Editors
            => Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(_view).OfType<ExportEditorHost>();

        public Control? ExtensionControl
            => Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(_view).OfType<ExportExtensionHost>().Single().Child;

        public void Dispose() => _window.Close();
    }

    private sealed class FakeOutput : OutputExtension
    {
        public List<Context> Contexts { get; } = [];

        public IOutputExecutionController? Execution { get; private set; }

        public string Title { get; init; } = "Fake";

        public bool Supports { get; init; } = true;

        public Exception? ControlFailure { get; init; }

        public Exception? DisposeFailure { get; init; }

        public override string DisplayName => Title;

        public override bool IsSupported(Type type) => Supports && type.IsAssignableTo(typeof(Scene));

        public override bool TryCreateContext(IEditorContext editorContext, [NotNullWhen(true)] out IOutputContext? context)
        {
            var created = new Context(this, editorContext.Object);
            Contexts.Add(created);
            context = created;
            return true;
        }

        public override bool TryCreateControl(
            IEditorContext editorContext, IOutputContext context, IOutputExecutionController execution, [NotNullWhen(true)] out Control? control)
        {
            if (ControlFailure is not null) throw ControlFailure;

            Execution = execution;
            control = new Border();
            return true;
        }

        internal sealed class Context(FakeOutput extension, CoreObject value) : IOutputContext
        {
            private readonly TaskCompletionSource _finish = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public int Setting { get; set; }

            public int Runs { get; private set; }

            public bool IsDisposed { get; private set; }

            public OutputExtension Extension => extension;

            public CoreObject Object => value;

            public IReactiveProperty<string> Name { get; } = new ReactivePropertySlim<string>("");

            public void Finish() => _finish.TrySetResult();

            public async Task RunAsync(CancellationToken cancellationToken)
            {
                Runs++;
                await _finish.Task.WaitAsync(cancellationToken);
            }

            public void WriteToJson(JsonObject json) => json[nameof(Setting)] = Setting;

            public void ReadFromJson(JsonObject json) => Setting = json[nameof(Setting)]?.GetValue<int>() ?? 0;

            public void Dispose()
            {
                IsDisposed = true;
                if (extension.DisposeFailure is { } failure) throw failure;
            }
        }
    }
}

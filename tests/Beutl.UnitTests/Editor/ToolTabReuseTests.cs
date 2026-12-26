using System.Text.Json.Nodes;
using Beutl.Editor.Components.Helpers;
using Beutl.Extensibility;
using Beutl.Media.Decoding;
using Reactive.Bindings;

namespace Beutl.UnitTests.Editor;

[TestFixture]
public class ToolTabReuseTests
{
    [Test]
    public void No_open_tab_leaves_the_caller_to_create_one()
    {
        var context = new TestEditorContext();

        Assert.That(Find(context, target: "a", retargetAnyOpen: true), Is.Null);
    }

    [Test]
    public void The_tab_already_showing_the_target_wins()
    {
        var idle = new FakeTab(null);
        var exact = new FakeTab("a");
        var occupied = new FakeTab("b");
        var context = new TestEditorContext(idle, exact, occupied);

        Assert.That(Find(context, target: "a", retargetAnyOpen: true), Is.SameAs(exact));
    }

    [Test]
    public void An_idle_tab_is_preferred_over_an_occupied_one()
    {
        var occupied = new FakeTab("b");
        var idle = new FakeTab(null);
        var context = new TestEditorContext(occupied, idle);

        Assert.That(Find(context, target: "a", retargetAnyOpen: true), Is.SameAs(idle));
    }

    [Test]
    public void An_occupied_tab_is_retargeted_only_as_a_last_resort()
    {
        var first = new FakeTab("b");
        var second = new FakeTab("c");
        var context = new TestEditorContext(first, second);

        Assert.That(Find(context, target: "a", retargetAnyOpen: true), Is.SameAs(first));
    }

    [Test]
    public void A_menuless_tool_never_retargets_an_occupied_tab()
    {
        var occupied = new FakeTab("b");
        var context = new TestEditorContext(occupied);

        Assert.That(Find(context, target: "a", retargetAnyOpen: false), Is.Null);
    }

    [Test]
    public void A_menuless_tool_still_takes_an_exact_match_or_an_idle_tab()
    {
        var exact = new FakeTab("a");
        var idle = new FakeTab(null);

        Assert.Multiple(() =>
        {
            Assert.That(
                Find(new TestEditorContext(new FakeTab("b"), exact), target: "a", retargetAnyOpen: false),
                Is.SameAs(exact)
            );
            Assert.That(
                Find(new TestEditorContext(new FakeTab("b"), idle), target: "a", retargetAnyOpen: false),
                Is.SameAs(idle)
            );
        });
    }

    [Test]
    public void A_pinned_tab_is_never_retargeted()
    {
        var pinned = new FakeTab("b", pinned: true);
        var context = new TestEditorContext(pinned);

        Assert.That(Find(context, target: "a", retargetAnyOpen: true), Is.Null);
    }

    [Test]
    public void An_unpinned_tab_is_retargeted_in_place_of_a_pinned_one()
    {
        var pinned = new FakeTab("b", pinned: true);
        var unpinned = new FakeTab("c");
        var context = new TestEditorContext(pinned, unpinned);

        Assert.That(Find(context, target: "a", retargetAnyOpen: true), Is.SameAs(unpinned));
    }

    [Test]
    public void A_pinned_tab_already_showing_the_target_still_wins()
    {
        var pinned = new FakeTab("a", pinned: true);
        var context = new TestEditorContext(new FakeTab(null), pinned);

        Assert.That(Find(context, target: "a", retargetAnyOpen: true), Is.SameAs(pinned));
    }

    private static FakeTab? Find(TestEditorContext context, string target, bool retargetAnyOpen)
    {
        return ToolTabReuse.Find<FakeTab>(context, t => t.Target == target, t => t.Target is null, retargetAnyOpen);
    }

    private sealed class FakeTab(string? target, bool pinned = false) : IPinnableToolContext
    {
        private readonly Beutl.Services.INotificationService _notifications = new Beutl.Services.NotificationService();
        private readonly DecoderRegistry _decoders = new(new());

        public string? Target { get; } = target;

        public ToolTabExtension Extension => null!;

        public IReactiveProperty<bool> IsSelected { get; } = new ReactivePropertySlim<bool>();

        public IReactiveProperty<bool> IsPinned { get; } = new ReactivePropertySlim<bool>(pinned);

        public IReadOnlyReactiveProperty<bool> HasTarget { get; } = new ReactivePropertySlim<bool>(target != null);

        public IReadOnlyReactiveProperty<string> Header { get; } = new ReactivePropertySlim<string>("fake");

        public void Dispose() { }

        public object? GetService(Type serviceType) =>
            serviceType == typeof(Beutl.Services.INotificationService) ? _notifications
            : serviceType == typeof(Beutl.Media.FontManager) ? TestFonts.Manager
            : serviceType == typeof(DecoderRegistry) ? _decoders
            : null;

        public void ReadFromJson(JsonObject json) { }

        public void WriteToJson(JsonObject json) { }
    }

    private sealed class TestEditorContext(params FakeTab[] tabs) : IEditorContext
    {
        private readonly Beutl.Services.INotificationService _notifications = new Beutl.Services.NotificationService();
        private readonly DecoderRegistry _decoders = new(new());

        public CoreObject Object => null!;

        public EditorExtension Extension => null!;

        public IReactiveProperty<bool> IsEnabled { get; } = new ReactivePropertySlim<bool>(true);

        public object? GetService(Type serviceType) =>
            serviceType == typeof(Beutl.Services.INotificationService) ? _notifications
            : serviceType == typeof(Beutl.Media.FontManager) ? TestFonts.Manager
            : serviceType == typeof(DecoderRegistry) ? _decoders
            : null;

        public T? FindToolTab<T>(Func<T, bool> condition)
            where T : IToolContext
        {
            return tabs.OfType<T>().FirstOrDefault(condition);
        }

        public T? FindToolTab<T>()
            where T : IToolContext
        {
            return FindToolTab<T>(_ => true);
        }

        public bool OpenToolTab(IToolContext item) => true;

        public void CloseToolTab(IToolContext item) { }
    }
}

using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Reflection;
using Avalonia.Headless.NUnit;
using Avalonia.Threading;
using Beutl.Audio.Effects;
using Beutl.Collections;
using Beutl.Configuration;
using Beutl.Editor.Components.LibraryTab.ViewModels;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Services;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transitions;
using Beutl.Language;
using Beutl.NodeGraph;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.Testing.Headless;

namespace Beutl.HeadlessUITests;

[TestFixture]
public sealed class LibraryTabRegistrationTests
{
    private LibraryService _library = null!;

    [SetUp]
    public void SetUpLibrary() => _library = new LibraryService();

    [TearDown]
    public void DisposeLibrary() => _library.Dispose();

    [AvaloniaTest]
    [TestCase("en-US", "adjustment", typeof(SourceBackdrop))]
    [TestCase("en-US", "parent", typeof(DrawableGroup))]
    [TestCase("en-US", "null", typeof(DrawableGroup))]
    [TestCase("en-US", "mask", typeof(GeometryShape))]
    [TestCase("en-US", "matte", typeof(GeometryShape))]
    [TestCase("en-US", "green screen", typeof(ChromaKey))]
    [TestCase("en-US", "pixelate", typeof(MosaicEffect))]
    [TestCase("en-US", "precomp", typeof(SceneDrawable))]
    [TestCase("en-US", "remap", typeof(DrawableTimeController))]
    [TestCase("en-US", "wiggle", typeof(ShakeEffect))]
    [TestCase("en-US", "posterize", typeof(SteppedMotion))]
    [TestCase("en-US", "spill", typeof(ChromaKey))]
    [TestCase("en-US", "deform", typeof(Puppet))]
    [TestCase("en-US", "perspective", typeof(CornerPin))]
    [TestCase("en-US", "four-point", typeof(CornerPin))]
    [TestCase("en-US", "CC Power Pin", typeof(CornerPin))]
    [TestCase("en-US", "animator", typeof(DelayAnimationEffect))]
    [TestCase("en-US", "range animator", typeof(RangeAnimatorEffect))]
    [TestCase("en-US", "fade", typeof(OpacityEffect))]
    [TestCase("ja-JP", "調整レイヤー", typeof(SourceBackdrop))]
    [TestCase("ja-JP", "親", typeof(DrawableGroup))]
    [TestCase("ja-JP", "ヌル", typeof(DrawableGroup))]
    [TestCase("ja-JP", "adjustment", typeof(SourceBackdrop))]
    [TestCase("ja-JP", "parent", typeof(DrawableGroup))]
    [TestCase("ja-JP", "null", typeof(DrawableGroup))]
    [TestCase("ja-JP", "トラックマット", typeof(GeometryShape))]
    [TestCase("ja-JP", "グリーンバック", typeof(ChromaKey))]
    [TestCase("ja-JP", "ポスタリゼーション時間", typeof(SteppedMotion))]
    [TestCase("ja-JP", "posterize", typeof(SteppedMotion))]
    [TestCase("ja-JP", "スピル除去", typeof(ChromaKey))]
    [TestCase("ja-JP", "パペットピン", typeof(Puppet))]
    [TestCase("ja-JP", "4点", typeof(CornerPin))]
    [TestCase("ja-JP", "パース", typeof(CornerPin))]
    [TestCase("ja-JP", "テキストアニメーター", typeof(DelayAnimationEffect))]
    [TestCase("ja-JP", "範囲アニメーター", typeof(RangeAnimatorEffect))]
    [TestCase("ja-JP", "reverberation", typeof(ReverbEffect))]
    [TestCase("pl", "ambience", typeof(ReverbEffect))]
    [TestCase("es", "capa de ajuste", typeof(SourceBackdrop))]
    [TestCase("es", "adjustment", typeof(SourceBackdrop))]
    [TestCase("es", "spill", typeof(ChromaKey))]
    [TestCase("es", "perspectiva", typeof(CornerPin))]
    [TestCase("ko-KR", "조정 레이어", typeof(SourceBackdrop))]
    [TestCase("ko-KR", "adjustment", typeof(SourceBackdrop))]
    [TestCase("ko-KR", "posterize", typeof(SteppedMotion))]
    [TestCase("ko-KR", "원근", typeof(CornerPin))]
    [TestCase("zh-CN", "调整图层", typeof(SourceBackdrop))]
    [TestCase("zh-CN", "adjustment", typeof(SourceBackdrop))]
    [TestCase("zh-CN", "deform", typeof(Puppet))]
    [TestCase("zh-CN", "四点变形", typeof(CornerPin))]
    public void Built_in_items_are_searchable_by_terms_from_other_editors(string cultureName, string query, Type expectedType)
    {
        CultureInfo previousCulture = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(cultureName);
            LibraryRegistrar.RegisterAll(_library);
            using var viewModel = new LibraryTabViewModel(TestShell.FontManager, _library, TestShell.Configuration.EditorConfig);

            viewModel.SearchText.Value = query;

            IEnumerable<Type> resultTypes = Found(viewModel)
                .SelectMany(entry => entry.Item.TryDragDrop())
                .Select(binding => binding.Item2);
            Assert.That(resultTypes, Has.Member(expectedType));
        }
        finally
        {
            CultureInfo.CurrentUICulture = previousCulture;
        }
    }

    [AvaloniaTest]
    public void Every_built_in_item_has_a_description()
    {
        LibraryRegistrar.RegisterAll(_library);
        LibraryItemViewModel[] items = RegisteredItems().ToArray();

        Assert.That(items, Is.Not.Empty);
        Assert.That(items.Where(item => string.IsNullOrWhiteSpace(item.Description)).Select(item => item.FullDisplayName),
            Is.Empty, "Built-in items missing a description");
    }

    [AvaloniaTest, SetUICulture("en-US")]
    public void The_English_library_and_type_metadata_share_title_case_names()
    {
        LibraryRegistrar.RegisterAll(_library);
        (Type Type, string Name)[] names =
        [
            (typeof(ChromaKey), "Chroma Key"),
            (typeof(ColorKey), "Color Key"),
            (typeof(LumaKey), "Luma Key"),
            (typeof(LightRays), "Light Rays"),
            (typeof(MeshWarp), "Mesh Warp"),
            (typeof(MotionBlur), "Motion Blur"),
            (typeof(RangeAnimatorEffect), "Range Animator"),
            (typeof(RoundedRectShape), "Rounded Rectangle"),
            (typeof(PartsSplitEffect), "Split by Parts"),
            (typeof(SplitEffect), "Split Equally"),
            (typeof(WaveRefraction), "Wave Refraction"),
            (typeof(DrawableTimeController), "Time Controller"),
        ];

        Assert.Multiple(() =>
        {
            foreach ((Type type, string name) in names)
            {
                AssertLibraryAndTypeName(type, name);
            }

            IEnumerable<string> libraryNames = RegisteredItems().Select(item => item.DisplayName);
            Assert.That(libraryNames, Is.SupersetOf(new[]
            {
                "Node Graph (Video)", "Node Graph (Effect)",
                "Scene Reference (Video)", "Scene Reference (Audio)",
            }));
        });
    }

    [AvaloniaTest]
    [TestCase("en-US", "3D", "Luma to Alpha", "Sound", "Geometry", "Pen")]
    [TestCase("ja-JP", "3D", "輝度を透明度に変換", "サウンド", "ジオメトリ", "ペン")]
    public void The_library_localizes_the_3D_group_luma_color_and_item_types(
        string cultureName, string groupName, string lumaColor, string sound, string geometry, string pen)
    {
        CultureInfo previousCulture = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(cultureName);
            LibraryRegistrar.RegisterAll(_library);
            _library.RegisterGroup(GraphicsStrings.LibraryGroup3D, group => group.Add<LateItem>(LateFormat, LateName));
            using var viewModel = new LibraryTabViewModel(TestShell.FontManager, _library, TestShell.Configuration.EditorConfig);
            LibrarySection group = Elements(viewModel).Single(section => section.Title == groupName);

            Assert.Multiple(() =>
            {
                Assert.That(group.Items.Select(entry => entry.DisplayName), Has.Member(GraphicsStrings.Scene3D));
                Assert.That(group.Items.Select(entry => entry.DisplayName), Has.Member(LateName));
                AssertLibraryAndTypeName(typeof(LumaColor), lumaColor);
                Assert.That(TypeLabel(KnownLibraryItemFormats.Sound), Is.EqualTo(sound));
                Assert.That(TypeLabel(KnownLibraryItemFormats.Geometry), Is.EqualTo(geometry));
                Assert.That(TypeLabel(KnownLibraryItemFormats.Pen), Is.EqualTo(pen));
            });
        }
        finally
        {
            CultureInfo.CurrentUICulture = previousCulture;
        }

        static string? TypeLabel(string format) => LibraryItemViewModel
            .CreateFromLibraryItem(new SingleTypeLibraryItem(format, typeof(LateItem), LateName)).Type;
    }

    // What the library has registered, outside its groups and inside them.
    private IEnumerable<LibraryItemViewModel> RegisteredItems()
    {
        return Walk(_library.Items.Select(item => LibraryItemViewModel.CreateFromLibraryItem(item)));

        static IEnumerable<LibraryItemViewModel> Walk(IEnumerable<LibraryItemViewModel> items)
            => items.SelectMany(item => item.Data is GroupLibraryItem ? Walk(item.Children) : [item]);
    }

    private static CoreList<LibrarySection> Elements(LibraryTabViewModel viewModel)
        => viewModel.Kinds[(int)LibraryKind.Elements].Sections;

    private static IEnumerable<LibraryEntryViewModel> Found(LibraryTabViewModel viewModel)
        => viewModel.SearchResults.SelectMany(section => section.Items);

    private void AssertLibraryAndTypeName(Type type, string name)
    {
        LibraryItemViewModel item = RegisteredItems().Single(item =>
            item.TryDragDrop().Any(binding => binding.Item2 == type));
        Assert.That(item.DisplayName, Is.EqualTo(name), $"Library name for {type.Name}");
        Assert.That(type.GetCustomAttribute<DisplayAttribute>()?.GetName(), Is.EqualTo(name),
            $"Type display name for {type.Name}");
    }

    [AvaloniaTest]
    public async Task DipToWhite_is_omitted_from_the_library_and_default_picker()
    {
        LibraryRegistrar.RegisterAll(_library);
        var picker = new SelectLibraryItemDialogViewModel(TestShell.FontManager, _library,
            KnownLibraryItemFormats.ClipTransition, typeof(ClipTransition));
        try
        {
            await picker.SearchTask;
            HeadlessTestHelpers.Settle();

            IReadOnlySet<Type> registered = _library.GetTypesFromFormat(KnownLibraryItemFormats.ClipTransition);
            Type[] choices = picker.Items.Select(item => ((SingleTypeLibraryItem)item.UserData).ImplementationType).ToArray();
            Assert.Multiple(() =>
            {
                Assert.That(registered.Select(type => type.FullName),
                    Does.Not.Contain("Beutl.Graphics.Transitions.DipToWhiteTransition"));
                Assert.That(registered, Does.Contain(typeof(DipToColorTransition)));
                Assert.That(picker.ShowAll.Value, Is.False);
                Assert.That(choices, Is.EquivalentTo(registered));
            });
        }
        finally
        {
            picker.ReleaseThumbnails();
        }
    }

    // A format of its own, so that no other part of the app picks up the item while it is registered.
    private const string LateFormat = "Beutl.HeadlessUITests.LateItem";

    // One word that no built-in item contains, since a search matches any of its words.
    private const string LateName = "Xyzzy";

    private const string LateGroupName = "Xyzzy group";

    [AvaloniaTest]
    public void An_item_registered_after_the_tab_opens_is_listed_until_its_type_unloads()
    {
        _library.Register<EarlierItem>(LateFormat, "Earlier");
        using var viewModel = new LibraryTabViewModel(TestShell.FontManager, _library, TestShell.Configuration.EditorConfig);
        LibraryKindViewModel elements = viewModel.Kinds[(int)LibraryKind.Elements];
        LibraryEntryViewModel[] before = [.. elements.Entries];
        try
        {
            _library.Register<LateItem>(LateFormat, LateName);
            Dispatcher.UIThread.RunJobs();

            Assert.Multiple(() =>
            {
                Assert.That(elements.Entries.Last().DisplayName, Is.EqualTo(LateName));
                Assert.That(elements.Entries.Take(before.Length), Is.EqualTo(before),
                    "the entries already listed are kept with their pictures");
            });
        }
        finally
        {
            TypeUnloadNotifier.NotifyUnloading([typeof(LateItem)]);
            Dispatcher.UIThread.RunJobs();
        }

        Assert.That(elements.Entries, Is.EqualTo(before));
    }

    [AvaloniaTest]
    public void A_node_registered_after_the_tab_opens_is_listed_until_its_type_unloads()
    {
        using var viewModel = new LibraryTabViewModel(TestShell.FontManager, _library, TestShell.Configuration.EditorConfig);
        LibraryItemViewModel[] before = [.. viewModel.Nodes];
        try
        {
            GraphNodeRegistry.RegisterNode<LateNode>(LateName);
            Dispatcher.UIThread.RunJobs();

            LibraryItemViewModel added = viewModel.Nodes.Last();
            Assert.Multiple(() =>
            {
                Assert.That(added.DisplayName, Is.EqualTo(LateName));
                Assert.That(viewModel.Nodes.Take(before.Length), Is.EqualTo(before),
                    "the nodes already listed keep their view models, so their nodes in the tree stay expanded");
            });
        }
        finally
        {
            TypeUnloadNotifier.NotifyUnloading([typeof(LateNode)]);
            Dispatcher.UIThread.RunJobs();
        }

        Assert.That(viewModel.Nodes, Is.EqualTo(before));
    }

    [AvaloniaTest]
    public void A_node_registered_into_a_group_goes_with_its_type()
    {
        using var viewModel = new LibraryTabViewModel(TestShell.FontManager, _library, TestShell.Configuration.EditorConfig);
        LibraryItemViewModel[] before = [.. viewModel.Nodes];
        try
        {
            GraphNodeRegistry.RegisterNodes(LateGroupName).Add<LateNode>(LateName).Register();
            Dispatcher.UIThread.RunJobs();

            LibraryItemViewModel group = viewModel.Nodes.Last();
            Assert.Multiple(() =>
            {
                Assert.That(group.DisplayName, Is.EqualTo(LateGroupName));
                Assert.That(group.Children.Single().DisplayName, Is.EqualTo(LateName));
            });

            GraphNodeRegistry.RegisterNodes(LateGroupName).Add<LateSecondNode>(LateGroupName + " second").Register();
            Dispatcher.UIThread.RunJobs();
            Assert.Multiple(() =>
            {
                Assert.That(viewModel.Nodes.Last(), Is.SameAs(group), "the group stays expanded when it grows");
                Assert.That(group.Children, Has.Count.EqualTo(2));
            });
        }
        finally
        {
            TypeUnloadNotifier.NotifyUnloading([typeof(LateNode), typeof(LateSecondNode)]);
            Dispatcher.UIThread.RunJobs();
        }

        Assert.That(viewModel.Nodes, Is.EqualTo(before));
    }

    [AvaloniaTest]
    public void A_node_registered_by_name_keeps_the_built_in_group_view_model()
    {
        using var viewModel = new LibraryTabViewModel(TestShell.FontManager, _library, TestShell.Configuration.EditorConfig);
        const string id = "Beutl.Nodes.ToolsAndValues";
        LibraryItemViewModel group = viewModel.Nodes.Single(item => item.NodeGroupKey?.Id == id);
        try
        {
            GraphNodeRegistry.RegisterNodes(group.DisplayName).Add<LateNode>(LateName).Register();
            Dispatcher.UIThread.RunJobs();

            Assert.Multiple(() =>
            {
                Assert.That(viewModel.Nodes.Single(item => item.NodeGroupKey?.Id == id), Is.SameAs(group));
                Assert.That(group.Children.Select(item => item.DisplayName), Does.Contain(LateName));
            });
        }
        finally
        {
            TypeUnloadNotifier.NotifyUnloading([typeof(LateNode)]);
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaTest]
    public async Task A_search_runs_again_when_a_node_is_registered()
    {
        using var viewModel = new LibraryTabViewModel(TestShell.FontManager, _library, TestShell.Configuration.EditorConfig);
        KeyValuePair<string, LibraryTabDisplayMode>[] modes = viewModel.LibraryTabDisplayModes.ToArray();
        try
        {
            // A search leaves out the tabs that are hidden, as the Nodes tab is by default.
            viewModel.LibraryTabDisplayModes["Nodes"] = LibraryTabDisplayMode.Show;
            viewModel.SearchText.Value = LateName;
            Assert.That(viewModel.SearchResults, Is.Empty);

            GraphNodeRegistry.RegisterNode<LateNode>(LateName);

            await HeadlessTestHelpers.WaitUntilAsync(() => Found(viewModel).Any(entry => entry.DisplayName == LateName));
        }
        finally
        {
            foreach (KeyValuePair<string, LibraryTabDisplayMode> mode in modes)
                viewModel.LibraryTabDisplayModes[mode.Key] = mode.Value;
            TypeUnloadNotifier.NotifyUnloading([typeof(LateNode)]);
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaTest]
    public void An_item_registered_into_a_group_goes_with_its_type()
    {
        using var viewModel = new LibraryTabViewModel(TestShell.FontManager, _library, TestShell.Configuration.EditorConfig);
        LibrarySection[] before = [.. Elements(viewModel)];
        try
        {
            _library.RegisterGroup(LateGroupName, group => group.Add<LateItem>(LateFormat, LateName));
            Dispatcher.UIThread.RunJobs();

            LibrarySection group = Elements(viewModel).Last();
            Assert.Multiple(() =>
            {
                Assert.That(group.Title, Is.EqualTo(LateGroupName));
                Assert.That(group.Items.Select(entry => entry.DisplayName), Is.EqualTo(new[] { LateName }));
            });
        }
        finally
        {
            TypeUnloadNotifier.NotifyUnloading([typeof(LateItem)]);
            Dispatcher.UIThread.RunJobs();
        }

        Assert.That(Elements(viewModel), Is.EqualTo(before), "unloading the type empties the group, so its category goes too");
    }

    [AvaloniaTest]
    public async Task A_search_runs_again_when_an_item_is_registered()
    {
        using var viewModel = new LibraryTabViewModel(TestShell.FontManager, _library, TestShell.Configuration.EditorConfig);
        viewModel.SearchText.Value = LateName;
        Assert.That(viewModel.SearchResults, Is.Empty);
        try
        {
            _library.Register<LateItem>(LateFormat, LateName);

            await HeadlessTestHelpers.WaitUntilAsync(() => Found(viewModel).Any(entry => entry.DisplayName == LateName));
        }
        finally
        {
            TypeUnloadNotifier.NotifyUnloading([typeof(LateItem)]);
            Dispatcher.UIThread.RunJobs();
        }
    }

    private sealed class LateItem;

    private sealed class EarlierItem;
}

internal sealed partial class LateNode : GraphNode;

internal sealed partial class LateSecondNode : GraphNode;

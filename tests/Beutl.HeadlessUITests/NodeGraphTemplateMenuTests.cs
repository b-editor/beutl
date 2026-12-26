using Avalonia.Controls;
using Avalonia.Controls.PanAndZoom;
using Avalonia.Headless.NUnit;
using Beutl.Editor.Components.NodeGraphTab.ViewModels;
using Beutl.Editor.Components.NodeGraphTab.Views;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.Language;
using Beutl.NodeGraph;
using Beutl.NodeGraph.Nodes.Utilities;
using Beutl.Testing.Headless;
using FluentAvalonia.UI.Controls;
using Moq;

namespace Beutl.HeadlessUITests;

[TestFixture]
public class NodeGraphTemplateMenuTests
{
    [AvaloniaTest]
    public void AGroupSavedAsATemplateCanBeAddedFromTheCanvasMenuAndUndone()
    {
        string directory = Path.Combine(Path.GetTempPath(), $"beutl-node-templates-{Guid.NewGuid():N}");
        try
        {
            var graph = new GraphModel();
            var group = new Beutl.NodeGraph.Nodes.Group.GroupNode();
            group.Group.Value.Nodes.Add(new TimeNode());
            graph.Nodes.Add(group);
            var sequence = new Beutl.Editor.OperationSequenceGenerator();
            using var history = new Beutl.Editor.HistoryManager(sequence);
            using var observer = new Beutl.Editor.Observers.CoreObjectOperationObserver(null, graph, sequence);
            history.Subscribe(observer);
            Mock<IEditorContext> editor = CreateEditor();
            editor
                .Setup(x => x.GetService(typeof(INodeGraphMutationService)))
                .Returns(new NodeGraphMutationService(history));
            using var vm = new NodeGraphViewModel(graph, editor.Object)
            {
                Templates = new Beutl.NodeGraph.Nodes.Group.GroupNodeTemplates(directory),
            };
            var view = new NodeGraphView { DataContext = vm };
            var window = new Window
            {
                Content = view,
                Width = 800,
                Height = 550,
            };
            try
            {
                window.Show();
                HeadlessTestHelpers.Render(3);
                GraphNodeViewModel groupVm = vm.Nodes.Single();
                Assert.That(groupVm.IsGroup, Is.True);
                Assert.That(groupVm.SaveAsTemplate("Time kit"), Is.Not.Null);

                ZoomBorder zoom = view.FindControl<ZoomBorder>("zoomBorder")!;
                FAMenuFlyout menu = (FAMenuFlyout)zoom.ContextFlyout!;
                menu.ShowAt(zoom);
                HeadlessTestHelpers.Render(3);
                FAMenuFlyoutSubItem templates = menu
                    .Items.OfType<FAMenuFlyoutSubItem>()
                    .Single(item => Equals(item.Text, NodeGraphStrings.Template_Templates));
                FAMenuFlyoutItem entry = templates.Items.Cast<FAMenuFlyoutItem>().Single();
                Assert.That(entry.Text, Is.EqualTo("Time kit"));
                entry.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(FAMenuFlyoutItem.ClickEvent));
                menu.Hide();

                Assert.That(graph.Nodes.OfType<Beutl.NodeGraph.Nodes.Group.GroupNode>().Count(), Is.EqualTo(2));
                AssertEachCopyHasItsOwnNode(graph);

                history.Undo();
                Assert.That(graph.Nodes, Has.Count.EqualTo(1), "Adding a template is undoable.");
            }
            finally
            {
                window.Close();
            }
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    private static void AssertEachCopyHasItsOwnNode(GraphModel graph)
    {
        var inner = graph
            .Nodes.OfType<Beutl.NodeGraph.Nodes.Group.GroupNode>()
            .Select(g => g.Group.Value.Nodes.OfType<TimeNode>().Single().Id.Value)
            .ToArray();
        Assert.That(inner.Distinct().Count(), Is.EqualTo(2));
    }

    [AvaloniaTest]
    public void ATemplateThatCannotBeReadIsReportedUntilOneIsAdded()
    {
        string directory = Path.Combine(Path.GetTempPath(), $"beutl-node-templates-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(directory);
            string path = Path.Combine(directory, "Broken.json");
            File.WriteAllText(path, "[]");
            using var history = new Beutl.Editor.HistoryManager(new Beutl.Editor.OperationSequenceGenerator());
            Mock<IEditorContext> editor = NodeGraphTestContext.Create(
                new NodeGraphMutationService(history),
                player: true
            );
            using var vm = new NodeGraphViewModel(new GraphModel(), editor.Object)
            {
                Templates = new Beutl.NodeGraph.Nodes.Group.GroupNodeTemplates(directory),
            };

            Assert.That(vm.AddTemplate(vm.Templates.List().Single(), default), Is.False);
            Assert.That(vm.TemplateError.Value, Is.EqualTo(NodeGraphStrings.Template_LoadFailed));

            Beutl.NodeGraph.Nodes.Group.GroupNodeTemplate? readable = vm.Templates.Save(
                new Beutl.NodeGraph.Nodes.Group.GroupNode(),
                "Readable"
            );
            Assert.That(vm.AddTemplate(readable!, default), Is.True);
            Assert.That(vm.TemplateError.Value, Is.Null, "The message goes once a template is added.");
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    private static Mock<IEditorContext> CreateEditor() => NodeGraphTestContext.Create(player: true);
}

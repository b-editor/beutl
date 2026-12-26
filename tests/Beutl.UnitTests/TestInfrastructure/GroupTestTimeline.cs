using Beutl.Editor;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Shapes;
using Beutl.ProjectSystem;

namespace Beutl.UnitTests.TestInfrastructure;

/// <summary>
/// A scene whose elements have names, written as text: <c>name@row start-end</c> in seconds, and a group with the rows
/// it holds, <c>name@row+rows start-end</c>. Elements come in the order of their rows, then of their starts.
/// </summary>
public sealed class GroupTestTimeline : IDisposable
{
    private readonly SceneHistoryHarness _harness = new("beutl_groups", MediaTime.Zero, MediaTime.FromSeconds(60));

    public GroupTestTimeline(string elements)
    {
        foreach (string element in elements.Split(',', StringSplitOptions.TrimEntries))
            Add(element);
        History.Commit("Setup");
    }

    public Scene Scene => _harness.Scene;

    public HistoryManager History => _harness.History;

    public Element this[string name] => Scene.Children.Single(element => element.Name.Value == name);

    public Element[] this[params string[] names] => [.. names.Select(name => this[name])];

    public int RowsOf(string group) => this[group].Objects.OfType<PortalObject>().Single().Count.Value;

    public Element Add(string text, EngineObject? content = null)
    {
        string[] parts = text.Split(['@', ' ', '-']);
        string[] rows = parts[1].Split('+');
        MediaTime start = Seconds(parts[2]);
        Element element = _harness.AddElement(start, Seconds(parts[3]) - start, int.Parse(rows[0]));
        element.Name.Value = parts[0];
        element.AddObject(content ?? (rows.Length > 1 ? new DrawableGroup() : new RectShape()));
        if (rows.Length > 1)
            element.Objects.OfType<PortalObject>().Single().Count.Value = int.Parse(rows[1]);
        return element;
    }

    public override string ToString() =>
        string.Join(
            ", ",
            Scene
                .Children.OrderBy(element => element.ZIndex.Value)
                .ThenBy(element => element.Start.Value)
                .Select(element =>
                    $"{element.Name.Value}@{element.ZIndex.Value}{Rows(element)} "
                    + FormattableString.Invariant(
                        $"{element.Start.Value.ToSeconds():0.##}-{element.Range.End.ToSeconds():0.##}"
                    )
                )
        );

    private static string Rows(Element element) =>
        element.Objects.OfType<PortalObject>().FirstOrDefault() is { } portal ? $"+{portal.Count.Value}" : "";

    private static MediaTime Seconds(string text) =>
        MediaTime.FromSeconds(double.Parse(text, System.Globalization.CultureInfo.InvariantCulture));

    public void Dispose() => _harness.Dispose();
}

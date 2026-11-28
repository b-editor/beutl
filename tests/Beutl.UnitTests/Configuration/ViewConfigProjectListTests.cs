using System.Text.Json.Nodes;
using Beutl.Configuration;
using Beutl.Serialization;

using NUnit.Framework;

namespace Beutl.UnitTests.Configuration;

[TestFixture]
public class ViewConfigProjectListTests
{
    [Test]
    public void The_project_list_starts_closed()
    {
        Assert.That(new ViewConfig().IsProjectListExpanded.Value, Is.False);
    }

    [Test]
    public void An_opened_project_list_stays_open_after_a_round_trip()
    {
        var source = new ViewConfig();
        source.IsProjectListExpanded.Value = true;

        JsonObject json = CoreSerializer.SerializeToJsonObject(source);
        var restored = new ViewConfig();
        CoreSerializer.PopulateFromJsonObject(restored, json);

        Assert.That(restored.IsProjectListExpanded.Value, Is.True);
    }
}

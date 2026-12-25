using Beutl.Services;

namespace Beutl.HeadlessUITests;

public class ProjectNamingTests
{
    [TestCase("夏祭りの告知動画を15秒で作って。TikTokに載せます。", "夏祭りの告知動画を15秒で作って")]
    [TestCase("Make a 15-second teaser. It goes on TikTok.", "Make a 15-second teaser")]
    [TestCase("Make a teaser. Add music! It goes on TikTok.", "Make a teaser")]
    [TestCase("Cut v2.5 of the trailer", "Cut v2.5 of the trailer")]
    [TestCase("# Summer teaser\n\nShow the fireworks last.", "Summer teaser")]
    [TestCase("Compare A/B: which one? The first.", "Compare A_B_ which one")]
    [TestCase("Make a calm explainer about how the new night buses run through the old town", "Make a calm explainer about how the new")]
    [TestCase("Aux. Show the conference logo.", "_Aux")]
    [TestCase("hello", null)]
    public void A_project_is_named_after_the_first_sentence(string text, string? expected)
        => Assert.That(ProjectNaming.FromText(text), Is.EqualTo(expected));

    [Test]
    public void A_name_that_is_taken_gets_a_number()
    {
        using var folder = new TemporaryDirectory();
        Assert.That(ProjectNaming.FindFree(folder.Path, "Teaser", CancellationToken.None), Is.EqualTo("Teaser"));

        Directory.CreateDirectory(Path.Combine(folder.Path, "Teaser"));
        Directory.CreateDirectory(Path.Combine(folder.Path, "Project1"));
        Assert.Multiple(() =>
        {
            Assert.That(ProjectNaming.FindFree(folder.Path, "Teaser", CancellationToken.None), Is.EqualTo("Teaser 2"));
            Assert.That(ProjectNaming.FindFree(folder.Path, "hello", CancellationToken.None), Is.EqualTo("Project2"));
        });

        File.WriteAllText(Path.Combine(folder.Path, "Teaser 2"), "");
        File.WriteAllText(Path.Combine(folder.Path, "Project2"), "");
        Assert.Multiple(() =>
        {
            Assert.That(ProjectNaming.FindFree(folder.Path, "Teaser", CancellationToken.None), Is.EqualTo("Teaser 3"));
            Assert.That(ProjectNaming.FindFree(folder.Path, "hello", CancellationToken.None), Is.EqualTo("Project3"));
        });
    }
}

using Beutl.Composition;
using Beutl.Media.Source;

namespace Beutl.UnitTests.Engine.Html;

/// <summary>
/// The pages and frames that are kept for a clip are named by the revision of its file, so a revision names the state of the
/// file, and not the resource that reads it.
/// </summary>
[TestFixture]
public sealed class HtmlSourceRevisionTests
{
    private string _folder = null!;
    private string _file = null!;

    [SetUp]
    public void SetUp()
    {
        _folder = Path.Combine(Path.GetTempPath(), "beutl-html-rev-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_folder);
        _file = Path.Combine(_folder, "index.html");
        File.WriteAllText(_file, "<html>first</html>");
    }

    [TearDown]
    public void TearDown() => Directory.Delete(_folder, recursive: true);

    private static HtmlSource.Resource Make(HtmlSource source) => (HtmlSource.Resource)source.ToResource(CompositionContext.Default);

    private void Edit()
    {
        File.WriteAllText(_file, "<html>edited, and longer</html>");
        File.SetLastWriteTimeUtc(_file, DateTime.UtcNow.AddMinutes(5));
    }

    [Test]
    public void Resources_that_show_the_same_file_in_the_same_state_have_the_same_revision()
    {
        using HtmlSource.Resource first = Make(HtmlSource.Open(_file));
        using HtmlSource.Resource second = Make(HtmlSource.Open(_file));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first.Revision, Is.Not.Zero);
            Assert.That(second.Revision, Is.EqualTo(first.Revision), "Clips of one file share its page.");
        }
    }

    [Test]
    public void A_resource_made_after_the_file_was_edited_does_not_take_the_revision_of_one_made_before()
    {
        using HtmlSource.Resource before = Make(HtmlSource.Open(_file));
        Edit();
        using HtmlSource.Resource after = Make(HtmlSource.Open(_file));

        Assert.That(after.Revision, Is.Not.EqualTo(before.Revision), "It would take the page of before the edit as its own.");
    }

    [Test]
    public void A_resource_that_was_made_before_the_edit_takes_the_new_revision_when_it_is_reconciled()
    {
        HtmlSource source = HtmlSource.Open(_file);
        using HtmlSource.Resource resource = Make(source);
        long before = resource.Revision;
        Edit();

        bool bumped = false;
        resource.Reconcile(source, CompositionContext.Default, ref bumped);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(resource.Revision, Is.Not.EqualTo(before));
            Assert.That(bumped, Is.True);
        }
    }

    // A page that is shown as it was before an edit is another page than the file, also where the file is gone (#6846).
    [TestCase(true)]
    [TestCase(false)]
    public void A_text_in_place_of_the_file_has_a_revision_of_its_own(bool isThere)
    {
        string text = File.ReadAllText(_file), other = text + " ";
        using HtmlSource.Resource file = Make(HtmlSource.Open(_file));
        if (!isThere) File.Delete(_file);
        HtmlSource source = HtmlSource.Open(_file);
        source.Text = text;
        using HtmlSource.Resource first = Make(source);
        using HtmlSource.Resource second = Make(source);
        long before = first.Revision;

        source.Text = other;
        bool bumped = false;
        first.Reconcile(source, CompositionContext.Default, ref bumped);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(file.Revision, Is.Positive);
            Assert.That(before, Is.Negative, "No number of a file.");
            Assert.That(second.Revision, Is.EqualTo(before), "Clips of one text share its page.");
            Assert.That((bumped, first.Revision), Is.Not.EqualTo((true, before)));
            Assert.That(first.Revision, Is.Negative);
            Assert.That((first.IsOffline, second.Text, first.Text), Is.EqualTo((false, text, other)));
        }
    }

    [Test]
    public void A_reload_gives_every_resource_of_the_file_one_new_revision()
    {
        HtmlSource first = HtmlSource.Open(_file);
        HtmlSource second = HtmlSource.Open(_file);
        using HtmlSource.Resource a = Make(first);
        using HtmlSource.Resource b = Make(second);
        long before = a.Revision;

        first.InvalidateResourceCache();
        bool bumped = false;
        a.Reconcile(first, CompositionContext.Default, ref bumped);
        b.Reconcile(second, CompositionContext.Default, ref bumped);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(a.Revision, Is.Not.EqualTo(before));
            Assert.That(b.Revision, Is.EqualTo(a.Revision), "A reload of the file is a reload for every clip that shows it.");
        }
    }

    [Test]
    public void A_resource_that_is_reconciled_again_without_a_change_keeps_its_revision()
    {
        HtmlSource source = HtmlSource.Open(_file);
        using HtmlSource.Resource resource = Make(source);
        long before = resource.Revision;

        bool bumped = false;
        resource.Reconcile(source, CompositionContext.Default, ref bumped);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(resource.Revision, Is.EqualTo(before));
            Assert.That(bumped, Is.False);
        }
    }
}

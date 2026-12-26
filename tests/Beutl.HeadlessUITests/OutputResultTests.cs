using System.Text.Json.Nodes;
using Beutl.Editor.Components.OutputTab;

namespace Beutl.HeadlessUITests;

[TestFixture]
public sealed class OutputResultTests
{
    private static readonly DateTimeOffset s_at = new DateTimeOffset(2026, 12, 26, 23, 59, 58, TimeSpan.FromHours(9)).AddTicks(1234567);

    [Test]
    public void A_result_with_everything_comes_back_as_it_was_saved([Values] bool finished, [Values] bool folderAtFault)
    {
        foreach (OutputEnd end in Enum.GetValues<OutputEnd>())
        {
            var result = new OutputResult(
                end, s_at, new TimeSpan(1, 2, 3, 4, 567), finished ? "/videos/out.mp4" : "C:\\videos\\out.mp4", 5_000_000_000)
            {
                Error = "There is not enough free space for the file.",
                Detail = "No space left on device",
                IsFolderAtFault = folderAtFault,
            };

            OutputResult? loaded = SaveAndLoad(result);

            Assert.That(loaded, Is.EqualTo(result), end.ToString());
            Assert.That(loaded!.At.Offset, Is.EqualTo(s_at.Offset));
        }
    }

    [TestCase("Finished")]
    [TestCase("Stopped")]
    [TestCase("Failed")]
    public void A_result_with_nothing_more_comes_back_as_it_was_saved(string name)
    {
        var result = new OutputResult(Enum.Parse<OutputEnd>(name), s_at, TimeSpan.FromSeconds(1.5));

        Assert.That(SaveAndLoad(result), Is.EqualTo(result));
    }

    [TestCase("null")]
    [TestCase("\"Finished\"")]
    [TestCase("{}")]
    [TestCase("""{"At":"2026-12-26T12:00:00+09:00","Took":"00:00:01"}""")]
    [TestCase("""{"End":"Aborted","At":"2026-12-26T12:00:00+09:00","Took":"00:00:01"}""")]
    [TestCase("""{"End":"Finished","Took":"00:00:01"}""")]
    [TestCase("""{"End":"Finished","At":"yesterday","Took":"00:00:01"}""")]
    [TestCase("""{"End":"Finished","At":"2026-12-26T12:00:00+09:00"}""")]
    [TestCase("""{"End":"Finished","At":"2026-12-26T12:00:00+09:00","Took":"1s"}""")]
    [TestCase("""{"End":"Finished","At":5,"Took":"00:00:01"}""")]
    public void What_cannot_be_read_counts_as_never_run(string json)
    {
        Assert.That(OutputResult.FromJson(JsonNode.Parse(json)), Is.Null);
    }

    [Test]
    [SetUICulture("en-US")]
    public void A_failure_over_the_folder_is_told_in_words_of_the_user()
    {
        Assert.Multiple(() =>
        {
            AssertDescribed(new UnauthorizedAccessException(), "Beutl may not write to this folder.");
            AssertDescribed(new DirectoryNotFoundException(), "The folder does not exist.");
        });
    }

    [Test]
    [SetUICulture("en-US")]
    public void A_full_disk_is_told_by_the_code_of_the_system()
    {
        int[] codes = OperatingSystem.IsWindows()
            ? [unchecked((int)0x80070070), unchecked((int)0x80070027)]
            : [28];

        Assert.Multiple(() =>
        {
            foreach (int code in codes)
                AssertDescribed(new IOException("write failed", code), "There is not enough free space for the file.");
        });
    }

    [Test]
    public void Another_failure_keeps_its_own_words()
    {
        Exception[] failures =
        [
            new IOException("sharing violation"),
            new IOException("other system", OperatingSystem.IsWindows() ? 28 : unchecked((int)0x80070070)),
            new FileNotFoundException(),
            new InvalidOperationException { HResult = 28 },
        ];

        Assert.Multiple(() =>
        {
            foreach (Exception failure in failures)
            {
                Assert.That(OutputFailureText.Describe(failure), Is.Null, failure.Message);
                Assert.That(OutputFailureText.IsFolderAtFault(failure), Is.False, failure.Message);
            }
        });
    }

    private static OutputResult? SaveAndLoad(OutputResult result)
        => OutputResult.FromJson(JsonNode.Parse(result.ToJson().ToJsonString()));

    private static void AssertDescribed(Exception failure, string text)
    {
        Assert.That(OutputFailureText.Describe(failure), Is.EqualTo(text));
        Assert.That(OutputFailureText.IsFolderAtFault(failure), Is.True);
    }
}

using System.Security.Cryptography;
using Beutl.RemoteControl;
using Beutl.Services.ComputerExports;

namespace Beutl.HeadlessUITests.ComputerExports;

[TestFixture]
public sealed class ContentHashesTests
{
    private string _folder = null!;
    private string _cache = null!;

    [SetUp]
    public void SetUp()
    {
        _folder = Directory.CreateTempSubdirectory("beutl-hashes-").FullName;
        _cache = Path.Combine(_folder, "cache", "hashes.json");
    }

    [TearDown]
    public void TearDown() => Directory.Delete(_folder, recursive: true);

    private static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)));

    [Test]
    public async Task A_file_is_not_read_again_until_it_changes()
    {
        string file = Path.Combine(_folder, "写真.png");
        File.WriteAllText(file, "one");
        var hashes = new ContentHashes(_cache);
        Assert.That(hashes.Find(file), Is.Null);
        var one = new RemoteContent(Hash("one"), 3);
        Assert.That(await hashes.GetAsync(file, CancellationToken.None), Is.EqualTo(one));
        hashes.Save();

        // Beutl is started again.
        hashes = new ContentHashes(_cache);
        Assert.That(hashes.Find(file), Is.EqualTo(one));

        // Other contents of the same size.
        DateTime before = File.GetLastWriteTimeUtc(file);
        File.WriteAllText(file, "two");
        File.SetLastWriteTimeUtc(file, before.AddSeconds(1));
        Assert.That(hashes.Find(file), Is.Null);
        Assert.That(await hashes.GetAsync(file, CancellationToken.None), Is.EqualTo(new RemoteContent(Hash("two"), 3)));

        File.Delete(file);
        Assert.That(hashes.Find(file), Is.Null);
    }

    [Test]
    public async Task A_cache_that_cannot_be_read_is_made_anew()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_cache)!);
        File.WriteAllText(_cache, "{\"broken\":");
        string file = Path.Combine(_folder, "file");
        File.WriteAllText(file, "one");
        var hashes = new ContentHashes(_cache);
        Assert.That(hashes.Find(file), Is.Null);

        await hashes.GetAsync(file, CancellationToken.None);
        hashes.Save();

        Assert.That(new ContentHashes(_cache).Find(file)?.Sha256, Is.EqualTo(Hash("one")));
    }
}

using Beutl.Services.AI;

namespace Beutl.HeadlessUITests;

[TestFixture]
public sealed class AgentGenerationRecoveryTests
{
    private string _root = null!;

    [SetUp]
    public void SetUp()
    {
        _root = Path.Combine(Path.GetTempPath(), "Beutl.HeadlessUITests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    // A requestKey can only recover a request of its app session. Files from attempts older than
    // the retention are removed before a new attempt is written, while recent files stay (#4930).
    [Test]
    public void DeletesRecoveryFilesOlderThanTheRetentionAndKeepsRecentOnes()
    {
        string storePath = Path.Combine(_root, "ai-request-recovery.json");
        string directory = Path.Combine(_root, "agent-generations");
        Directory.CreateDirectory(directory);
        string oldFingerprint = Path.Combine(directory, "old.fingerprint");
        string oldKey = Path.Combine(directory, "old.key");
        string recentFingerprint = Path.Combine(directory, "recent.fingerprint");
        string recentKey = Path.Combine(directory, "recent.key");
        string unrelated = Path.Combine(directory, "notes.txt");
        foreach (string path in new[] { oldFingerprint, oldKey, recentFingerprint, recentKey, unrelated })
            File.WriteAllText(path, "value");

        DateTime old = DateTime.UtcNow - AgentGenerationRecovery.Retention - TimeSpan.FromDays(1);
        DateTime recent = DateTime.UtcNow - AgentGenerationRecovery.Retention + TimeSpan.FromDays(1);
        foreach (string path in new[] { oldFingerprint, oldKey })
            File.SetLastWriteTimeUtc(path, old);
        foreach (string path in new[] { recentFingerprint, recentKey })
            File.SetLastWriteTimeUtc(path, recent);

        bool matched = AgentGenerationRecovery.MatchesOrSave(
            storePath, "current-seed", "image.generate", ["a prompt"]);
        AgentGenerationRecovery.SaveServiceKey(storePath, "current-seed", "service-key");

        Assert.Multiple(() =>
        {
            Assert.That(matched, Is.True, "the current attempt is saved and matches itself");
            Assert.That(File.Exists(oldFingerprint), Is.False);
            Assert.That(File.Exists(oldKey), Is.False);
            Assert.That(File.Exists(recentFingerprint), Is.True);
            Assert.That(File.Exists(recentKey), Is.True);
            Assert.That(File.Exists(unrelated), Is.True, "only recovery files are removed");
            Assert.That(Directory.EnumerateFiles(directory, "*.fingerprint"), Has.Exactly(2).Items);
            Assert.That(Directory.EnumerateFiles(directory, "*.key"), Has.Exactly(2).Items);
        });
    }
}

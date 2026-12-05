using Beutl.Api.Services;
using Beutl.Editor.Components.AiWorkspaceTab.Services;
using Beutl.NodeGraph.Generative;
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
        string oldTemp = Path.Combine(directory, "old.tmp");
        string recentTemp = Path.Combine(directory, "recent.tmp");
        string unrelated = Path.Combine(directory, "notes.txt");
        foreach (string path in new[]
                 {
                     oldFingerprint, oldKey, recentFingerprint, recentKey, oldTemp, recentTemp, unrelated
                 })
        {
            File.WriteAllText(path, "value");
        }

        DateTime old = DateTime.UtcNow - AgentGenerationRecovery.Retention - TimeSpan.FromDays(1);
        DateTime recent = DateTime.UtcNow - AgentGenerationRecovery.Retention + TimeSpan.FromDays(1);
        foreach (string path in new[] { oldFingerprint, oldKey, oldTemp })
            File.SetLastWriteTimeUtc(path, old);
        foreach (string path in new[] { recentFingerprint, recentKey, recentTemp })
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
            Assert.That(File.Exists(oldTemp), Is.False, "expired temporary recovery files are removed");
            Assert.That(File.Exists(recentTemp), Is.True);
            Assert.That(File.Exists(unrelated), Is.True, "only recovery files are removed");
            Assert.That(Directory.EnumerateFiles(directory, "*.fingerprint"), Has.Exactly(2).Items);
            Assert.That(Directory.EnumerateFiles(directory, "*.key"), Has.Exactly(2).Items);
        });
    }

    // A key in active use must not expire just because the app session lasted longer than the retention.
    [Test]
    public void MatchingAKeyRefreshesItsRetention()
    {
        string storePath = Path.Combine(_root, "ai-request-recovery.json");
        string directory = Path.Combine(_root, "agent-generations");
        Assert.That(AgentGenerationRecovery.MatchesOrSave(
            storePath, "active-seed", "image.generate", ["a prompt"]), Is.True);

        string path = Directory.EnumerateFiles(directory, "*.fingerprint").Single();
        File.SetLastWriteTimeUtc(
            path, DateTime.UtcNow - AgentGenerationRecovery.Retention + TimeSpan.FromDays(1));

        Assert.That(AgentGenerationRecovery.MatchesOrSave(
            storePath, "active-seed", "image.generate", ["a prompt"]), Is.True);
        Assert.That(File.GetLastWriteTimeUtc(path), Is.GreaterThan(DateTime.UtcNow - TimeSpan.FromMinutes(1)));
    }

    // Looking up a pending job is a use too: the key must not expire while the job still runs.
    [Test]
    public void LookingUpAPendingAttemptRefreshesTheKey()
    {
        var store = new FileAiRequestKeyMap(Path.Combine(_root, "recovery"));
        var identity = new AiAuthenticatedRequestIdentity("account", User: null);
        using var context = new AiRequestRecoveryContext(store, () => identity);
        Assert.That(
            store.GetOrAdd("account", "image.generate", "lookup-seed", null, () => "service-key").Attempt.Key,
            Is.EqualTo("service-key"));
        Assert.That(AgentGenerationRecovery.MatchesOrSave(
            store.StoragePath, "lookup-seed", "image.generate", ["a prompt"]), Is.True);
        AgentGenerationRecovery.SaveServiceKey(store.StoragePath, "lookup-seed", "service-key");

        string keyPath = Path.Combine(_root, "recovery", "agent-generations",
            GenerativeFingerprint.Combine(["lookup-seed"]) + ".key");
        File.SetLastWriteTimeUtc(
            keyPath, DateTime.UtcNow - AgentGenerationRecovery.Retention + TimeSpan.FromDays(1));

        Assert.That(
            AgentGenerationRecovery.FindAttempt(context, "account", "image.generate", "lookup-seed")?.Key,
            Is.EqualTo("service-key"));
        Assert.That(File.GetLastWriteTimeUtc(keyPath), Is.GreaterThan(DateTime.UtcNow - TimeSpan.FromMinutes(1)));
    }
}

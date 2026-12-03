using System.Diagnostics;
using Beutl.Configuration;

using NUnit.Framework;

namespace Beutl.UnitTests.Configuration;

// The lock two Beutl instances on one home take around a read and replacement of a settings file (#5090). What a
// save does without it is in GlobalConfigurationMergeTests and DefaultPreferencesTests.
[TestFixture]
public class ConfigurationFileLockTests
{
    private string _directory = null!;

    private string FilePath => Path.Combine(_directory, "settings.json");

    [SetUp]
    public void SetUp() => _directory = Directory.CreateTempSubdirectory("configuration-lock-").FullName;

    [TearDown]
    public void TearDown() => Directory.Delete(_directory, recursive: true);

    [Test]
    public void A_lock_another_holds_is_taken_once_it_is_released()
    {
        FileStream held = ConfigurationFileLock.TryAcquire(FilePath)!;
        // Read before the release is scheduled, so that a taken lock always shows the wait.
        long started = Stopwatch.GetTimestamp();
        Task release = Task.Run(async () =>
        {
            await Task.Delay(200);
            held.Dispose();
        });

        using FileStream? taken = ConfigurationFileLock.TryAcquire(FilePath);
        TimeSpan waited = Stopwatch.GetElapsedTime(started);
        release.Wait();

        Assert.Multiple(() =>
        {
            Assert.That(taken, Is.Not.Null);
            Assert.That(waited, Is.GreaterThan(TimeSpan.FromMilliseconds(100)), "it waited for the release");
        });
    }

    [Test]
    public void A_lock_another_holds_for_the_whole_wait_is_not_taken()
    {
        using FileStream? held = ConfigurationFileLock.TryAcquire(FilePath);

        long started = Stopwatch.GetTimestamp();
        using FileStream? taken = ConfigurationFileLock.TryAcquire(FilePath);
        TimeSpan waited = Stopwatch.GetElapsedTime(started);

        Assert.Multiple(() =>
        {
            Assert.That(held, Is.Not.Null);
            Assert.That(taken, Is.Null);
            Assert.That(waited, Is.GreaterThanOrEqualTo(ConfigurationFileLock.WaitLimit));
        });
    }
}

using Beutl.Api.Services;
using Beutl.Services.StartupTasks;
using Microsoft.Extensions.Logging.Abstractions;

namespace Beutl.HeadlessUITests;

// Development builds load at startup without the sideload prompt, unless Beutl starts without extensions after a crash
// (b-editor/beutl#5386).
[TestFixture]
public sealed class LoadDevelopmentExtensionTaskTests
{
    [Test]
    public async Task Development_builds_load_without_asking()
    {
        var package = new LocalPackage { Name = "DevProbe" };
        var loaded = new List<LocalPackage>();
        var task = CreateTask([package], restricted: false, loaded.Add, _ => { });

        await task.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.That(loaded, Is.EqualTo(new[] { package }));
    }

    [Test]
    public async Task The_restricted_mode_after_a_crash_loads_none()
    {
        var loaded = new List<LocalPackage>();
        var task = CreateTask([new LocalPackage { Name = "DevProbe" }], restricted: true, loaded.Add, _ => { });

        await task.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.That(loaded, Is.Empty);
    }

    [Test]
    public async Task A_build_that_fails_is_reported_and_the_others_load()
    {
        var broken = new LocalPackage { Name = "Broken" };
        var working = new LocalPackage { Name = "Working" };
        var loaded = new List<LocalPackage>();
        IReadOnlyList<(LocalPackage, Exception)>? shown = null;
        var task = CreateTask(
            [broken, working],
            restricted: false,
            package =>
            {
                if (package == broken)
                    throw new InvalidOperationException("Broken build.");
                loaded.Add(package);
            },
            failures => shown = failures
        );

        await task.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Multiple(() =>
        {
            Assert.That(loaded, Is.EqualTo(new[] { working }));
            Assert.That(shown?.Select(failure => failure.Item1), Is.EqualTo(new[] { broken }));
        });
    }

    private static LoadDevelopmentExtensionTask CreateTask(
        IReadOnlyList<LocalPackage> packages,
        bool restricted,
        Action<LocalPackage> load,
        Action<IReadOnlyList<(LocalPackage, Exception)>> showFailures
    ) =>
        new(
            () => packages,
            package => new PreparedPackage(package, [], null, []),
            () => Task.CompletedTask,
            prepared => load(prepared.Package),
            () => Task.FromResult(restricted),
            showFailures,
            NullLogger.Instance
        );
}

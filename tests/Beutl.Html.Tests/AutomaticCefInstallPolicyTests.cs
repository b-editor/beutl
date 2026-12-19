using System.Net;

namespace Beutl.Html.Tests;

/// <summary>What the headless host does when a page needs CEF: it downloads it once, for everybody, and says what happened.</summary>
[TestFixture]
[NonParallelizable]
public sealed class AutomaticCefInstallPolicyTests
{
    private string _home = null!;
    private byte[] _payload = null!;
    private CefDistribution _distribution = null!;
    private string? _overridden;

    [SetUp]
    public void SetUp()
    {
        _home = Path.Combine(Path.GetTempPath(), "bt-cef-policy-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_home);
        _payload = new byte[1024 * 1024 + 5];
        new Random(5772).NextBytes(_payload);
        _distribution = CefInstallerTests.Distribution(_payload);
        // A developer's override would make the policy refuse to download.
        _overridden = Environment.GetEnvironmentVariable(CefInstallation.OverrideVariable);
        Environment.SetEnvironmentVariable(CefInstallation.OverrideVariable, null);
    }

    [TearDown]
    public void TearDown()
    {
        Environment.SetEnvironmentVariable(CefInstallation.OverrideVariable, _overridden);
        Directory.Delete(_home, recursive: true);
    }

    private AutomaticCefInstallPolicy CreatePolicy(Func<HttpRequestMessage, HttpResponseMessage> respond)
    {
        // CefInstaller.IsSupported is about the machine; the installer here is a fake one for a distribution of its own.
        return new AutomaticCefInstallPolicy(() => new CefInstaller(
            _home,
            _distribution,
            () => new HttpClient(new CefInstallerTests.StubHandler(respond)),
            CefInstallerTests.ExtractFakeDistribution));
    }

    [Test]
    public void A_missing_build_is_downloaded_for_all_who_ask_and_said_so_once()
    {
        if (!CefInstaller.IsSupported)
        {
            Assert.Ignore("CEF is not offered for this operating system and processor, so the policy has nothing to download.");
        }

        int requests = 0;
        AutomaticCefInstallPolicy policy = CreatePolicy(_ =>
        {
            Interlocked.Increment(ref requests);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(_payload) };
        });

        bool[] results = new bool[4];
        Parallel.For(0, 4, i => results[i] = policy.TryEnsureInstalled(CancellationToken.None, out _));
        string? summary = policy.TakeInstallSummary();
        string? again = policy.TakeInstallSummary();
        bool later = policy.TryEnsureInstalled(CancellationToken.None, out string? laterFailure);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(results, Is.All.True);
            Assert.That(requests, Is.EqualTo(1), "One download served every page that asked.");
            Assert.That(summary, Does.Contain("downloaded").And.Contain("MB"));
            Assert.That(again, Is.Null, "It is said once.");
            Assert.That(later, Is.True);
            Assert.That(laterFailure, Is.Null);
            Assert.That(policy.TakeInstallSummary(), Is.Null, "A build that was there already is not a download.");
        }
    }

    [Test]
    public void A_failed_download_is_the_reason_and_is_not_tried_again_for_a_while()
    {
        if (!CefInstaller.IsSupported)
        {
            Assert.Ignore("CEF is not offered for this operating system and processor, so the policy has nothing to download.");
        }

        int requests = 0;
        AutomaticCefInstallPolicy policy = CreatePolicy(_ =>
        {
            requests++;
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        });

        bool first = policy.TryEnsureInstalled(CancellationToken.None, out string? firstFailure);
        int afterFirst = requests;
        bool second = policy.TryEnsureInstalled(CancellationToken.None, out string? secondFailure);
        int afterSecond = requests;
        policy.RetryDelay = TimeSpan.Zero;
        bool third = policy.TryEnsureInstalled(CancellationToken.None, out _);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first, Is.False);
            Assert.That(firstFailure, Does.Contain("could not be downloaded"));
            Assert.That(second, Is.False);
            Assert.That(secondFailure, Is.EqualTo(firstFailure));
            Assert.That(afterSecond, Is.EqualTo(afterFirst), "A page asking again a moment later did not start another download.");
            Assert.That(third, Is.False);
            Assert.That(requests, Is.GreaterThan(afterSecond), "After the delay it is tried again.");
            Assert.That(policy.TakeInstallSummary(), Is.Null);
        }
    }

    [Test]
    public void A_folder_named_by_the_override_is_never_downloaded_over()
    {
        Environment.SetEnvironmentVariable(CefInstallation.OverrideVariable, Path.Combine(_home, "somewhere"));
        AutomaticCefInstallPolicy policy = CreatePolicy(_ => throw new InvalidOperationException("no request is made"));

        bool installed = policy.TryEnsureInstalled(CancellationToken.None, out string? failure);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(installed, Is.False);
            Assert.That(failure, Does.Contain(CefInstallation.OverrideVariable));
        }
    }
}

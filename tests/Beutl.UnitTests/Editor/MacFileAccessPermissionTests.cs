using Beutl.Editor.Components.Helpers;
using Beutl.Language;
using Beutl.Services;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.Editor;

public sealed class MacFileAccessPermissionTests
{
    [Test]
    public void Ignores_exceptions_that_are_not_file_access_denials()
    {
        Assert.That(MacFileAccessPermission.IsDenied(new InvalidOperationException()), Is.False);
    }

    [Test]
    public void Recognizes_access_denied_on_macOS()
    {
        if (!OperatingSystem.IsMacOS())
            Assert.Ignore("macOS only");

        Assert.That(MacFileAccessPermission.IsDenied(new UnauthorizedAccessException()), Is.True);
        Assert.That(
            MacFileAccessPermission.IsDenied(new IOException("wrapper", new UnauthorizedAccessException())),
            Is.True);
    }

    [Test]
    public void Recognizes_EPERM_reported_as_an_IO_error_on_macOS()
    {
        if (!OperatingSystem.IsMacOS())
            Assert.Ignore("macOS only");

        Assert.That(MacFileAccessPermission.IsDenied(new IOException("Operation not permitted")), Is.True);
        Assert.That(MacFileAccessPermission.IsDenied(new IOException("Permission denied")), Is.True);
    }

    [Test]
    public void Shows_the_Full_Disk_Access_guidance_on_macOS()
    {
        if (!OperatingSystem.IsMacOS())
            Assert.Ignore("macOS only");

        using var notifications = new NotificationCapture();
        Assert.That(
            MacFileAccessPermission.TryShow(notifications, new UnauthorizedAccessException()),
            Is.True);

        Notification notification = notifications.All.Single();
        Assert.That(notification.Type, Is.EqualTo(NotificationType.Error));
        Assert.That(notification.Title, Is.EqualTo(MessageStrings.FileAccessDenied));
        Assert.That(notification.Message, Is.EqualTo(MessageStrings.FileAccessDeniedMac));
        Assert.That(notification.Actions, Has.Count.EqualTo(1));
        Assert.That(notification.Actions![0].Text, Is.EqualTo(Strings.OpenFullDiskAccessSettings));
    }

    [Test]
    public void Leaves_other_failures_to_the_caller()
    {
        using var notifications = new NotificationCapture();
        Assert.That(MacFileAccessPermission.TryShow(notifications, new InvalidOperationException()), Is.False);
        Assert.That(notifications.All, Is.Empty);
    }
}

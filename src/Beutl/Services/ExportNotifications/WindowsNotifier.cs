using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using System.Runtime.Versioning;
using System.Xml.Linq;
using Beutl.Logging;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;

namespace Beutl.Services.ExportNotifications;

// Windows: toasts. The projection of the Windows Runtime would add 25 MB to Beutl, so the few interfaces that they need are declared
// here. An app without a package is known by an ID in the registry, which has its name and its icon. Clicks are heard while Beutl
// runs; one on a toast of an earlier start does nothing.
[SupportedOSPlatform("windows")]
[ExcludeFromCodeCoverage(Justification = "The Windows Runtime is on Windows only; CI collects coverage on Linux.")]
internal sealed partial class WindowsNotifier : ISystemNotifier
{
    private const string AppId = "net.beditor.beutl";
    private const string ButtonArgument = "button";
    // Those that the action center still shows. Letting go of one would end its clicks.
    private const int MaxKept = 20;

    private readonly ILogger _logger = Log.CreateLogger<WindowsNotifier>();
    private readonly object _sync = new();
    private readonly Queue<(IToastNotification Toast, ActivatedHandler Handler)> _shown = [];
    private IToastNotifier? _notifier;

    public event Action<SystemNotificationClick>? Clicked;

    // Nobody is asked here.
    public Task PrepareAsync() => Task.CompletedTask;

    public Task<bool> IsTurnedOffAsync() => Task.Run(() =>
    {
        Marshal.ThrowExceptionForHR(GetNotifier().GetSetting(out int setting));
        // NotificationSetting.Enabled.
        return setting != 0;
    });

    public void OpenSettings() => Process.Start(new ProcessStartInfo("ms-settings:notifications") { UseShellExecute = true })?.Dispose();

    public Task ShowAsync(SystemNotification notification) => Task.Run(() =>
    {
        IToastNotifier notifier = GetNotifier();
        var document = Activate<IXmlDocumentIO>("Windows.Data.Xml.Dom.XmlDocument");
        using (var xml = new HString(CreateXml(notification))) Marshal.ThrowExceptionForHR(document.LoadXml(xml.Value));

        var factory = GetFactory<IToastNotificationFactory>("Windows.UI.Notifications.ToastNotification");
        Marshal.ThrowExceptionForHR(factory.CreateToastNotification((IXmlDocument)document, out IToastNotification toast));
        var handler = new ActivatedHandler(argument =>
        {
            try
            {
                Clicked?.Invoke(new SystemNotificationClick(notification.Id, argument == ButtonArgument));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "A click on a notification was lost.");
            }
        });
        Marshal.ThrowExceptionForHR(toast.AddActivated(handler, out _));
        lock (_sync)
        {
            _shown.Enqueue((toast, handler));
            if (_shown.Count > MaxKept) _shown.Dequeue();
        }

        Marshal.ThrowExceptionForHR(notifier.Show(toast));
    });

    // https://learn.microsoft.com/windows/apps/design/shell/tiles-and-notifications/toast-schema
    internal static string CreateXml(SystemNotification notification)
    {
        var binding = new XElement("binding", new XAttribute("template", "ToastGeneric"),
            new XElement("text", notification.Title), new XElement("text", notification.Body));
        if (notification.Picture is { } picture)
            binding.Add(new XElement("image", new XAttribute("placement", "appLogoOverride"), new XAttribute("src", new Uri(picture).AbsoluteUri)));
        var toast = new XElement("toast", new XAttribute("launch", "open"), new XElement("visual", binding));
        if (notification.Button is { } button)
        {
            toast.Add(new XElement("actions", new XElement("action",
                new XAttribute("content", button), new XAttribute("arguments", ButtonArgument), new XAttribute("activationType", "foreground"))));
        }

        return toast.ToString(SaveOptions.DisableFormatting);
    }

    private IToastNotifier GetNotifier()
    {
        lock (_sync)
        {
            if (_notifier is not null) return _notifier;

            using (RegistryKey key = Registry.CurrentUser.CreateSubKey(@"Software\Classes\AppUserModelId\" + AppId))
            {
                key.SetValue("DisplayName", "Beutl");
                string icon = Path.Combine(AppContext.BaseDirectory, "AppIcons", "logo-notification.png");
                if (File.Exists(icon)) key.SetValue("IconUri", icon);
            }

            var statics = GetFactory<IToastNotificationManagerStatics>("Windows.UI.Notifications.ToastNotificationManager");
            using var id = new HString(AppId);
            Marshal.ThrowExceptionForHR(statics.CreateToastNotifierWithId(id.Value, out IToastNotifier notifier));
            return _notifier = notifier;
        }
    }

    private static unsafe T Activate<T>(string type)
        where T : class
    {
        using var name = new HString(type);
        Marshal.ThrowExceptionForHR(RoActivateInstance(name.Value, out nint instance));
        return Take<T>(instance);
    }

    private static T GetFactory<T>(string type)
        where T : class
    {
        using var name = new HString(type);
        Marshal.ThrowExceptionForHR(RoGetActivationFactory(name.Value, typeof(T).GUID, out nint factory));
        return Take<T>(factory);
    }

    private static T Take<T>(nint pointer)
        where T : class
    {
        try
        {
            return (T)s_wrappers.GetOrCreateObjectForComInstance(pointer, CreateObjectFlags.None);
        }
        finally
        {
            Marshal.Release(pointer);
        }
    }

    private static readonly StrategyBasedComWrappers s_wrappers = new();

    // Task.Run has threads of the pool, which are in the multithreaded apartment by themselves.
    [LibraryImport("combase.dll")]
    private static partial int RoActivateInstance(nint type, out nint instance);

    [LibraryImport("combase.dll")]
    private static partial int RoGetActivationFactory(nint type, in Guid id, out nint factory);

    [LibraryImport("combase.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int WindowsCreateString(string source, int length, out nint value);

    [LibraryImport("combase.dll")]
    private static partial int WindowsDeleteString(nint value);

    [LibraryImport("combase.dll")]
    private static partial nint WindowsGetStringRawBuffer(nint value, out int length);

    private readonly struct HString : IDisposable
    {
        public HString(string text)
        {
            Marshal.ThrowExceptionForHR(WindowsCreateString(text, text.Length, out nint value));
            Value = value;
        }

        public nint Value { get; }

        public void Dispose() => _ = WindowsDeleteString(Value);
    }

    // The three methods that every interface of the Windows Runtime begins with. Nothing here calls them.
    [GeneratedComInterface]
    [Guid("AF86E2E0-B12D-4C6A-9C5A-D7AA65101E90")]
    internal partial interface IInspectable
    {
        [PreserveSig]
        int GetIids(out int count, out nint ids);

        [PreserveSig]
        int GetRuntimeClassName(out nint name);

        [PreserveSig]
        int GetTrustLevel(out int level);
    }

    [GeneratedComInterface]
    [Guid("F7F3A506-1E87-42D6-BCFB-B8C809FA5494")]
    internal partial interface IXmlDocument : IInspectable;

    [GeneratedComInterface]
    [Guid("6CD0E74E-EE65-4489-9EBF-CA43E87BA637")]
    internal partial interface IXmlDocumentIO : IInspectable
    {
        [PreserveSig]
        int LoadXml(nint xml);
    }

    [GeneratedComInterface]
    [Guid("50AC103F-D235-4598-BBEF-98FE4D1A3AD4")]
    internal partial interface IToastNotificationManagerStatics : IInspectable
    {
        [PreserveSig]
        int CreateToastNotifier(out IToastNotifier notifier);

        [PreserveSig]
        int CreateToastNotifierWithId(nint applicationId, out IToastNotifier notifier);
    }

    [GeneratedComInterface]
    [Guid("04124B20-82C6-4229-B109-FD9ED4662B53")]
    internal partial interface IToastNotificationFactory : IInspectable
    {
        [PreserveSig]
        int CreateToastNotification(IXmlDocument content, out IToastNotification toast);
    }

    [GeneratedComInterface]
    [Guid("75927B93-03F3-41EC-91D3-6E5BAC1B38E7")]
    internal partial interface IToastNotifier : IInspectable
    {
        [PreserveSig]
        int Show(IToastNotification toast);

        [PreserveSig]
        int Hide(IToastNotification toast);

        [PreserveSig]
        int GetSetting(out int setting);
    }

    [GeneratedComInterface]
    [Guid("997E2675-059E-4E60-8B06-1760917C8B80")]
    internal partial interface IToastNotification : IInspectable
    {
        [PreserveSig]
        int GetContent(out nint content);

        [PreserveSig]
        int SetExpirationTime(nint time);

        [PreserveSig]
        int GetExpirationTime(out nint time);

        [PreserveSig]
        int AddDismissed(nint handler, out long token);

        [PreserveSig]
        int RemoveDismissed(long token);

        [PreserveSig]
        int AddActivated(IActivatedHandler handler, out long token);
    }

    // TypedEventHandler<ToastNotification, object>.
    [GeneratedComInterface]
    [Guid("AB54DE2D-97D9-5528-B6AD-105AFE156530")]
    internal partial interface IActivatedHandler
    {
        [PreserveSig]
        int Invoke(nint sender, nint arguments);
    }

    [GeneratedComInterface]
    [Guid("E3BF92F3-C197-436F-8265-0625824F8DAC")]
    internal partial interface IToastActivatedEventArgs : IInspectable
    {
        [PreserveSig]
        int GetArguments(out nint value);
    }

    [GeneratedComClass]
    internal sealed partial class ActivatedHandler(Action<string> clicked) : IActivatedHandler
    {
        public int Invoke(nint sender, nint arguments)
        {
            string text = "";
            if (arguments != 0
                && s_wrappers.GetOrCreateObjectForComInstance(arguments, CreateObjectFlags.None) is IToastActivatedEventArgs activated
                && activated.GetArguments(out nint value) >= 0 && value != 0)
            {
                text = Marshal.PtrToStringUni(WindowsGetStringRawBuffer(value, out int length), length);
                _ = WindowsDeleteString(value);
            }

            clicked(text);
            return 0;
        }
    }
}

using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Beutl.Editor.Components.WebBrowserTab;
using Beutl.Logging;
using Microsoft.Extensions.Logging;
using ObjCRuntime = Beutl.Controls.ObjCRuntime;

namespace Beutl.Services.ExportNotifications;

// macOS: UNUserNotificationCenter, which throws in a process that is no app bundle, such as a development build. While Beutl is in
// front the system shows none, as the delegate does not ask for it.
[SupportedOSPlatform("macos")]
[ExcludeFromCodeCoverage(Justification = "UserNotifications interop runs only in an app bundle on macOS; CI collects coverage on Linux.")]
internal sealed unsafe partial class MacOSNotifier : ISystemNotifier
{
    private const string Framework = "/System/Library/Frameworks/UserNotifications.framework/UserNotifications";
    private const string LibObjC = "/usr/lib/libobjc.A.dylib";
    // UNAuthorizationOptionSound and UNAuthorizationOptionAlert.
    private const nint SoundAndAlert = 2 | 4;
    // UNNotificationActionOptionForeground.
    private const nint Foreground = 4;
    private const nint StatusDenied = 1;
    private const string DefaultAction = "com.apple.UNNotificationDefaultActionIdentifier";
    private const string DismissAction = "com.apple.UNNotificationDismissActionIdentifier";

    // The delegate of the center has no state of its own, as there is one center.
    private static MacOSNotifier? s_instance;

    private readonly ILogger _logger = Log.CreateLogger<MacOSNotifier>();
    private readonly string _bundle;
    private readonly nint _center;
    // The system knows the buttons by the categories that were registered together, so each new one goes with those before it.
    private readonly HashSet<(string Button, bool NeedsBeutl)> _buttons = [];
    private readonly object _sync = new();

    private MacOSNotifier(string bundle)
    {
        _bundle = bundle;
        NativeLibrary.Load(Framework);
        _center = ObjCRuntime.Send(ObjCRuntime.GetClass("UNUserNotificationCenter"), ObjCRuntime.Selector("currentNotificationCenter"));
        s_instance = this;
        // Never released: the center holds it weakly, for as long as the process runs.
        nint handler = ObjCRuntime.Send(ObjCRuntime.Send(CreateDelegateClass(), ObjCRuntime.Selector("alloc")), ObjCRuntime.Selector("init"));
        ObjCRuntime.SendVoid(_center, ObjCRuntime.Selector("setDelegate:"), handler);
    }

    public event Action<SystemNotificationClick>? Clicked;

    public static MacOSNotifier? TryCreate() => WithPool(() =>
    {
        nint bundle = ObjCRuntime.Send(ObjCRuntime.GetClass("NSBundle"), ObjCRuntime.Selector("mainBundle"));
        string? id = ObjCRuntime.ToManagedString(ObjCRuntime.Send(bundle, ObjCRuntime.Selector("bundleIdentifier")));
        string? path = ObjCRuntime.ToManagedString(ObjCRuntime.Send(bundle, ObjCRuntime.Selector("bundlePath")));
        return id is not null && path?.EndsWith(".app", StringComparison.OrdinalIgnoreCase) == true ? new MacOSNotifier(id) : null;
    });

    public Task PrepareAsync() => PrepareAsync(SoundAndAlert);

    // The system asks the user once, and answers for them from then on.
    internal Task<bool> PrepareAsync(nint options)
    {
        var granted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        WithBlock((delegate* unmanaged[Cdecl]<nint, byte, nint, void>)&OnAuthorized, granted, block => ObjCRuntime.SendVoid(
            _center, ObjCRuntime.Selector("requestAuthorizationWithOptions:completionHandler:"), options, block));
        return granted.Task;
    }

    public Task<bool> IsTurnedOffAsync()
    {
        var isDenied = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        WithBlock((delegate* unmanaged[Cdecl]<nint, nint, void>)&OnSettings, isDenied, block => ObjCRuntime.SendVoid(
            _center, ObjCRuntime.Selector("getNotificationSettingsWithCompletionHandler:"), block));
        return isDenied.Task;
    }

    public Task ShowAsync(SystemNotification notification)
    {
        var shown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        WithPool(() =>
        {
            nint content = ObjCRuntime.Send(New("UNMutableNotificationContent"), ObjCRuntime.Selector("autorelease"));
            ObjCRuntime.SendVoid(content, ObjCRuntime.Selector("setTitle:"), ObjCRuntime.AutoreleasedString(notification.Title));
            ObjCRuntime.SendVoid(content, ObjCRuntime.Selector("setBody:"), ObjCRuntime.AutoreleasedString(notification.Body));
            // Whether it is heard is up to the settings of the system.
            ObjCRuntime.SendVoid(content, ObjCRuntime.Selector("setSound:"),
                ObjCRuntime.Send(ObjCRuntime.GetClass("UNNotificationSound"), ObjCRuntime.Selector("defaultSound")));
            if (notification.Button is { } button)
                ObjCRuntime.SendVoid(content, ObjCRuntime.Selector("setCategoryIdentifier:"), RegisterButton(button, notification.ButtonNeedsBeutl));
            if (notification.Picture is { } picture && CreateAttachment(picture) is not 0 and var attachment)
                ObjCRuntime.SendVoid(content, ObjCRuntime.Selector("setAttachments:"), ArrayOf([attachment]));

            nint request = ObjCRuntime.Send(
                ObjCRuntime.GetClass("UNNotificationRequest"), ObjCRuntime.Selector("requestWithIdentifier:content:trigger:"),
                ObjCRuntime.AutoreleasedString(notification.Id), content, 0);
            WithBlock((delegate* unmanaged[Cdecl]<nint, nint, void>)&OnShown, shown, block => ObjCRuntime.SendVoid(
                _center, ObjCRuntime.Selector("addNotificationRequest:withCompletionHandler:"), request, block));
            return 0;
        });
        return shown.Task;
    }

    public void OpenSettings()
    {
        var open = new ProcessStartInfo("open") { UseShellExecute = false };
        open.ArgumentList.Add("x-apple.systempreferences:com.apple.Notifications-Settings.extension?id=" + _bundle);
        Process.Start(open)?.Dispose();
    }

    // The name of the category with the button.
    private nint RegisterButton(string button, bool needsBeutl)
    {
        lock (_sync)
        {
            if (_buttons.Add((button, needsBeutl)))
            {
                nint[] categories = [.. _buttons.Select(known => CreateCategory(known.Button, known.NeedsBeutl))];
                nint set = ObjCRuntime.Send(ObjCRuntime.GetClass("NSSet"), ObjCRuntime.Selector("setWithArray:"), ArrayOf(categories));
                ObjCRuntime.SendVoid(_center, ObjCRuntime.Selector("setNotificationCategories:"), set);
            }
        }

        return ObjCRuntime.AutoreleasedString(button);

        static nint CreateCategory(string button, bool needsBeutl)
        {
            nint name = ObjCRuntime.AutoreleasedString(button);
            nint action = ObjCRuntime.Send(
                ObjCRuntime.GetClass("UNNotificationAction"), ObjCRuntime.Selector("actionWithIdentifier:title:options:"),
                name, name, needsBeutl ? Foreground : 0);
            return SendCategory(
                ObjCRuntime.GetClass("UNNotificationCategory"), ObjCRuntime.Selector("categoryWithIdentifier:actions:intentIdentifiers:options:"),
                name, ArrayOf([action]), ArrayOf([]), 0);
        }
    }

    // Zero for a file that the system does not take. It moves the file to a place of its own.
    private nint CreateAttachment(string file)
    {
        nint url = ObjCRuntime.Send(ObjCRuntime.GetClass("NSURL"), ObjCRuntime.Selector("fileURLWithPath:"), ObjCRuntime.AutoreleasedString(file));
        nint error = 0;
        nint attachment = SendCategory(
            ObjCRuntime.GetClass("UNNotificationAttachment"), ObjCRuntime.Selector("attachmentWithIdentifier:URL:options:error:"),
            ObjCRuntime.AutoreleasedString("picture"), url, 0, (nint)(&error));
        if (attachment == 0) _logger.LogInformation("The system took no picture for a notification: {Error}", Describe(error));
        return attachment;
    }

    private static nint New(string type) => ObjCRuntime.Send(ObjCRuntime.Send(ObjCRuntime.GetClass(type), ObjCRuntime.Selector("alloc")), ObjCRuntime.Selector("init"));

    private static nint ArrayOf(ReadOnlySpan<nint> items)
    {
        fixed (nint* first = items)
        {
            return ObjCRuntime.Send(
                ObjCRuntime.GetClass("NSArray"), ObjCRuntime.Selector("arrayWithObjects:count:"), (nint)first, items.Length);
        }
    }

    private static string? Describe(nint error)
        => error == 0 ? null : ObjCRuntime.ToManagedString(ObjCRuntime.Send(error, ObjCRuntime.Selector("localizedDescription")));

    // Hands a block to the system, which calls it once, on a thread of its own.
    private static void WithBlock(void* callback, object state, Action<nint> use)
    {
        nint block = MacOSBlock.CreateBlock((nint)callback, GCHandle.ToIntPtr(GCHandle.Alloc(state)));
        try
        {
            use(block);
        }
        finally
        {
            MacOSBlock.BlockRelease(block);
        }
    }

    private static T TakeState<T>(nint block)
    {
        GCHandle handle = GCHandle.FromIntPtr(MacOSBlock.GetState(block));
        var state = (T)handle.Target!;
        handle.Free();
        return state;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnAuthorized(nint block, byte granted, nint error)
    {
        if (error != 0) s_instance?._logger.LogInformation("The system gives no permission for notifications: {Error}", Describe(error));
        TakeState<TaskCompletionSource<bool>>(block).TrySetResult(granted != 0);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnSettings(nint block, nint settings)
        => TakeState<TaskCompletionSource<bool>>(block).TrySetResult(ObjCRuntime.Send(settings, ObjCRuntime.Selector("authorizationStatus")) == StatusDenied);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnShown(nint block, nint error)
    {
        var shown = TakeState<TaskCompletionSource>(block);
        if (error == 0) shown.TrySetResult();
        else shown.TrySetException(new InvalidOperationException(Describe(error)));
    }

    private static nint CreateDelegateClass()
    {
        nint type = objc_allocateClassPair(ObjCRuntime.GetClass("NSObject"), "BeutlNotificationDelegate", 0);
        class_addMethod(
            type, ObjCRuntime.Selector("userNotificationCenter:didReceiveNotificationResponse:withCompletionHandler:"),
            (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, nint, nint, void>)&OnResponse, "v@:@@@?");
        objc_registerClassPair(type);
        return type;
    }

    // The user has clicked on a notification or on its button.
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnResponse(nint self, nint selector, nint center, nint response, nint completion)
    {
        try
        {
            string? action = ObjCRuntime.ToManagedString(ObjCRuntime.Send(response, ObjCRuntime.Selector("actionIdentifier")));
            nint request = ObjCRuntime.Send(ObjCRuntime.Send(response, ObjCRuntime.Selector("notification")), ObjCRuntime.Selector("request"));
            string? id = ObjCRuntime.ToManagedString(ObjCRuntime.Send(request, ObjCRuntime.Selector("identifier")));
            if (id is not null && action is not (null or DismissAction))
                s_instance?.Clicked?.Invoke(new SystemNotificationClick(id, action != DefaultAction));
        }
        catch (Exception ex)
        {
            s_instance?._logger.LogError(ex, "A click on a notification was lost.");
        }
        finally
        {
            // A block holds what it calls in its fourth field.
            ((delegate* unmanaged[Cdecl]<nint, void>)*(nint*)(completion + 16))(completion);
        }
    }

    // The threads of .NET have no autorelease pool.
    private static T WithPool<T>(Func<T> action)
    {
        nint pool = ObjCRuntime.Send(ObjCRuntime.GetClass("NSAutoreleasePool"), ObjCRuntime.Selector("new"));
        try
        {
            return action();
        }
        finally
        {
            ObjCRuntime.SendVoid(pool, ObjCRuntime.Selector("drain"));
        }
    }

    [LibraryImport(LibObjC, EntryPoint = "objc_msgSend")]
    private static partial nint SendCategory(nint receiver, nint selector, nint first, nint second, nint third, nint fourth);

    [LibraryImport(LibObjC, StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint objc_allocateClassPair(nint superclass, string name, nuint extraBytes);

    [LibraryImport(LibObjC)]
    private static partial void objc_registerClassPair(nint type);

    [LibraryImport(LibObjC, StringMarshalling = StringMarshalling.Utf8)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static partial bool class_addMethod(nint type, nint selector, nint implementation, string types);
}

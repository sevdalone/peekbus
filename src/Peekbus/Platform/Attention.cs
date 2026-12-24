using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using Avalonia.Controls;

namespace Peekbus.Platform;

internal static partial class Attention
{
    private const string ObjectiveC = "/usr/lib/libobjc.A.dylib";
    private const nint BounceOnce = 10;
    private const uint FlashUntilOpened = 0x2 | 0xC;

    public static void Ask(Window window, long count, string text)
    {
        switch (window.TryGetPlatformHandle())
        {
            case { HandleDescriptor: "NSWindow" } when OperatingSystem.IsMacOS():
                Badge(count.ToString("N0", System.Globalization.CultureInfo.InvariantCulture));
                Send(App(), Selector("requestUserAttention:"), BounceOnce);
                break;
            case { HandleDescriptor: "HWND" } handle when OperatingSystem.IsWindows():
                var flash = new Flash { Size = (uint)Marshal.SizeOf<Flash>(), Window = handle.Handle, Flags = FlashUntilOpened, Count = uint.MaxValue };
                FlashWindowEx(ref flash);
                break;
            case { HandleDescriptor: "XID" } when OperatingSystem.IsLinux():
                Notify(text);
                break;
        }
    }

    public static void Clear(Window window)
    {
        if (OperatingSystem.IsMacOS() && window.TryGetPlatformHandle() is { HandleDescriptor: "NSWindow" }) Badge("");
    }

    private static void Notify(string text)
    {
        var start = new ProcessStartInfo("notify-send") { UseShellExecute = false };
        foreach (var argument in new[] { "--app-name=Peekbus", "--", "Peekbus", WebUtility.HtmlEncode(text) }) start.ArgumentList.Add(argument);
        try
        {
            using var sent = Process.Start(start);
        }
        catch (Win32Exception)
        {
        }
    }

    private static void Badge(string label) =>
        Send(Send(App(), Selector("dockTile")), Selector("setBadgeLabel:"), Send(Class("NSString"), Selector("stringWithUTF8String:"), label));

    private static nint App() => Send(Class("NSApplication"), Selector("sharedApplication"));

    [StructLayout(LayoutKind.Sequential)]
    private struct Flash
    {
        public uint Size;
        public nint Window;
        public uint Flags;
        public uint Count;
        public uint Timeout;
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool FlashWindowEx(ref Flash flash);

    [LibraryImport(ObjectiveC, EntryPoint = "objc_getClass", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint Class(string name);

    [LibraryImport(ObjectiveC, EntryPoint = "sel_registerName", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint Selector(string name);

    [LibraryImport(ObjectiveC, EntryPoint = "objc_msgSend")]
    private static partial nint Send(nint target, nint selector);

    [LibraryImport(ObjectiveC, EntryPoint = "objc_msgSend")]
    private static partial nint Send(nint target, nint selector, nint value);

    [LibraryImport(ObjectiveC, EntryPoint = "objc_msgSend", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint Send(nint target, nint selector, string value);
}

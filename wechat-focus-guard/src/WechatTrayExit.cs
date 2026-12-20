using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

internal static class WechatTrayExit
{
    private const int NameProperty = 30005;
    private const int ClassProperty = 30012;
    private const int Descendants = 4;
    private const int ShowWithoutActivation = 8;
    private const uint CancelMode = 0x001F;
    private const string TrayMenuClass = "Qt51514QWindowPopupSaveBits";
    private static readonly Guid AutomationClass = new Guid("FF48DBA4-60EF-4201-AA87-54103EEF594E");

    // Runs only after a confirmed violation has closed the verified WeChat windows.
    internal static bool TryExit(int expectedMainPid, Func<bool> stillEnabled, bool probe)
    {
        if (expectedMainPid <= 0 || !stillEnabled()) return false;
        try
        {
            using (var process = Process.GetProcessById(expectedMainPid))
            {
                if (process.HasExited || !string.Equals(process.ProcessName, "Weixin", StringComparison.OrdinalIgnoreCase))
                    return false;

                var icon = FindIcon();
                TraceProbe("tray icon", icon != null);
                if (icon == null || !stillEnabled()) return false;

                var visibleBefore = new HashSet<IntPtr>(VisibleWindows(expectedMainPid));
                bool madeVisible = icon.Overflow != IntPtr.Zero && !IsWindowVisible(icon.Overflow);
                IntPtr popup = IntPtr.Zero;
                try
                {
                    if (madeVisible)
                    {
                        if (!ShowWindowAsync(icon.Overflow, ShowWithoutActivation)) return false;
                        for (int attempt = 0; attempt < 5 && !IsWindowVisible(icon.Overflow); attempt++) Thread.Sleep(20);
                    }

                    var contextual = icon.Element as INativeElement3;
                    if (!stillEnabled() || contextual == null) return false;
                    bool opened = contextual.ShowContextMenu() >= 0;
                    TraceProbe("opened", opened);
                    if (!opened) return false;

                    for (int attempt = 0; attempt < 10 && stillEnabled(); attempt++)
                    {
                        popup = FindNewMenu(expectedMainPid, visibleBefore);
                        if (popup != IntPtr.Zero) break;
                        Thread.Sleep(30);
                    }

                    Rectangle client;
                    NativePoint origin;
                    TraceProbe("popup", popup);
                    for (int attempt = 0; attempt < 9 && stillEnabled(); attempt++)
                    {
                        if (GetVisibleMenu(popup, expectedMainPid, out client, out origin)) break;
                        Thread.Sleep(30);
                    }
                    if (!GetVisibleMenu(popup, expectedMainPid, out client, out origin)) return false;
                    TraceProbe("visible client", client);
                    // Qt includes a translucent shadow inside this popup's native client rectangle.
                    // Keep the capture inside the opaque menu panel.
                    int inset = (int)Math.Ceiling(29 * GetDpiForWindow(popup) / 96.0);
                    Rectangle panel = Rectangle.Inflate(client, -inset, -inset);
                    if (inset <= 0 || panel.Width < 32 || panel.Height < 20) return false;
                    if (!HitsPanel(popup, panel, origin)) return false;
                    Rectangle line;
                    using (var image = new Bitmap(panel.Width, panel.Height))
                    {
                        using (var drawing = Graphics.FromImage(image))
                            drawing.CopyFromScreen(origin.X + panel.Left, origin.Y + panel.Top, 0, 0, panel.Size);
#if TRAY_PROBE
                        image.Save(System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "tray-menu-sample.png"));
#endif
                        if (!ReadExitLabel(image, out line)) return false;
                    }
                    TraceProbe("OCR match", line);

                    var point = new NativePoint {
                        X = panel.Left + line.Left + line.Width / 2, Y = panel.Top + line.Top + line.Height / 2
                    };
                    Rectangle currentClient;
                    NativePoint currentOrigin;
                    if (!stillEnabled() || !GetVisibleMenu(popup, expectedMainPid, out currentClient, out currentOrigin) ||
                        currentClient != client || currentOrigin.X != origin.X || currentOrigin.Y != origin.Y ||
                        WindowFromPoint(new NativePoint { X = origin.X + point.X, Y = origin.Y + point.Y }) != popup) return false;
                    if (probe) return true;

                    // Target messages to the verified menu client. The system cursor keeps its position.
                    IntPtr location = new IntPtr((point.Y << 16) | (point.X & 0xFFFF));
                    if (!PostMessage(popup, 0x0200, IntPtr.Zero, location) ||
                        !PostMessage(popup, 0x0201, new IntPtr(1), location) ||
                        !PostMessage(popup, 0x0202, IntPtr.Zero, location)) return false;
                    return process.WaitForExit(2500);
                }
                finally
                {
                    if (IsExpectedMenu(popup, expectedMainPid))
                        PostMessage(popup, CancelMode, IntPtr.Zero, IntPtr.Zero);
                    if (madeVisible && OwnerPid(icon.Overflow) == icon.ShellPid)
                        ShowWindowAsync(icon.Overflow, 0);
                }
            }
        }
        catch (ArgumentException) { }
        catch (InvalidOperationException) { }
        catch (COMException) { }
        catch (System.ComponentModel.Win32Exception) { }
        catch (UnauthorizedAccessException) { }
        return false;
    }

    [Conditional("TRAY_PROBE")]
    private static void TraceProbe(string operation, object result)
    {
        Console.WriteLine(operation + ": " + result);
    }

    private static bool ReadExitLabel(Bitmap image, out Rectangle label)
    {
        // Tighten the OCR crop once to remove background at the rounded edges.
        var inner = Rectangle.Inflate(new Rectangle(Point.Empty, image.Size), -1, -1);
        using (var crop = image.Clone(inner, image.PixelFormat))
        {
            if (TrayMenuText.TryFindExit(crop, out label))
            {
                label.Offset(inner.Location);
                return true;
            }
        }
        return TrayMenuText.TryFindExit(image, out label);
    }

    private static IntPtr FindNewMenu(int pid, HashSet<IntPtr> visibleBefore)
    {
        IntPtr result = IntPtr.Zero;
        foreach (IntPtr window in VisibleWindows(pid))
        {
            if (visibleBefore.Contains(window) || !IsExpectedMenu(window, pid)) continue;
            if (result != IntPtr.Zero) return IntPtr.Zero;
            result = window;
        }
        return result;
    }

    private static bool IsExpectedMenu(IntPtr window, int pid)
    {
        if (window == IntPtr.Zero || OwnerPid(window) != pid || !IsWindowVisible(window)) return false;
        var name = new StringBuilder(96);
        GetClassName(window, name, name.Capacity);
        return name.ToString() == TrayMenuClass;
    }

    private static bool GetVisibleMenu(IntPtr window, int pid, out Rectangle client, out NativePoint origin)
    {
        client = Rectangle.Empty;
        origin = new NativePoint();
        NativeRect rect;
        if (!IsExpectedMenu(window, pid) || !GetClientRect(window, out rect) || !ClientToScreen(window, ref origin))
            return false;
        client = Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom);
        if (client.Width < 32 || client.Width > 480 || client.Height < 20 || client.Height > 600) return false;
        IntPtr center = WindowFromPoint(new NativePoint { X = origin.X + client.Width / 2, Y = origin.Y + client.Height / 2 });
        TraceProbe("menu hit", center + " at " + origin.X + ", " + origin.Y + " size " + client.Size);
        return center == window;
    }

    private static bool HitsPanel(IntPtr popup, Rectangle panel, NativePoint origin)
    {
        return WindowFromPoint(new NativePoint { X = origin.X + panel.Left, Y = origin.Y + panel.Top }) == popup &&
            WindowFromPoint(new NativePoint { X = origin.X + panel.Right - 1, Y = origin.Y + panel.Top }) == popup &&
            WindowFromPoint(new NativePoint { X = origin.X + panel.Left, Y = origin.Y + panel.Bottom - 1 }) == popup &&
            WindowFromPoint(new NativePoint { X = origin.X + panel.Right - 1, Y = origin.Y + panel.Bottom - 1 }) == popup;
    }

    [StructLayout(LayoutKind.Sequential)] private struct NativePoint { internal int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct NativeRect { internal int Left, Top, Right, Bottom; }
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr window, StringBuilder name, int capacity);
    [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr window, out NativeRect rectangle);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(IntPtr window, ref NativePoint point);
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(NativePoint point);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr window);

    private static TrayIcon FindIcon()
    {
        int shellPid = OwnerPid(GetShellWindow());
        if (shellPid == 0) return null;

        var automation = (INativeAutomation)Activator.CreateInstance(Type.GetTypeFromCLSID(AutomationClass));
        var candidates = new List<TrayIcon>();
        IntPtr primaryTray = FindWindow("Shell_TrayWnd", null);
        if (OwnerPid(primaryTray) == shellPid)
        {
            var notificationArea = FindWindowEx(primaryTray, IntPtr.Zero, "TrayNotifyWnd", null);
            FindIcons(automation, primaryTray, IntPtr.Zero, shellPid, true, candidates);
            // A Classic shell displays notification icons inside its own toolbar.
            if (candidates.Count == 0 && OwnerPid(notificationArea) == shellPid)
                FindIcons(automation, notificationArea, IntPtr.Zero, shellPid, false, candidates);
        }

        IntPtr modernOverflow = FindWindow("TopLevelWindowForOverflowXamlIsland", null);
        if (OwnerPid(modernOverflow) == shellPid)
        {
            IntPtr content = FindWindowEx(modernOverflow, IntPtr.Zero,
                "Windows.UI.Composition.DesktopWindowContentBridge", null);
            if (OwnerPid(content) == shellPid)
                FindIcons(automation, content, modernOverflow, shellPid, true, candidates);
        }

        IntPtr classicOverflow = FindWindow("NotifyIconOverflowWindow", null);
        if (OwnerPid(classicOverflow) == shellPid)
        {
            IntPtr toolbar = FindWindowEx(classicOverflow, IntPtr.Zero, "ToolbarWindow32", null);
            if (OwnerPid(toolbar) == shellPid)
                FindIcons(automation, toolbar, classicOverflow, shellPid, false, candidates);
        }
        return candidates.Count == 1 ? candidates[0] : null;
    }

    private static void FindIcons(INativeAutomation automation, IntPtr root, IntPtr overflow, int shellPid,
        bool modern, List<TrayIcon> candidates)
    {
        INativeElement subtree;
        if (automation.ElementFromHandle(root, out subtree) < 0 || subtree == null) return;

        foreach (string name in new[] { "微信", " 微信", "WeChat", " WeChat" })
        {
            INativeCondition condition;
            if (automation.CreatePropertyCondition(NameProperty, name, out condition) < 0) continue;
            if (modern)
            {
                INativeCondition trayClass;
                if (automation.CreatePropertyCondition(ClassProperty, "SystemTray.NormalButton", out trayClass) < 0 ||
                    automation.CreateAndCondition(condition, trayClass, out condition) < 0) continue;
            }

            INativeElementArray matches;
            if (subtree.FindAll(Descendants, condition, out matches) < 0 || matches == null) continue;
            int count;
            if (matches.GetLength(out count) < 0) continue;
            for (int index = 0; index < count; index++)
            {
                INativeElement icon;
                if (matches.GetElement(index, out icon) >= 0 && icon != null)
                    candidates.Add(new TrayIcon(icon, overflow, shellPid));
            }
        }
    }

    private static List<IntPtr> VisibleWindows(int processId)
    {
        var windows = new List<IntPtr>();
        EnumWindows((window, unused) => {
            if (IsWindowVisible(window) && OwnerPid(window) == processId) windows.Add(window);
            return true;
        }, IntPtr.Zero);
        return windows;
    }

    private static int OwnerPid(IntPtr window)
    {
        int processId;
        return window != IntPtr.Zero && GetWindowThreadProcessId(window, out processId) != 0 ? processId : 0;
    }

    private sealed class TrayIcon
    {
        internal readonly INativeElement Element;
        internal readonly IntPtr Overflow;
        internal readonly int ShellPid;

        internal TrayIcon(INativeElement element, IntPtr overflow, int shellPid)
        {
            Element = element;
            Overflow = overflow;
            ShellPid = shellPid;
        }
    }

    // UIAutomationClient.idl defines the native vtable order. Unused members are reserved.
    [ComImport, Guid("30CBE57D-D9D0-452A-AB13-7AC5AC4825EE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface INativeAutomation
    {
        void _VtblGap1_3();
        [PreserveSig] int ElementFromHandle(IntPtr window, out INativeElement element);
        void _VtblGap2_16();
        [PreserveSig] int CreatePropertyCondition(int property, [MarshalAs(UnmanagedType.Struct)] object value,
            out INativeCondition condition);
        void _VtblGap3_1();
        [PreserveSig] int CreateAndCondition(INativeCondition first, INativeCondition second,
            out INativeCondition condition);
    }

    [ComImport, Guid("352FFBA8-0973-437C-A61F-F64CAFD81DF9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface INativeCondition { }

    [ComImport, Guid("14314595-B4BC-4055-95F2-58F2E42C9855"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface INativeElementArray
    {
        [PreserveSig] int GetLength(out int length);
        [PreserveSig] int GetElement(int index, out INativeElement element);
    }

    [ComImport, Guid("D22108AA-8AC5-49A5-837B-37BBB3D7591E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface INativeElement
    {
        void _VtblGap1_3();
        [PreserveSig] int FindAll(int scope, INativeCondition condition, out INativeElementArray elements);
    }

    [ComImport, Guid("8471DF34-AEE0-4A01-A7DE-7DB9AF12C296"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface INativeElement3
    {
        void _VtblGap1_88();
        [PreserveSig] int ShowContextMenu();
    }

    private delegate bool EnumWindowsCallback(IntPtr window, IntPtr parameter);
    [DllImport("user32.dll")] private static extern IntPtr GetShellWindow();
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsCallback callback, IntPtr parameter);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out int processId);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] private static extern bool ShowWindowAsync(IntPtr window, int command);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr window, uint message, IntPtr first, IntPtr second);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindow(string className, string title);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after,
        string className, string title);
}

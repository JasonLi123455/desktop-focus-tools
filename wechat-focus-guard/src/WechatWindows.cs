using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;

internal static class WechatWindows
{
    private const uint WmClose = 0x0010;
    private const uint GaRoot = 2;
    private const string MainClass = "Qt51514QWindowIcon";
    private const string BrowserClass = "Chrome_WidgetWin_0";
    private const string MainImageSuffix = @"\Tencent\Weixin\Weixin.exe";
    private const string TencentSigner = "Tencent Technology (Shenzhen) Company Limited";
    private static readonly string BrowserDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        @"Tencent\xwechat\xplugin\plugins\RadiumWMPF") + Path.DirectorySeparatorChar;
    private static readonly int[] RecheckDelays = { 90, 160, 220 };
    private static readonly Dictionary<string, SignatureCheck> Signatures =
        new Dictionary<string, SignatureCheck>(StringComparer.OrdinalIgnoreCase);

    internal sealed class CloseResult
    {
        internal bool Matched;
        internal bool ArticleClosed;
        internal int MainWindowsClosed;
        internal int MainWindowsRemaining;
        internal int MainProcessId;
    }

    internal static CloseResult CloseWechat(IntPtr articleWindow, int expectedArticlePid,
        Func<bool> stillEnabled, Func<bool> revalidateArticle)
    {
        var result = new CloseResult();
        var article = GetWechatRoot(articleWindow, false);
        if (article == null || article.Pid != expectedArticlePid || !stillEnabled()) return result;
        List<WindowIdentity> mainWindows = FindMainWindows();
        if (!stillEnabled() ||
            !revalidateArticle() || !stillEnabled() || !IsSameWindow(article)) return result;

        result.Matched = true;
        // Closing the verified main windows is independent of whether the article accepts WM_CLOSE.
        RequestClose(article);

        var seenMain = new Dictionary<IntPtr, WindowIdentity>();
        var requests = new Dictionary<IntPtr, int>();
        var mainOwners = new HashSet<int>();
        foreach (int delay in RecheckDelays) {
            if (!stillEnabled()) break;
            foreach (WindowIdentity main in mainWindows) {
                if (!stillEnabled()) break;
                mainOwners.Add(main.Pid);
                if (!IsWindowVisible(main.Handle)) continue;
                seenMain[main.Handle] = main;
                if (main.Handle == article.Handle) continue;

                int count;
                requests.TryGetValue(main.Handle, out count);
                // A second request covers a root still visible after the first dispatch.
                // A disabled root can have a pending modal operation; leave it alone.
                if (count < 2 && RequestClose(main)) requests[main.Handle] = count + 1;
            }
            Thread.Sleep(delay);
            mainWindows = FindMainWindows();
        }

        foreach (WindowIdentity main in mainWindows) {
            mainOwners.Add(main.Pid);
            if (IsWindowVisible(main.Handle)) seenMain[main.Handle] = main;
        }
        if (mainOwners.Count == 1) foreach (int owner in mainOwners) result.MainProcessId = owner;
        foreach (WindowIdentity main in seenMain.Values) {
            if (IsSameWindow(main) && IsWindowVisible(main.Handle)) result.MainWindowsRemaining++;
            else result.MainWindowsClosed++;
        }
        result.ArticleClosed = !IsSameWindow(article) || !IsWindowVisible(article.Handle);
        return result;
    }

    internal static int FindMainProcessId()
    {
        return UniqueOwner(FindMainWindows());
    }

    private static int UniqueOwner(List<WindowIdentity> windows)
    {
        int owner = 0;
        foreach (WindowIdentity window in windows) {
            if (owner != 0 && owner != window.Pid) return 0;
            owner = window.Pid;
        }
        return owner;
    }

    private static List<WindowIdentity> FindMainWindows()
    {
        var windows = new List<WindowIdentity>();
        EnumWindows((handle, unused) => {
            WindowIdentity main = GetWechatRoot(handle, true);
            if (main != null) windows.Add(main);
            return true;
        }, IntPtr.Zero);
        return windows;
    }

    private static WindowIdentity GetWechatRoot(IntPtr window, bool mainOnly)
    {
        if (window == IntPtr.Zero || GetAncestor(window, GaRoot) != window) return null;
        string windowClass = ReadClass(window);
        bool isMain = windowClass == MainClass && IsMainCaption(window);
        if (!isMain && (mainOnly || windowClass != BrowserClass)) return null;

        int pid;
        uint thread = GetWindowThreadProcessId(window, out pid);
        if (thread == 0 || pid <= 0) return null;
        string image = GetProcessImage(pid);
        bool expectedImage = isMain
            ? image.EndsWith(MainImageSuffix, StringComparison.OrdinalIgnoreCase)
            : IsBrowserImage(image);
        if (!expectedImage || !IsSignedByTencent(image)) return null;

        return new WindowIdentity(window, pid, thread, windowClass);
    }

    internal static bool IsBrowserImage(string image)
    {
        if (string.IsNullOrEmpty(image) || !image.StartsWith(BrowserDirectory, StringComparison.OrdinalIgnoreCase))
            return false;

        string relative = image.Substring(BrowserDirectory.Length);
        if (string.Equals(relative, "WeChatAppEx.exe", StringComparison.OrdinalIgnoreCase)) return true;

        // Current releases unpack the signed browser runtime into a versioned directory.
        string[] parts = relative.Split(Path.DirectorySeparatorChar);
        if (parts.Length != 4 || parts[0].Length == 0 ||
            !string.Equals(parts[1], "extracted", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(parts[2], "runtime", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(parts[3], "WeChatAppEx.exe", StringComparison.OrdinalIgnoreCase)) return false;
        foreach (char digit in parts[0]) {
            if (digit < '0' || digit > '9') return false;
        }
        return true;
    }

    private static bool RequestClose(WindowIdentity window)
    {
        if (!IsSameWindow(window) || !IsWindowVisible(window.Handle) || !IsWindowEnabled(window.Handle)) return false;
        return PostMessage(window.Handle, WmClose, IntPtr.Zero, IntPtr.Zero);
    }

    private static bool IsSameWindow(WindowIdentity window)
    {
        int pid;
        uint thread = GetWindowThreadProcessId(window.Handle, out pid);
        return thread == window.Thread && pid == window.Pid && ReadClass(window.Handle) == window.Class;
    }

    private static bool IsMainCaption(IntPtr window)
    {
        var caption = new StringBuilder(32);
        GetWindowText(window, caption, caption.Capacity);
        return caption.ToString() == "微信" || caption.ToString() == "WeChat";
    }

    private static string ReadClass(IntPtr window)
    {
        var name = new StringBuilder(80);
        GetClassName(window, name, name.Capacity);
        return name.ToString();
    }

    private static string GetProcessImage(int pid)
    {
        try {
            using (var process = Process.GetProcessById(pid)) {
                var module = process.MainModule;
                return module == null ? "" : module.FileName;
            }
        } catch (Win32Exception) { return ""; }
        catch (ArgumentException) { return ""; }
        catch (InvalidOperationException) { return ""; }
    }

    internal static bool IsSignedByTencent(string path)
    {
        try {
            var file = new FileInfo(path);
            if (!file.Exists) return false;
            lock (Signatures) {
                SignatureCheck signature;
                if (!Signatures.TryGetValue(file.FullName, out signature) ||
                    signature.Length != file.Length || signature.LastWrite != file.LastWriteTimeUtc) {
                    signature = new SignatureCheck(file.Length, file.LastWriteTimeUtc, VerifyTencentSigner(file.FullName));
                    Signatures[file.FullName] = signature;
                }
                return signature.Trusted;
            }
        } catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
        catch (CryptographicException) { return false; }
    }

    private static bool VerifyTencentSigner(string path)
    {
        using (X509Certificate embedded = X509Certificate.CreateFromSignedFile(path))
        using (var signer = new X509Certificate2(embedded)) {
            if (!string.Equals(signer.GetNameInfo(X509NameType.SimpleName, false), TencentSigner, StringComparison.Ordinal))
                return false;
        }

        var file = new WinTrustFile { Size = (uint)Marshal.SizeOf(typeof(WinTrustFile)), Path = path };
        IntPtr dataPointer = Marshal.AllocHGlobal((int)file.Size);
        Marshal.StructureToPtr(file, dataPointer, false);
        var action = new Guid("00AAC56B-CD44-11D0-8CC2-00C04FC295EE");
        var trust = new WinTrustData {
            Size = (uint)Marshal.SizeOf(typeof(WinTrustData)), UIChoice = 2, UnionChoice = 1,
            File = dataPointer, StateAction = 1, ProviderFlags = 0x00001010 // Cache only, no revocation lookup.
        };
        try {
            return WinVerifyTrust(new IntPtr(-1), ref action, ref trust) == 0;
        } finally {
            trust.StateAction = 2;
            WinVerifyTrust(new IntPtr(-1), ref action, ref trust);
            Marshal.DestroyStructure(dataPointer, typeof(WinTrustFile));
            Marshal.FreeHGlobal(dataPointer);
        }
    }

    private sealed class WindowIdentity
    {
        internal readonly IntPtr Handle;
        internal readonly int Pid;
        internal readonly uint Thread;
        internal readonly string Class;

        internal WindowIdentity(IntPtr handle, int pid, uint thread, string windowClass)
        {
            Handle = handle; Pid = pid; Thread = thread; Class = windowClass;
        }
    }

    private sealed class SignatureCheck
    {
        internal readonly long Length;
        internal readonly DateTime LastWrite;
        internal readonly bool Trusted;

        internal SignatureCheck(long length, DateTime lastWrite, bool trusted)
        {
            Length = length; LastWrite = lastWrite; Trusted = trusted;
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WinTrustFile
    {
        internal uint Size;
        internal string Path;
        internal IntPtr Handle;
        internal IntPtr KnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WinTrustData
    {
        internal uint Size;
        internal IntPtr PolicyCallbackData;
        internal IntPtr ClientData;
        internal uint UIChoice;
        internal uint RevocationChecks;
        internal uint UnionChoice;
        internal IntPtr File;
        internal uint StateAction;
        internal IntPtr StateData;
        internal IntPtr URLReference;
        internal uint ProviderFlags;
        internal uint UIContext;
        internal IntPtr SignatureSettings;
    }

    private delegate bool EnumWindowCallback(IntPtr window, IntPtr argument);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowCallback callback, IntPtr argument);
    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr window, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr window, StringBuilder name, int capacity);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr window, StringBuilder text, int capacity);
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out int processId);
    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")]
    private static extern bool IsWindowEnabled(IntPtr window);
    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern int WinVerifyTrust(IntPtr window, ref Guid action, ref WinTrustData data);
}

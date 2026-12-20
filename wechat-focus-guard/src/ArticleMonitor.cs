using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Automation;

internal enum ContentKind
{
    PublicAccountArticle,
    DiscoverDetail
}

internal sealed class DetectedArticle
{
    internal DetectedArticle(IntPtr window, int processId, ContentKind kind, string publisher, string address)
    {
        Window = window;
        ProcessId = processId;
        Kind = kind;
        Publisher = publisher;
        Address = address;
    }

    public IntPtr Window { get; private set; }
    public int ProcessId { get; private set; }
    public ContentKind Kind { get; private set; }
    public string Publisher { get; private set; }
    internal string Address { get; private set; }
}

internal sealed class ArticleMonitor : IDisposable
{
    private const uint ForegroundEvent = 0x0003;
    private const uint ObjectShow = 0x8002;
    private const uint ObjectSelectionWithin = 0x8009;
    private const uint ObjectNameChange = 0x800C;
    private const uint ObjectValueChange = 0x800E;
    private const uint SkipOwnProcess = 0x0002; // WINEVENT_OUTOFCONTEXT is zero.
    private const uint RootAncestor = 2;
    private const uint QueryLimitedInformation = 0x1000;
    private const int ActivationWaitMs = 1750;
    private static readonly int[] ProbeTimes = { 45, 190, 450, 950, 1750, 2750, 4300, 6200, 8500 };
    private static readonly Condition BrowserDocument = new AndCondition(
        new PropertyCondition(AutomationElement.AutomationIdProperty, "RootWebArea"),
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Document));
    private static readonly Condition PublisherButton = new AndCondition(
        new PropertyCondition(AutomationElement.AutomationIdProperty, "js_name"),
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button));
    private static readonly Condition PhotoPublisherLink = new AndCondition(
        new PropertyCondition(AutomationElement.AutomationIdProperty, "js_wx_follow_nickname"),
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Hyperlink));

    private readonly Func<DetectedArticle, bool> onArticle;
    private readonly WinEventCallback eventCallback;
    private readonly List<IntPtr> browserHooks = new List<IntPtr>();
    private readonly object gate = new object();
    private readonly AutoResetEvent wake = new AutoResetEvent(false);
    private readonly Thread worker;
    private volatile bool enabled;
    private volatile bool disposed;
    private volatile int session;
    private ScanRequest pending;
    private IntPtr foregroundHook;
    private int hookedProcessId;
    private IntPtr lastForeground;
    private int lastProcessId;
    private bool lastWasBrowser;

    public ArticleMonitor(Func<DetectedArticle, bool> onArticle)
    {
        if (onArticle == null) throw new ArgumentNullException("onArticle");

        this.onArticle = onArticle;
        eventCallback = OnWindowEvent;
        worker = new Thread(Watch) { IsBackground = true, Name = "WeChat article recognition" };
        worker.SetApartmentState(ApartmentState.MTA);
        worker.Start();
    }

    // Start and Stop are called from the same thread that owns the tray message loop.
    public void Start()
    {
        if (disposed) throw new ObjectDisposedException("ArticleMonitor");
        if (enabled) return;

        try
        {
            foregroundHook = SetWinEventHook(ForegroundEvent, ForegroundEvent, IntPtr.Zero,
                eventCallback, 0, 0, 0);
            if (foregroundHook == IntPtr.Zero) throw new InvalidOperationException("无法监听前台窗口事件。");
            session++;
            enabled = true;
            QueueForeground(GetForegroundWindow(), true);
        }
        catch
        {
            Stop();
            throw;
        }
    }

    public void Stop()
    {
        enabled = false;
        if (foregroundHook != IntPtr.Zero) UnhookWinEvent(foregroundHook);
        foregroundHook = IntPtr.Zero;
        ObserveBrowserProcess(0);
        lastForeground = IntPtr.Zero;
        lastProcessId = 0;
        lastWasBrowser = false;
        lock (gate)
        {
            pending = null;
            if (!disposed) wake.Set();
        }
    }

    public void Dispose()
    {
        if (disposed) return;

        Stop();
        lock (gate)
        {
            disposed = true;
            wake.Set();
        }
    }

    public static bool IsForeground(DetectedArticle article)
    {
        return IsForeground(article.Window, article.ProcessId) && IsBrowserProcess(article.ProcessId);
    }

    // Call from the monitor's callback on the background MTA before acting.
    public static bool IsCurrent(DetectedArticle article)
    {
        if (!IsForeground(article)) return false;

        string shownAddress;
        DetectedArticle current = Inspect(new ScanRequest(article.Window, article.ProcessId, 0), out shownAddress);
        return SameContent(current, article) && IsForeground(article.Window, article.ProcessId);
    }

    private static bool SameContent(DetectedArticle first, DetectedArticle second)
    {
        return first != null && second != null && first.Kind == second.Kind && first.Address == second.Address &&
            first.Publisher == second.Publisher;
    }

    internal static bool IsArticleAddress(string address)
    {
        Uri url;
        return TryGetArticleUri(address, out url);
    }

    private static bool TryGetArticleUri(string address, out Uri url)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out url) ||
            url.Scheme != Uri.UriSchemeHttps || !url.IsDefaultPort || url.UserInfo.Length != 0 ||
            !string.Equals(url.Host, "mp.weixin.qq.com", StringComparison.OrdinalIgnoreCase)) return false;

        string path = url.AbsolutePath;
        if (path == "/s" || path == "/s/" || path == "/s/index.html") return true;
        if (!path.StartsWith("/s/", StringComparison.Ordinal)) return false;

        for (int index = 3; index < path.Length; index++)
        {
            char character = path[index];
            if (!(character >= 'a' && character <= 'z') && !(character >= 'A' && character <= 'Z') &&
                !(character >= '0' && character <= '9') && character != '-' && character != '_') return false;
        }
        return true;
    }

    internal static bool IsDiscoverDetailAddress(string address)
    {
        Uri articleUrl;
        return TryGetArticleUri(address, out articleUrl) && HasRecommendationRoute(articleUrl);
    }

    private static bool HasRecommendationRoute(Uri articleUrl)
    {
        // All four fields are present in the native 看一看 recommendation route.
        string[] query = articleUrl.Query.TrimStart('?').Split('&');
        string scene;
        string subscene;
        string sessionId;
        string requestId;
        return TryGetQueryValue(query, "scene", out scene) && scene == "169" &&
            TryGetQueryValue(query, "subscene", out subscene) && subscene == "200" &&
            TryGetQueryValue(query, "ranksessionid", out sessionId) &&
            TryGetQueryValue(query, "req_id", out requestId);
    }

    private static bool TryGetQueryValue(string[] fields, string name, out string value)
    {
        value = null;
        string prefix = name + "=";
        foreach (string field in fields)
        {
            if (!field.StartsWith(prefix, StringComparison.Ordinal)) continue;
            if (value != null) return false;
            value = field.Substring(prefix.Length);
        }
        return !string.IsNullOrWhiteSpace(value);
    }

    private void ObserveBrowserProcess(int processId)
    {
        if (hookedProcessId == processId) return;

        foreach (IntPtr hook in browserHooks) UnhookWinEvent(hook);
        browserHooks.Clear();
        hookedProcessId = processId;
        if (processId == 0) return;

        AddBrowserHook(ObjectShow, ObjectSelectionWithin, processId);
        AddBrowserHook(ObjectNameChange, ObjectNameChange, processId);
        AddBrowserHook(ObjectValueChange, ObjectValueChange, processId);
    }

    private void AddBrowserHook(uint first, uint last, int processId)
    {
        IntPtr hook = SetWinEventHook(first, last, IntPtr.Zero, eventCallback, (uint)processId, 0, SkipOwnProcess);
        if (hook != IntPtr.Zero) browserHooks.Add(hook);
    }

    private void OnWindowEvent(IntPtr hook, uint type, IntPtr window, int objectId, int childId, uint thread, uint time)
    {
        if (!enabled || window == IntPtr.Zero) return;

        IntPtr foreground = GetForegroundWindow();
        if (type == ForegroundEvent)
        {
            // The first browser window may be announced before GetForegroundWindow reflects it.
            // Hold the event's verified target briefly and only inspect it once it really has focus.
            uint eventProcessId;
            if (window != foreground && GetAncestor(window, RootAncestor) == window &&
                GetWindowThreadProcessId(window, out eventProcessId) != 0 &&
                IsBrowserProcess((int)eventProcessId))
            {
                QueueForeground(window, true, true);
                return;
            }
            QueueForeground(foreground, true);
        }
        else if (foreground != IntPtr.Zero && objectId >= -4 &&
            (window == foreground || GetAncestor(window, RootAncestor) == foreground))
        {
            QueueForeground(foreground, false);
        }
    }

    private void QueueForeground(IntPtr window, bool foregroundChanged, bool waitForActivation = false)
    {
        if (window == IntPtr.Zero) return;

        uint processId;
        GetWindowThreadProcessId(window, out processId);
        int pid = (int)processId;
        if (window != lastForeground || pid != lastProcessId || (foregroundChanged && !lastWasBrowser))
        {
            lastForeground = window;
            lastProcessId = pid;
            lastWasBrowser = IsBrowserProcess(pid);
            ObserveBrowserProcess(lastWasBrowser ? pid : 0);
        }

        if (!lastWasBrowser && !foregroundChanged) return;

        lock (gate)
        {
            int targetProcessId = lastWasBrowser ? pid : 0;
            if (pending != null && pending.Window == window && pending.ProcessId == targetProcessId && pending.Session == session) return;
            pending = new ScanRequest(window, targetProcessId, session, waitForActivation);
            wake.Set();
        }
    }

    private ScanRequest TakeRequest()
    {
        lock (gate)
        {
            ScanRequest request = pending;
            pending = null;
            return request;
        }
    }

    private void Watch()
    {
        try
        {
            ScanRequest next = null;
            DetectedArticle last = null;
            int lastSession = 0;
            while (!disposed)
            {
                if (next == null)
                {
                    wake.WaitOne();
                    next = TakeRequest();
                }
                if (next == null || !enabled || disposed)
                {
                    next = null;
                    continue;
                }

                ScanRequest request = next;
                next = null;
                if (request.Session != lastSession || last != null && request.Window != last.Window)
                {
                    last = null;
                    lastSession = request.Session;
                }
                if (request.ProcessId == 0) continue;

                Stopwatch elapsed = Stopwatch.StartNew();
                bool hasBeenForeground = !request.WaitForActivation;
                foreach (int probeTime in ProbeTimes)
                {
                    int wait;
                    while (enabled && !disposed && (wait = probeTime - (int)elapsed.ElapsedMilliseconds) > 0 && wake.WaitOne(wait))
                    {
                        ScanRequest arrived = TakeRequest();
                        if (arrived != null && (arrived.Window != request.Window ||
                            arrived.ProcessId != request.ProcessId || arrived.Session != request.Session))
                        {
                            next = arrived;
                            break;
                        }
                    }
                    if (next != null || !enabled || disposed || request.Session != session) break;
                    if (!IsForeground(request.Window, request.ProcessId))
                    {
                        if (!hasBeenForeground && probeTime < ActivationWaitMs) continue;
                        break;
                    }
                    hasBeenForeground = true;

                    string shownAddress;
                    DetectedArticle current = Inspect(request, out shownAddress);
                    if (current == null)
                    {
                        if (last != null && shownAddress != null && shownAddress != last.Address) last = null;
                        continue;
                    }

                    if (!enabled || request.Session != session || !IsForeground(current)) break;
                    if (SameContent(last, current))
                    {
                        if (probeTime >= 450) break;
                        continue;
                    }

                    // Cache only after the callback handled the page. An in-flight redirect or
                    // unsupported window state can invalidate the first attempt on a valid target.
                    try
                    {
                        if (onArticle(current))
                        {
                            last = current;
                            break;
                        }
                    }
                    catch (Exception error) { Trace.TraceWarning("WeChat article callback: " + error.GetType().Name); }
                }
            }
        }
        finally
        {
            lock (gate) wake.Dispose();
        }
    }

    private static DetectedArticle Inspect(ScanRequest request, out string shownAddress)
    {
        shownAddress = null;
        try
        {
            AutomationElement window = AutomationElement.FromHandle(request.Window);
            AutomationElement document = null;
            string address = null;
            Uri articleUrl = null;
            foreach (AutomationElement candidate in window.FindAll(TreeScope.Descendants, BrowserDocument))
            {
                Rect bounds = candidate.Current.BoundingRectangle;
                if (candidate.Current.IsOffscreen || bounds.IsEmpty || bounds.Width <= 0 || bounds.Height <= 0 ||
                    !IsTopLevelBrowserDocument(candidate, window)) continue;

                string candidateAddress = candidate.GetCurrentPropertyValue(ValuePattern.ValueProperty, true) as string;
                if (shownAddress == null) shownAddress = candidateAddress;
                Uri candidateUrl;
                if (!TryGetArticleUri(candidateAddress, out candidateUrl)) continue;

                // Independent visible article documents are ambiguous. Nested ads or iframes
                // do not count as competing top-level article documents.
                if (document != null) {
                    shownAddress = null;
                    return null;
                }
                document = candidate;
                address = candidateAddress;
                articleUrl = candidateUrl;
            }
            if (document == null) return null;
            shownAddress = address;

            ContentKind kind = HasRecommendationRoute(articleUrl) ? ContentKind.DiscoverDetail : ContentKind.PublicAccountArticle;
            string publisher = kind == ContentKind.PublicAccountArticle ? ReadPublisher(document) : string.Empty;
            if (publisher == null) return null;
            string currentAddress = document.GetCurrentPropertyValue(ValuePattern.ValueProperty, true) as string;
            if (document.Current.IsOffscreen || currentAddress != address) return null;

            return new DetectedArticle(request.Window, request.ProcessId, kind, publisher, address);
        }
        catch (ElementNotAvailableException) { return null; }
        catch (COMException) { return null; }
        catch (InvalidOperationException) { return null; }
        catch (ArgumentException) { return null; }
    }

    private static bool IsTopLevelBrowserDocument(AutomationElement document, AutomationElement window)
    {
        AutomationElement ancestor = TreeWalker.RawViewWalker.GetParent(document);
        while (ancestor != null) {
            if (Automation.Compare(ancestor, window)) return true;
            if (ancestor.Current.ControlType == ControlType.Document &&
                ancestor.Current.AutomationId == "RootWebArea") return false;
            ancestor = TreeWalker.RawViewWalker.GetParent(ancestor);
        }
        return false;
    }

    private static string ReadPublisher(AutomationElement document)
    {
        AutomationElement detail = FindId(document, "activity-detail");
        AutomationElement body = detail == null ? null : FindId(detail, "js_article");
        if (body != null && FindId(body, "activity-name") != null)
        {
            AutomationElement header = FindId(body, "profileBt");
            string publisher = ReadUniqueFullName(header, PublisherButton);
            if (publisher != null) return publisher;
        }

        AutomationElement photoBody = FindId(document, "js_article");
        if (photoBody == null || FindId(photoBody, "js_content") == null ||
            FindId(photoBody, "js_image_desc") == null) return null;

        AutomationElement footer = FindId(document, "js_like_profile_bar");
        return ReadUniqueFullName(footer, PhotoPublisherLink);
    }

    private static string ReadUniqueFullName(AutomationElement parent, Condition publisherControl)
    {
        if (parent == null) return null;

        AutomationElementCollection publishers = parent.FindAll(TreeScope.Descendants, publisherControl);
        if (publishers.Count != 1) return null;

        string name = (publishers[0].Current.Name ?? string.Empty).Trim();
        if (name.Length == 0 || name.Length > 128 || name.EndsWith("...", StringComparison.Ordinal) ||
            name.EndsWith("…", StringComparison.Ordinal)) return null;

        return name;
    }

    private static AutomationElement FindId(AutomationElement root, string id)
    {
        return root.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, id));
    }

    private static bool IsForeground(IntPtr window, int pid)
    {
        if (window == IntPtr.Zero || GetForegroundWindow() != window || !IsWindowVisible(window)) return false;

        uint currentPid;
        GetWindowThreadProcessId(window, out currentPid);
        return currentPid == (uint)pid;
    }

    private static bool IsBrowserProcess(int pid)
    {
        if (pid <= 0) return false;

        IntPtr process = OpenProcess(QueryLimitedInformation, false, pid);
        if (process == IntPtr.Zero) return false;

        try
        {
            StringBuilder buffer = new StringBuilder(1024);
            int size = buffer.Capacity;
            if (!QueryFullProcessImageName(process, 0, buffer, ref size)) return false;

            return WechatWindows.IsBrowserImage(buffer.ToString());
        }
        finally
        {
            CloseHandle(process);
        }
    }

    private sealed class ScanRequest
    {
        public ScanRequest(IntPtr window, int processId, int currentSession, bool waitForActivation = false)
        {
            Window = window;
            ProcessId = processId;
            Session = currentSession;
            WaitForActivation = waitForActivation;
        }

        public readonly IntPtr Window;
        public readonly int ProcessId;
        public readonly int Session;
        public readonly bool WaitForActivation;
    }

    private delegate void WinEventCallback(IntPtr hook, uint type, IntPtr window, int objectId,
        int childId, uint thread, uint time);

    [DllImport("user32.dll")]
    private static extern IntPtr SetWinEventHook(uint first, uint last, IntPtr module, WinEventCallback callback,
        uint processId, uint threadId, uint flags);

    [DllImport("user32.dll")]
    private static extern bool UnhookWinEvent(IntPtr hook);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr window, uint flags);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr window);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

    [DllImport("kernel32.dll")]
    private static extern IntPtr OpenProcess(uint access, bool inherit, int processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageName(IntPtr process, int flags, StringBuilder path, ref int size);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);
}

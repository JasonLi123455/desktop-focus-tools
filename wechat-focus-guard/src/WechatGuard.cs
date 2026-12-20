using System;
using System.Drawing;
using System.IO;
using System.Security;
#if DIAGNOSTIC
using System.Text;
#endif
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

[assembly: System.Reflection.AssemblyFileVersion("2.2.1.0")]

internal static class WechatGuard
{
    internal static bool IsAllowed(string publisher)
    {
        return PublisherAllowlist.Contains(publisher);
    }

    internal static bool Blocks(DetectedArticle article)
    {
        return article.Kind == ContentKind.DiscoverDetail ||
            (article.Kind == ContentKind.PublicAccountArticle && !IsAllowed(article.Publisher));
    }

    [STAThread]
    public static void Main(string[] args)
    {
        SetProcessDpiAwarenessContext(new IntPtr(-4)); // Per-monitor v2 screen coordinates.
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

#if DIAGNOSTIC
        if (args.Length == 2 && args[0] == "--observe") {
            Observe(args[1]);
            return;
        }
#endif

        bool startup = args.Length == 1 && args[0] == "--startup";
        bool firstInstance;
        using (var instance = new Mutex(true, @"Local\WechatArticleGuard-PKU", out firstInstance)) {
            if (!firstInstance) {
                if (!startup) {
                    MessageBox.Show("微信防摸鱼已运行。可以从任务栏右下角打开。", "微信防摸鱼");
                }
                return;
            }
            using (var window = new GuardWindow()) {
                if (startup) {
                    window.StartInTray();
                    Application.Run();
                } else {
                    Application.Run(window);
                }
            }
        }
    }

#if DIAGNOSTIC
    // A read-only integration test can exercise the same recognition path.
    private static void Observe(string resultPath)
    {
        using (var monitor = new ArticleMonitor(article => {
            string outcome = Blocks(article) ? "BLOCK" : "ALLOW";
            File.AppendAllText(resultPath, outcome + "\t" + article.Kind + "\t" + article.Publisher + Environment.NewLine, Encoding.UTF8);
            return true;
        }))
        using (var timeout = new System.Windows.Forms.Timer { Interval = 60000 }) {
            timeout.Tick += (sender, e) => Application.ExitThread();
            monitor.Start();
            timeout.Start();
            Application.Run();
        }
    }
#endif

    [DllImport("user32.dll")]
    private static extern bool SetProcessDpiAwarenessContext(IntPtr context);
}

internal sealed class GuardWindow : Form
{
    private readonly ArticleMonitor monitor;
    private readonly NotifyIcon tray;
    private readonly ContextMenuStrip trayMenu;
    private readonly ToolStripMenuItem traySwitch;
    private readonly Label status;
    private readonly Button toggle;
    private readonly ListBox publishers;
    private readonly System.Windows.Forms.Timer scheduleTimer;
    private readonly PauseScheduleStore scheduleStore;
    private PauseSchedule schedule;
    private volatile bool enabled;

    internal GuardWindow()
    {
        Text = "微信防摸鱼";
        Icon = System.Drawing.Icon.ExtractAssociatedIcon(Application.ExecutablePath) ?? SystemIcons.Shield;
        Font = new Font("Microsoft YaHei UI", 10F);
        ClientSize = new Size(414, 429);
        MinimumSize = new Size(430, 468);
        StartPosition = FormStartPosition.CenterScreen;

        string appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        scheduleStore = new PauseScheduleStore(appData.Length == 0 ? null :
            Path.Combine(appData, "WechatArticleGuard-PKU", "pause-schedule.txt"));
        schedule = scheduleStore.Load();

        var layout = new TableLayoutPanel {
            Dock = DockStyle.Fill, Padding = new Padding(18), RowCount = 6, ColumnCount = 1
        };
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        Controls.Add(layout);

        layout.Controls.Add(new Label {
            Text = "微信防摸鱼", AutoSize = true, Font = new Font(Font, FontStyle.Bold)
        }, 0, 0);
        status = new Label { AutoSize = true, Margin = new Padding(3, 8, 3, 4) };
        layout.Controls.Add(status, 0, 1);
        var protectionActions = new FlowLayoutPanel {
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false,
            Margin = new Padding(0, 0, 0, 11)
        };
        toggle = new Button { AutoSize = true };
        toggle.Click += (sender, e) => ToggleProtection();
        protectionActions.Controls.Add(toggle);
        var settings = new Button { Text = "暂停设置…", AutoSize = true };
        settings.Click += (sender, e) => EditPauseSettings();
        protectionActions.Controls.Add(settings);
        layout.Controls.Add(protectionActions, 0, 2);
        var whitelistHeader = new FlowLayoutPanel {
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false,
            Margin = new Padding(3, 0, 3, 4)
        };
        whitelistHeader.Controls.Add(new Label {
            Text = "允许阅读的公众号", AutoSize = true, Margin = new Padding(0, 6, 12, 0)
        });
        var edit = new Button { Text = "编辑白名单…", AutoSize = true, Margin = new Padding(0) };
        edit.Click += (sender, e) => EditAllowlist();
        whitelistHeader.Controls.Add(edit);
        layout.Controls.Add(whitelistHeader, 0, 3);

        publishers = new ListBox { Dock = DockStyle.Fill, IntegralHeight = false, AccessibleName = "允许阅读的公众号" };
        RefreshPublishers();
        layout.Controls.Add(publishers, 0, 4);
        layout.Controls.Add(new Label {
            Text = "拦截名单外公众号文章及「看一看」推荐内容。", AutoSize = true, Margin = new Padding(3, 10, 3, 0), MaximumSize = new Size(360, 0)
        }, 0, 5);

        monitor = new ArticleMonitor(OnArticle);
        trayMenu = new ContextMenuStrip();
        trayMenu.Items.Add("打开面板", null, (sender, e) => ShowPanel());
        trayMenu.Items.Add("编辑白名单…", null, (sender, e) => EditAllowlist());
        trayMenu.Items.Add("暂停设置…", null, (sender, e) => EditPauseSettings());
        traySwitch = new ToolStripMenuItem();
        traySwitch.Click += (sender, e) => ToggleProtection();
        trayMenu.Items.Add(traySwitch);
        trayMenu.Items.Add("退出微信防摸鱼", null, (sender, e) => Application.Exit());
        tray = new NotifyIcon { Icon = Icon, ContextMenuStrip = trayMenu, Visible = true };
        tray.DoubleClick += (sender, e) => ShowPanel();
        scheduleTimer = new System.Windows.Forms.Timer { Interval = 1000 };
        scheduleTimer.Tick += (sender, e) => RefreshProtection();
        RefreshProtection();
    }

    internal void StartInTray()
    {
        if (!schedule.Activated) {
            PauseSchedule initial = schedule.Activate();
            if (!SaveSchedule(initial, false)) schedule = initial;
        }
        RefreshProtection();
    }

    private void ToggleProtection()
    {
        DateTime now = DateTime.UtcNow;
        PausePhase phase = schedule.GetPhase(now);
        if (phase == PausePhase.Inactive || phase == PausePhase.Paused) {
            PauseSchedule resumed = schedule.Resume(now);
            if (!SaveSchedule(resumed)) schedule = resumed;
            RefreshProtection(true);
            if (enabled) Hide();
        } else if (phase == PausePhase.Available && enabled) {
            if (SaveSchedule(schedule.Pause(now))) RefreshProtection();
        } else if (!enabled) {
            RefreshProtection(true);
        }
    }

    private void RefreshProtection(bool showError = false)
    {
        DateTime now = DateTime.UtcNow;
        PausePhase phase = schedule.GetPhase(now);
        bool shouldMonitor = phase == PausePhase.Available || phase == PausePhase.Cooldown;
        if (shouldMonitor && !enabled) {
            enabled = true;
            try {
                monitor.Start();
            } catch (InvalidOperationException) {
                enabled = false;
                monitor.Stop();
                if (showError) MessageBox.Show(this, "无法启动微信窗口检测。", Text,
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        } else if (!shouldMonitor && enabled) {
            enabled = false;
            monitor.Stop();
        }

        scheduleTimer.Interval = shouldMonitor && !enabled ? 5000 : 1000;
        scheduleTimer.Enabled = phase == PausePhase.Paused || phase == PausePhase.Cooldown ||
            (shouldMonitor && !enabled);
        RefreshStatus(phase, now);
    }

    private bool SaveSchedule(PauseSchedule updated, bool showError = true)
    {
        try {
            scheduleStore.Save(updated);
            schedule = updated;
            return true;
        } catch (IOException) {
        } catch (UnauthorizedAccessException) {
        } catch (SecurityException) {
        }
        if (showError) MessageBox.Show(Form.ActiveForm ?? this, "无法保存暂停设置或计时。请确认配置位置可写后重试。",
            Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        return false;
    }

    private void EditPauseSettings()
    {
        ShowPanel();
        using (var editor = new PauseSettingsDialog(schedule, (pause, cooldown) =>
            SaveSchedule(schedule.WithDurations(pause, cooldown)))) {
            if (editor.ShowDialog(this) == DialogResult.OK) RefreshProtection();
        }
    }

    private void RefreshPublishers()
    {
        publishers.Items.Clear();
        publishers.Items.AddRange(PublisherAllowlist.GetPublishers());
    }

    private void EditAllowlist()
    {
        ShowPanel();
        using (var editor = new AllowlistEditor(PublisherAllowlist.GetPublishers(), PublisherAllowlist.Save)) {
            if (editor.ShowDialog(this) == DialogResult.OK) RefreshPublishers();
        }
    }

    private void RefreshStatus(PausePhase phase, DateTime now)
    {
        switch (phase) {
            case PausePhase.Inactive:
                status.Text = "尚未开启";
                toggle.Text = "开启";
                traySwitch.Text = "开启防摸鱼";
                break;
            case PausePhase.Paused:
                status.Text = "已暂停 · " + Countdown(schedule.ResumeAt - now) + " 后自动开启";
                toggle.Text = "立即开启";
                traySwitch.Text = "立即开启防摸鱼";
                break;
            case PausePhase.Cooldown:
                status.Text = enabled ? "正在防摸鱼 · " + Countdown(schedule.CooldownUntil - now) + " 后可暂停"
                    : "微信窗口检测启动失败 · 正在重试";
                toggle.Text = enabled ? "冷却中" : "重试开启";
                traySwitch.Text = enabled ? "暂停防摸鱼（冷却中）" : "重试开启防摸鱼";
                break;
            default:
                status.Text = enabled ? "正在防摸鱼" : "微信窗口检测启动失败 · 正在重试";
                toggle.Text = enabled ? "暂停" : "重试开启";
                traySwitch.Text = enabled ? "暂停防摸鱼" : "重试开启防摸鱼";
                break;
        }
        toggle.Enabled = traySwitch.Enabled = phase != PausePhase.Cooldown || !enabled;
        status.ForeColor = enabled ? Color.FromArgb(21, 105, 79) : SystemColors.GrayText;
        tray.Text = "微信防摸鱼 · " + status.Text;
    }

    private static string Countdown(TimeSpan remaining)
    {
        TimeSpan rounded = TimeSpan.FromSeconds(Math.Ceiling(remaining.TotalSeconds));
        return string.Format("{0:00}:{1:00}:{2:00}", (long)rounded.TotalHours, rounded.Minutes, rounded.Seconds);
    }

    private void ShowPanel()
    {
        Show();
        WindowState = FormWindowState.Normal;
        Activate();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (e.CloseReason == CloseReason.UserClosing) {
            e.Cancel = true;
            Hide();
        }
        base.OnFormClosing(e);
    }

    private bool OnArticle(DetectedArticle article)
    {
        if (!enabled) return false;
        if (!WechatGuard.Blocks(article)) return true;
        WechatWindows.CloseResult result = WechatWindows.CloseWechat(article.Window, article.ProcessId,
            () => enabled, () => ArticleMonitor.IsCurrent(article));
        if (!result.Matched || !result.ArticleClosed || result.MainWindowsRemaining != 0 || !enabled) return false;
        WechatTrayExit.TryExit(result.MainProcessId, () => enabled, false);
        return true;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) {
            enabled = false;
            scheduleTimer.Dispose();
            monitor.Dispose();
            tray.Dispose();
            trayMenu.Dispose();
        }
        base.Dispose(disposing);
    }
}

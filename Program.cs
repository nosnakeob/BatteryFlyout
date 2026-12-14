// BatteryFlyout —— Win11 快捷设置风格的设备电量卡片(托盘单图标 + 左键弹卡)。
// 视觉/动效参考社区项目 FluentFlyout(unchihugo)对系统 flyout 的复刻手法:
// DWM SystemBackdrop=Acrylic + 圆角 + 淡入上滑/失焦收回。
// 数据源: HID 接收器与 Windows 蓝牙设备属性。
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Text.Json;
using System.Threading.Tasks;
using Windows.UI.Notifications;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Forms;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Application = System.Windows.Application;
using Color = System.Windows.Media.Color;
using MFontFamily = System.Windows.Media.FontFamily;
using MHA = System.Windows.HorizontalAlignment;
using MOrientation = System.Windows.Controls.Orientation;
using Point = System.Drawing.Point;
using Timer = System.Windows.Forms.Timer;

namespace BatteryFlyout
{
    internal static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            using var signal = new System.Threading.EventWaitHandle(false,
                System.Threading.EventResetMode.AutoReset, @"Local\BatteryFlyout.Show");
            using var instance = new System.Threading.Mutex(false, @"Local\BatteryFlyout.Instance", out bool first);
            if (!first)
            {
                if (args.Contains("--flyout")) signal.Set();
                return;
            }
            Log("start");
            Notifier.EnsureRegistered();   // Toast AUMID 注册(HKCU,无需管理员)
            Application app = new Application();
            app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            bool startFlyout = args.Length > 0 && args[0] == "--flyout";   // 启动即弹卡(不抢焦点)
            using var host = new TrayHost(startFlyout);
            var request = System.Threading.ThreadPool.RegisterWaitForSingleObject(signal,
                (_, _) => app.Dispatcher.BeginInvoke(new Action(host.ShowFlyout)), null, -1, false);
            try { app.Run(); }
            finally { request.Unregister(null); }
        }

        public static void Log(string msg)
        {
            lock (logLock)
            {
                try
                {
                    var file = Path.Combine(Path.GetTempPath(), "batteryflyout.log");
                    if (File.Exists(file) && new FileInfo(file).Length >= 512 * 1024)
                        File.Move(file, file + ".1", true);
                    File.AppendAllText(file, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss ") + msg + Environment.NewLine);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        static readonly object logLock = new();
    }

    // ---------------- 数据 ----------------
    class DevInfo
    {
        public string Emoji, Name;
        public double? Pct;
        public bool Offline;
    }

    // 自建采集:鼠标 = YJX-CHIP 协议直读(Python/hidapi),耳机 = WinRT 电池(PowerShell)。
    // 蓝牙耳机空闲断连时 WinRT 读不到,保留最后已知值,10 分钟无更新标记离线。
    static class Collector
    {
        static readonly string AppDir = AppDomain.CurrentDomain.BaseDirectory;
        static readonly Dictionary<string, (double? Pct, DateTime Seen)> cache = new();

        public static void RefreshAll()
        {
            var mouse = Task.Run(RunPython);
            var devices = RunPowerShell();
            var m = mouse.GetAwaiter().GetResult();
            if (m.HasValue) cache["mchose:a8a5"] = (m.Value, DateTime.UtcNow);
            foreach (var dev in devices)
                cache["bt:" + dev.Item1] = (dev.Item2, DateTime.UtcNow);
            foreach (var key in cache.Where(x => (DateTime.UtcNow - x.Value.Seen).TotalHours > 24).Select(x => x.Key).ToArray())
                cache.Remove(key);
            Program.Log($"collected mouse={m.HasValue} bluetooth={devices.Count}");
        }

        public static List<DevInfo> Snapshot()
        {
            var now = DateTime.UtcNow;
            var list = new List<DevInfo>();
            cache.TryGetValue("mchose:a8a5", out var mv);
            list.Add(new DevInfo
            {
                Emoji = "🖱",
                Name = "无线鼠标",
                Pct = mv.Pct,
                Offline = mv.Pct == null || (now - mv.Seen).TotalSeconds > 600,
            });
            foreach (var kv in cache.Where(k => k.Key.StartsWith("bt:", StringComparison.Ordinal))
                                     .OrderBy(k => k.Key, StringComparer.Ordinal))
            {
                var nm = kv.Key.Substring(3);
                list.Add(new DevInfo
                {
                    Emoji = GuessEmoji(nm),
                    Name = nm,
                    Pct = kv.Value.Pct,
                    Offline = kv.Value.Pct == null || (now - kv.Value.Seen).TotalSeconds > 600,
                });
            }
            return list;
        }

        static string GuessEmoji(string name)
        {
            var n = name.ToLowerInvariant();
            if (n.Contains("耳机") || n.Contains("headset") || n.Contains("earbud") || n.Contains("buds")) return "🎧";
            if (n.Contains("键盘") || n.Contains("keyboard") || n.Contains("k3") || n.Contains("a3")) return "⌨";
            if (n.Contains("鼠标") || n.Contains("mouse")) return "🖱";
            return "🔋";
        }

        static string ReadOutput(ProcessStartInfo psi, int timeout)
        {
            psi.RedirectStandardOutput = true;
            psi.StandardOutputEncoding = System.Text.Encoding.UTF8;
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            using var child = Process.Start(psi);
            var output = child.StandardOutput.ReadToEndAsync();
            var completed = Task.WhenAll(output, child.WaitForExitAsync());
            if (!completed.Wait(timeout))
            {
                if (!child.HasExited) child.Kill(entireProcessTree: true);
                throw new TimeoutException("collector timed out");
            }
            if (child.ExitCode != 0) throw new InvalidOperationException("exit " + child.ExitCode);
            return output.Result;
        }

        static double? RunPython()
        {
            try
            {
                var exe = Environment.GetEnvironmentVariable("BATTERYFLYOUT_PYTHON");
                var config = Path.Combine(AppDir, "python-path.txt");
                if (string.IsNullOrWhiteSpace(exe) && File.Exists(config)) exe = File.ReadAllText(config).Trim();
                if (string.Equals(exe, "off", StringComparison.OrdinalIgnoreCase)) return null;
                if (string.IsNullOrWhiteSpace(exe)) exe = "python.exe";
                var psi = new ProcessStartInfo(exe);
                psi.ArgumentList.Add("-I");
                psi.ArgumentList.Add(Path.Combine(AppDir, "scripts", "yjx_battery.py"));
                var match = Regex.Match(ReadOutput(psi, 8000), @"(?m)^MOUSE\|([0-9]{1,3})(?:\||\s*$)");
                if (match.Success && int.TryParse(match.Groups[1].Value, out int pct) && pct <= 100) return pct;
            }
            catch (Exception e) { Program.Log("mouse: " + e.GetType().Name); }
            return null;
        }

        static List<Tuple<string, double>> RunPowerShell()
        {
            var result = new List<Tuple<string, double>>();
            try
            {
                var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory,
                    @"WindowsPowerShell\v1.0\powershell.exe"));
                foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass",
                         "-File", Path.Combine(AppDir, "scripts", "bt_battery.ps1") }) psi.ArgumentList.Add(arg);
                foreach (var line in ReadOutput(psi, 20000).Split('\n'))
                {
                    int split = line.LastIndexOf('|');
                    if (split > 0 && int.TryParse(line.Substring(split + 1), out int pct) && pct >= 0 && pct <= 100)
                        result.Add(Tuple.Create(line.Substring(0, split), (double)pct));
                }
            }
            catch (Exception e) { Program.Log("bluetooth: " + e.GetType().Name); }
            return result;
        }
    }

    // ---------------- Windows 通知 ----------------
    // 未打包应用弹 Toast:Win10 2004+ 支持 HKCU\Software\Classes\AppUserModelId\<AUMID>
    // 注册表注册(DisplayName 即通知中心显示名),无需 Start Menu 快捷方式、无需管理员。
    static class Notifier
    {
        const string AumId = "BatteryFlyout.App";   // 通知平台按 AUMID 缓存图标,曾因缓存不刷新而改名

        public static void EnsureRegistered()
        {
            try
            {
                string iconPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "notify-icon.png");
                EnsureIconFile(iconPath);
                using var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(
                    @"Software\Classes\AppUserModelId\" + AumId);
                k.SetValue("DisplayName", "设备电量");
                if (File.Exists(iconPath)) k.SetValue("IconUri", iconPath);
            }
            catch (Exception ex) { Program.Log("notify register ERR: " + ex.Message); }
        }

        // Toast 头图标:与托盘同款的电池图形,启动时生成一次(IconUri 注册表指向它)
        static void EnsureIconFile(string path)
        {
            try
            {
                if (File.Exists(path)) return;
                using var bmp = new Bitmap(96, 96);
                using (var g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    var blue = System.Drawing.Color.FromArgb(255, 0, 103, 192);
                    using (var pen = new System.Drawing.Pen(blue, 6f))
                    using (var body = TrayHost.RoundedRect(new Rectangle(6, 26, 62, 44), 8))
                        g.DrawPath(pen, body);
                    using (var cap = new SolidBrush(blue))
                        g.FillRectangle(cap, 70, 38, 10, 20);
                    using (var fill = new SolidBrush(blue))
                    using (var inner = TrayHost.RoundedRect(new Rectangle(14, 34, 36, 28), 4))
                        g.FillPath(fill, inner);
                }
                bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
            }
            catch { }
        }

        public static void Show(string body)
        {
            try
            {
                var xml = new Windows.Data.Xml.Dom.XmlDocument();
                xml.LoadXml(
                    "<toast><visual><binding template=\"ToastGeneric\">" +
                    "<text>设备电量提醒</text>" +
                    "<text>" + Escape(body) + "</text>" +
                    "</binding></visual></toast>");
                ToastNotificationManager.CreateToastNotifier(AumId)
                    .Show(new ToastNotification(xml));
            }
            catch (Exception ex) { Program.Log("notify ERR: " + ex.Message); }
        }

        static string Escape(string s)
        {
            return s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");
        }
    }

    // ---------------- 托盘 ----------------
    class TrayHost : IDisposable
    {
        readonly NotifyIcon tray;
        readonly Timer timer;
        List<DevInfo> devs;
        Flyout flyout;
        volatile bool collecting;
        readonly bool noActivate;
        readonly System.Threading.ManualResetEventSlim firstSnapshot = new System.Threading.ManualResetEventSlim();
        readonly Dictionary<string, bool> lowNotified = new Dictionary<string, bool>();

        public TrayHost(bool startFlyout = false)
        {
            noActivate = startFlyout;
            devs = new List<DevInfo>();
            timer = new Timer { Interval = 45000 };
            timer.Tick += (s, e) => Refresh();

            tray = new NotifyIcon
            {
                Text = "设备电量 — 左键查看",
                Visible = true,
            };
            tray.MouseClick += (s, e) =>
            {
                if (e.Button == MouseButtons.Left) ShowFlyout();
            };
            var menu = new ContextMenuStrip();
            menu.Items.Add("显示电量卡片", null, (s, e) => ShowFlyout());
            menu.Items.Add("刷新", null, (s, e) => Refresh(true));
            menu.Items.Add("退出", null, (s, e) => { tray.Visible = false; Application.Current.Shutdown(); });
            tray.ContextMenuStrip = menu;
            timer.Start();
            Refresh();   // 必须在 tray 就绪之后,否则 ApplyIcon 撞空引用会卡死采集锁
            if (startFlyout)   // --flyout:等首轮采集出数后再弹,不抢焦点(截图/程序化调用用)
                Task.Run(() => firstSnapshot.Wait(20000))
                    .ContinueWith(_ => Application.Current.Dispatcher.BeginInvoke(new Action(ShowFlyout)));
        }

        void Refresh(bool manual = false)
        {
            if (collecting) return;
            collecting = true;
            Task.Run(() =>
            {
                try
                {
                    Collector.RefreshAll();
                    var s = Collector.Snapshot();
                    Application.Current.Dispatcher.Invoke(() =>
                    {
                        devs = s;
                        if (s.Count > 0) firstSnapshot.Set();
                        ApplyIcon();
                        if (flyout?.IsVisible == true) flyout.BuildContent();
                        CheckNotify(s);
                        if (manual) Program.Log("refresh done");
                    });
                }
                catch (Exception ex)
                {
                    Program.Log("refresh ERR: " + ex.Message);
                }
                finally
                {
                    collecting = false;   // 无论成败都释放,采集永不锁死
                }
            });
        }

        // 低电提醒:设备 ≤20% 弹一次系统 Toast(每台设备每次事件只弹一次),
        // 回充到 30% 以上才重新布防,避免 19/21 读数横跳反复提醒。
        void CheckNotify(List<DevInfo> list)
        {
            foreach (var name in lowNotified.Keys.Where(n => !list.Any(d => d.Name == n)).ToArray())
                lowNotified.Remove(name);
            foreach (var d in list)
            {
                if (!d.Pct.HasValue || d.Offline) continue;
                int pct = (int)Math.Round(d.Pct.Value);
                if (pct <= 20)
                {
                    if (lowNotified.TryGetValue(d.Name, out bool done) && done) continue;
                    lowNotified[d.Name] = true;
                    Notifier.Show(d.Name + " 电量已到 " + pct + "%，记得充电");
                    Program.Log("low battery notification");
                }
                else if (pct >= 30)
                {
                    lowNotified[d.Name] = false;   // 回充,重新布防
                }
            }
        }

        // GetHicon 造的 HICON 必须显式 DestroyIcon 释放(Icon.FromHandle 不接管所有权)。
        // 漏掉它 = 每轮采集泄漏 1 个 USER + 3 个 GDI 句柄,Windows 单进程配额 10000,
        // 45s 一轮 → 约 5.2 天磨光配额后进程被静默终止(无崩溃日志/无 WER)。2026-11-28 修复。
        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool DestroyIcon(IntPtr hIcon);

        int lastIconPct = int.MinValue;   // 上次绘制的电量值,相同则跳过重建

        // 图标 = 电池外形,内部按最低电量填充(低电变红)
        void ApplyIcon()
        {
            try
            {
                if (tray == null) return;
                var valid = devs.Where(d => d.Pct.HasValue && !d.Offline).Select(d => d.Pct.Value).ToList();
                int pct = valid.Count > 0 ? (int)Math.Round(valid.Min()) : -1;

                string tip = pct < 0 ? "设备电量 · 暂无在线读数" : $"设备电量 · 最低 {pct}% · {valid.Count} 台在线";
                if (tray.Text != tip) tray.Text = tip;
                // 短路:电量没变就不重建图标,句柄增长趋零
                if (pct == lastIconPct) return;


                bool low = pct >= 0 && pct <= 20;
                var outline = low ? System.Drawing.Color.FromArgb(255, 255, 92, 92) : System.Drawing.Color.White;
                var fillColor = low ? System.Drawing.Color.FromArgb(255, 255, 92, 92) : System.Drawing.Color.FromArgb(255, 76, 194, 255);

                using var bmp = new Bitmap(32, 32);
                using (var g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    using (var pen = new System.Drawing.Pen(outline, 2f))
                    using (var body = RoundedRect(new Rectangle(4, 9, 21, 14), 3))
                        g.DrawPath(pen, body);
                    using (var cap = new SolidBrush(outline))
                        g.FillRectangle(cap, 26, 13, 3, 6);
                    if (pct > 0)
                    {
                        int w = (int)Math.Max(2.0, 17.0 * Math.Min(100, pct) / 100.0);
                        using var fillBrush = new SolidBrush(fillColor);
                        using (var inner = RoundedRect(new Rectangle(6, 11, w, 10), 2))
                            g.FillPath(fillBrush, inner);
                    }
                }
                // 用 Clone 拿到独立 Icon,随后立刻 DestroyIcon 释放原始 HICON;
                // 这样交给 tray 的是托管副本,不依赖 GDI 句柄存活。
                IntPtr hIcon = bmp.GetHicon();
                try
                {
                    using var src = Icon.FromHandle(hIcon);
                    var old = tray.Icon;
                    tray.Icon = (Icon)src.Clone();
                    lastIconPct = pct;
                    old?.Dispose();
                }
                finally
                {
                    DestroyIcon(hIcon);   // 关键:不 Destroy 就会累积泄漏
                }
            }
            catch { }
        }

        internal static GraphicsPath RoundedRect(Rectangle r, int radius)
        {
            var path = new GraphicsPath();
            int d = radius * 2;
            path.AddArc(r.X, r.Y, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        public void ShowFlyout()
        {
            if (devs.Count == 0) Refresh();
            if (flyout == null) flyout = new Flyout(() => devs, noActivate);
            flyout.Popup();
        }

        public void Dispose() { timer.Dispose(); tray.Visible = false; tray.ContextMenuStrip?.Dispose(); tray.Icon?.Dispose(); tray.Dispose(); }
    }

    // ---------------- 卡片窗口 ----------------
    class Flyout : Window
    {
        const double WidthDip = 340;
        readonly Func<List<DevInfo>> source;
        readonly Storyboard fadeIn, fadeOut;
        readonly System.Windows.Media.TranslateTransform shift;
        readonly bool noActivate;

        [DllImport("dwmapi.dll")]
        static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int val, int size);

        [DllImport("user32.dll")]
        static extern int SetWindowCompositionAttribute(IntPtr hwnd, ref WindowCompositionAttributeData data);

        [StructLayout(LayoutKind.Sequential)]
        struct AccentPolicy { public int AccentState, AccentFlags; public uint GradientColor; public int AnimationId; }

        [StructLayout(LayoutKind.Sequential)]
        struct WindowCompositionAttributeData { public int Attribute; public IntPtr Data; public int SizeOfData; }

        // 着色亚克力(ACCENT_ENABLE_ACRYLICBLURBEHIND):不随系统主题变色,锁定深色玻璃
        void EnableAcrylic()
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            var accent = new AccentPolicy
            {
                AccentState = 4,               // ACCENT_ENABLE_ACRYLICBLURBEHIND
                GradientColor = 0xB4FFFFFFu,   // ABGR:70% 白 tint(浅色玻璃)
            };
            IntPtr ptr = Marshal.AllocHGlobal(Marshal.SizeOf(accent));
            Marshal.StructureToPtr(accent, ptr, false);
            var data = new WindowCompositionAttributeData
            {
                Attribute = 19,                // WCA_ACCENT_POLICY
                Data = ptr,
                SizeOfData = Marshal.SizeOf(accent),
            };
            SetWindowCompositionAttribute(hwnd, ref data);
            Marshal.FreeHGlobal(ptr);
        }

        public Flyout(Func<List<DevInfo>> source, bool noActivate = false)
        {
            this.source = source;
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = System.Windows.Media.Brushes.Transparent;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = false;
            Topmost = true;
            ShowActivated = !noActivate;   // --flyout 截图模式:不抢焦点
            this.noActivate = noActivate;
            Width = WidthDip;
            SizeToContent = SizeToContent.Height;

            // 深色着色亚克力;失败则退化为近实心深色
            try
            {
                SourceInitialized += (s, e) => EnableAcrylic();
            }
            catch { }

            var root = new Border
            {
                CornerRadius = new CornerRadius(8),
                Background = new SolidColorBrush(Color.FromArgb(0x59, 0xFF, 0xFF, 0xFF)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(0x28, 0x00, 0x00, 0x00)),
                BorderThickness = new Thickness(1),
            };
            Content = root;

            shift = new System.Windows.Media.TranslateTransform(0, 24);
            root.RenderTransform = shift;   // 顶层 Window 不支持 RenderTransform,位移落在内容 Border 上

            fadeIn = new Storyboard();
            AddFade(fadeIn, 0, 1, 160);
            var yAnim = new DoubleAnimation(24, 0, TimeSpan.FromMilliseconds(220))
            { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
            Storyboard.SetTarget(yAnim, root);
            Storyboard.SetTargetProperty(yAnim,
                new PropertyPath("RenderTransform.Y"));
            fadeIn.Children.Add(yAnim);

            fadeOut = new Storyboard();
            AddFade(fadeOut, 1, 0, 120);
            fadeOut.Completed += (s, e) => Hide();
            if (!noActivate) Deactivated += OnDeactivated;
            KeyDown += (s, e) => { if (e.Key == System.Windows.Input.Key.Escape) BeginStoryboard(fadeOut); };
        }

        static void AddFade(Storyboard sb, double from, double to, int ms)
        {
            var a = new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(ms))
            { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
            Storyboard.SetTargetProperty(a, new PropertyPath("Opacity"));
            sb.Children.Add(a);
        }

        public void Popup()
        {
            BuildContent();
            Opacity = 0;
            shift.Y = 24;
            Show();
            if (!noActivate) Activate();
            BeginStoryboard(fadeIn);
        }

        public void BuildContent()
        {
            var root = (Border)Content;
            var stack = new StackPanel();
            root.Child = stack;

            stack.Children.Add(new TextBlock
            {
                Text = "设备电量",
                FontSize = 12,
                Foreground = new SolidColorBrush(Color.FromArgb(0xFF, 0x5C, 0x5C, 0x5C)),
                Margin = new Thickness(18, 14, 18, 6),
                FontWeight = FontWeights.SemiBold,
            });

            var devs = source() ?? new List<DevInfo>();
            if (devs.Count == 0)
            {
                stack.Children.Add(new TextBlock
                {
                    Text = "无设备数据",
                    FontSize = 13,
                    Foreground = new SolidColorBrush(Color.FromArgb(0xFF, 0x5C, 0x5C, 0x5C)),
                    Margin = new Thickness(18, 8, 18, 16),
                });
            }
            foreach (var d in devs)
            {
                var row = new Grid { Margin = new Thickness(18, 6, 18, 8) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var name = new StackPanel { Orientation = MOrientation.Horizontal };
                name.Children.Add(new TextBlock
                { Text = d.Emoji + "  ", FontSize = 15, FontFamily = new MFontFamily("Segoe UI Emoji") });
                name.Children.Add(new TextBlock
                {
                    Text = d.Name + (d.Offline ? "(离线)" : ""),
                    FontSize = 14,
                    FontFamily = new MFontFamily("Segoe UI Variable Display, Segoe UI"),
                    Foreground = new SolidColorBrush(d.Offline
                        ? Color.FromArgb(0xFF, 0x8A, 0x8A, 0x8A) : Color.FromArgb(0xFF, 0x1B, 0x1B, 0x1B)),
                });
                Grid.SetColumn(name, 0);
                row.Children.Add(name);

                var pct = new TextBlock
                {
                    Text = d.Pct.HasValue ? Math.Round(d.Pct.Value) + "%" : "--",
                    FontSize = 15,
                    FontWeight = FontWeights.SemiBold,
                    FontFamily = new MFontFamily("Segoe UI Variable Display, Segoe UI"),
                    Foreground = new SolidColorBrush(d.Offline
                        ? Color.FromArgb(0xFF, 0x8A, 0x8A, 0x8A) : Color.FromArgb(0xFF, 0x1B, 0x1B, 0x1B)),
                };
                Grid.SetColumn(pct, 1);
                row.Children.Add(pct);

                var bar = new Border
                {
                    Height = 5,
                    CornerRadius = new CornerRadius(2.5),
                    Background = new SolidColorBrush(Color.FromArgb(0xFF, 0xE2, 0xE2, 0xE2)),
                };
                var barRow = new Grid { Margin = new Thickness(18, 8, 18, 0) };
                barRow.Children.Add(bar);
                if (d.Pct.HasValue && !d.Offline)
                {
                    var fill = new Border
                    {
                        CornerRadius = new CornerRadius(2.5),
                        Background = new SolidColorBrush(d.Pct.Value <= 20
                            ? Color.FromArgb(0xFF, 0xE8, 0x11, 0x23) : Color.FromArgb(0xFF, 0x00, 0x67, 0xC0)),
                        HorizontalAlignment = MHA.Left,
                        Width = Math.Max(2, (WidthDip - 36) * Math.Min(100, d.Pct.Value) / 100),
                    };
                    bar.Child = fill;
                }
                var cell = new StackPanel();
                cell.Children.Add(row);
                cell.Children.Add(barRow);
                stack.Children.Add(cell);
            }

            stack.Children.Add(new TextBlock
            {
                Text = DateTime.Now.ToString("HH:mm"),
                FontSize = 10,
                Foreground = new SolidColorBrush(Color.FromArgb(0xFF, 0x66, 0x66, 0x66)),
                Margin = new Thickness(18, 2, 18, 10),
                TextAlignment = TextAlignment.Right,
            });

            var wa = SystemParameters.WorkArea;

            root.Measure(new System.Windows.Size(WidthDip, double.PositiveInfinity));
            double h = root.DesiredSize.Height + 2;   // + 上下 1px 边框
            Left = wa.Right - Width - 16;
            Top = wa.Bottom - h - 16;
        }

        void OnDeactivated(object sender, EventArgs e) => BeginStoryboard(fadeOut);
    }
}

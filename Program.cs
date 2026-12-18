// BatteryFlyout —— Win11 快捷设置风格的设备电量卡片(托盘单图标 + 左键弹卡)。
// 视觉/动效参考社区项目 FluentFlyout(unchihugo)对系统 flyout 的复刻手法:
// DWM SystemBackdrop=Acrylic + 圆角 + 淡入上滑/失焦收回。
// 数据源: HID 接收器与 Windows 蓝牙设备属性。
using System;
using InkBrush=System.Windows.Media.Brush;
using W=System.Windows;
using WC=System.Windows.Controls;
using Media=System.Windows.Media;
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
        public DateTime Seen;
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
                Pct = mv.Pct, Seen = mv.Seen,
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
                    Pct = kv.Value.Pct, Seen = kv.Value.Seen,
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
                        flyout?.Updated();
                        CheckNotify(s);
                        if (manual) Program.Log("refresh done");
                    });
                }
                catch (Exception ex)
                {
                    Program.Log("refresh ERR: " + ex.Message);
                    Application.Current?.Dispatcher.BeginInvoke(new Action(()=>flyout?.Updated()));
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
    static System.Drawing.Color Tone(int n) { return System.Drawing.Color.FromArgb(255,(n>>16)&255,(n>>8)&255,n&255); }
    static void Tile(Graphics g,float x,float y,float w,float h,float r,int a,int b) {
        float d=Math.Min(2*r,Math.Min(w,h));
        using(var p=new GraphicsPath())
        using(var fill=new System.Drawing.Drawing2D.LinearGradientBrush(new RectangleF(x-1,y-1,w+2,h+2),Tone(a),Tone(b),70f)){
            p.AddArc(x,y,d,d,180,90); p.AddArc(x+w-d,y,d,d,270,90);
            p.AddArc(x+w-d,y+h-d,d,d,0,90); p.AddArc(x,y+h-d,d,d,90,90);
            p.CloseFigure(); g.FillPath(fill,p);
        }
    }
    static Bitmap Glyph(int pct) {
        using(var large=new Bitmap(128,128))
        using(var g=Graphics.FromImage(large)){
            g.ScaleTransform(4,4); g.SmoothingMode=SmoothingMode.AntiAlias;
            bool low=pct>=0 && pct<=20;
            Tile(g,25,11,7,10,3,0xC7DEE9,0x829DB7);
            Tile(g,26,12,5,8,2,0x385574,0x163053);
            Tile(g,0,5,29,22,6,low?0xFF9E92:0xE0F6FF,low?0xFF5653:0x91B0C9);
            Tile(g,1.5f,6.5f,26,19,4.6f,low?0x9E2535:0x203958,low?0x681128:0x0C203B);
            if(pct<0) Tile(g,8,14.5f,13,3,1.5f,0xFFFFFF,0xDAEAF8);
            else if(pct>0) Tile(g,4,9,Math.Max(3.6f,21*Math.Min(100,pct)/100f),14,2.3f,
                low?0xFFAD88:0x61FFDD,low?0xFF4840:0x19CDAB);
            var result=new Bitmap(32,32);
            using(var dest=Graphics.FromImage(result)){
                dest.InterpolationMode=InterpolationMode.HighQualityBicubic;
                dest.PixelOffsetMode=PixelOffsetMode.Half;
                dest.DrawImage(large,new Rectangle(0,0,32,32),0,0,128,128,GraphicsUnit.Pixel);
            }
            return result;
        }
    }
        void ApplyIcon()
        {
            try
            {
                if (tray == null) return;
                var valid = devs.Where(d => d.Pct.HasValue && !d.Offline).Select(d => d.Pct.Value).ToList();
                int pct = valid.Count > 0 ? (int)Math.Round(valid.Min()) : -1;

                string tip = pct < 0 ? "设备电量 · 暂无近期读数" : $"设备电量 · 最低 {pct}% · {valid.Count} 台有读数";
                if (tray.Text != tip) tray.Text = tip;
                // 短路:电量没变就不重建图标,句柄增长趋零
                if (pct == lastIconPct) return;


                using var bmp = Glyph(pct);
                // 用 Clone 拿到独立 Icon,随后立刻 DestroyIcon 释放原始 HICON;
                // 这样交给 tray 的是托管副本,不依赖 GDI 句柄存活。
                IntPtr hIcon = bmp.GetHicon();
                try
                {
                    using var src = Icon.FromHandle(hIcon);
                    var old = tray.Icon;
                    tray.Icon = (Icon)src.Clone();
                    if (lastIconPct == int.MinValue) Program.Log("tray glyph applied");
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
            if (flyout == null) flyout = new Flyout(() => devs, noActivate, () => Refresh(true));
            flyout.Popup();
        }

        public void Dispose() { timer.Dispose(); tray.Visible = false; tray.ContextMenuStrip?.Dispose(); tray.Icon?.Dispose(); tray.Dispose(); }
    }

    // ---------------- 卡片窗口 ----------------
    class Flyout : Window
    {
        const double WidthDip = 380;
        readonly Func<List<DevInfo>> source;
        readonly bool noActivate;
        readonly Action refresh;
        readonly Border root;
        readonly bool hc = SystemParameters.HighContrast;
        readonly ScrollViewer list = new ScrollViewer { HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled,VerticalScrollBarVisibility=ScrollBarVisibility.Auto };
        bool refreshing;
        internal bool Acrylic {get; private set;}
        static SolidColorBrush Brush(string c)=>new SolidColorBrush((Color)Media.ColorConverter.ConvertFromString(c));
        InkBrush Fore=>hc?W.SystemColors.WindowTextBrush:Brush("#122B40");
        InkBrush Sub=>hc?Fore:Brush("#50687B");
        InkBrush Link=>hc?Fore:Brush("#08659C");
        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h,int k,ref int v,int n);
        [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h,int k,out int v,int n);
        [StructLayout(LayoutKind.Sequential)]struct Margins{public int l,r,t,b;}
        [DllImport("dwmapi.dll")] static extern int DwmExtendFrameIntoClientArea(IntPtr h,ref Margins v);
        void Glass(){
            if(hc)return;
            try{
                var h=new W.Interop.WindowInteropHelper(this).Handle;
                int round=2,light=0,acrylic=3;
                DwmSetWindowAttribute(h,33,ref round,4);
                if(Convert.ToInt32(Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize","EnableTransparency",1))==0)return;
                DwmSetWindowAttribute(h,20,ref light,4);
                var m=new Margins{l=-1,r=-1,t=-1,b=-1};
                if(DwmExtendFrameIntoClientArea(h,ref m)==0&&DwmSetWindowAttribute(h,38,ref acrylic,4)==0&&DwmGetWindowAttribute(h,38,out int actual,4)==0&&actual==3){
                    W.Interop.HwndSource.FromHwnd(h).CompositionTarget.BackgroundColor=Colors.Transparent;
                    Background=Media.Brushes.Transparent;
                    Acrylic=true;
                }
            }catch{ }
        }
        public Flyout(Func<List<DevInfo>> source,bool noActivate=false,Action refresh=null){
            this.source=source;this.noActivate=noActivate;this.refresh=refresh;
            Title="设备电量";Width=WidthDip;WindowStyle=WindowStyle.None;ResizeMode=ResizeMode.NoResize;
            ShowInTaskbar=false;Topmost=true;ShowActivated=!noActivate;
            UseLayoutRounding=true;FontFamily=new MFontFamily("Microsoft YaHei UI");
            Background=hc?W.SystemColors.WindowBrush:Brush("#EDF5FB");
            root=new Border{
                CornerRadius=new CornerRadius(9),BorderThickness=new Thickness(1),
                BorderBrush=hc?Fore:Brush("#BEFFFFFF"),
                Background=hc?Background:new Media.LinearGradientBrush(new GradientStopCollection{
                    new GradientStop(Brush("#96F8FFFF").Color,0),new GradientStop(Brush("#6FCDEAFF").Color,.65),new GradientStop(Brush("#6EEDEFFF").Color,1)},32)};
            Content=root;
            SourceInitialized+=(_,_)=>Glass();
            if(!noActivate)Deactivated+=(_,_)=>Hide();
            PreviewKeyDown+=(_,e)=>{if(e.Key==W.Input.Key.Escape)Hide();};
        }
        TextBlock Label(string str,double size,InkBrush color,bool bold=false)=>new TextBlock{
            Text=str,FontSize=size,Foreground=color,FontWeight=bold?FontWeights.SemiBold:FontWeights.Normal,VerticalAlignment=VerticalAlignment.Center,TextTrimming=TextTrimming.CharacterEllipsis,TextWrapping=TextWrapping.NoWrap
        };
        WC.Button ControlButton(string glyph,string name,Action click){
            var b=new WC.Button{Content=glyph,Width=32,Height=32,VerticalAlignment=VerticalAlignment.Center,Background=Media.Brushes.Transparent,BorderThickness=new Thickness(0),FontFamily=new MFontFamily("Segoe MDL2 Assets"),FontSize=14,Foreground=Link,ToolTip=name,Cursor=W.Input.Cursors.Hand};
            W.Automation.AutomationProperties.SetName(b,name);
            b.Click+=(_,_)=>click();DockPanel.SetDock(b,WC.Dock.Right);return b;
        }
        FrameworkElement Symbol(string device,InkBrush color){
            string data=device switch{
              "🖱"=>"M5,8 C5,0 19,0 19,8 L19,16 C19,24 5,24 5,16 Z M12,6 L12,10",
              "🎧"=>"M3,14 V11 C3,-1 21,-1 21,11 V14 M3,13 H7 V21 H5 Q3,21 3,19 Z M21,13 H17 V21 H19 Q21,21 21,19 Z",
              "⌨"=>"M2,5 H22 V19 H2 Z M6,9 H7 M11,9 H12 M16,9 H17 M6,12 H7 M11,12 H12 M16,12 H17 M8,15 H16",
              _=>"M2,6 H20 V18 H2 Z M22,10 V14 M6,10 V14 M10,10 V14 M14,10 V14"
            };
            var path=new W.Shapes.Path{Data=Geometry.Parse(data),Stroke=color,StrokeThickness=1.8,StrokeLineJoin=PenLineJoin.Round,StrokeStartLineCap=PenLineCap.Round,StrokeEndLineCap=PenLineCap.Round,Width=24,Height=24,HorizontalAlignment=MHA.Center,VerticalAlignment=VerticalAlignment.Center};
            return new Border{Child=path,Background=hc?W.SystemColors.WindowBrush:Brush("#83FFFFFF"),CornerRadius=new CornerRadius(13),Width=42,Height=42,VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(0,0,14,0)};
        }
        FrameworkElement Device(DevInfo d){
            bool known=d.Pct.HasValue&&double.IsFinite(d.Pct.Value)&&d.Pct.Value>=0&&d.Pct.Value<=100;
            bool stale=known&&(d.Offline||(DateTime.UtcNow-d.Seen).TotalMinutes>10);
            int pct=known?(int)Math.Round(d.Pct.Value):0;
            bool low=known&&!stale&&pct<=20;
            var color=hc?Fore:!known||stale?Sub:Brush(pct==0?"#B52837":low?"#AA500C":d.Emoji=="🖱"?"#007E72":d.Emoji=="🎧"?"#3366C0":"#6254AC");
            var seen=d.Seen.ToLocalTime();
            var time=seen.ToString(seen.Date==DateTime.Today?"HH:mm:ss":"MM/dd HH:mm");
            var note=!known?"暂未获取电量":stale?"超过 10 分钟未更新  ·  "+time: (pct==0?"电量耗尽  ·  ":low?"低电量  ·  ":"")+time+" 读取";
            string value=!known?"—":(stale?"上次 ":"")+pct+"%";
            var body=new DockPanel{Margin=new Thickness(20,11,21,11),Focusable=true,ToolTip=d.Name+"  "+value+"  "+note};
            W.Automation.AutomationProperties.SetName(body,(string)body.ToolTip);
            body.GotKeyboardFocus+=(_,_)=>{body.BringIntoView();((WC.ToolTip)body.Tag).IsOpen=true;};
            body.LostKeyboardFocus+=(_,_)=>((WC.ToolTip)body.Tag).IsOpen=false;
            body.Tag=new WC.ToolTip{Content=body.ToolTip,PlacementTarget=body,Placement=W.Controls.Primitives.PlacementMode.Top};
            body.Children.Add(Symbol(d.Emoji,color));
            var fields=new StackPanel();
            var top=new DockPanel{Height=30};
            var v=Label(value,stale?15:21,low?color:stale?Sub:Fore,true);v.Margin=new Thickness(9,0,0,0);
            if(!stale)v.FontFamily=new MFontFamily("Segoe UI");
            DockPanel.SetDock(v,WC.Dock.Right);top.Children.Add(v);
            top.Children.Add(Label(d.Name,15,Fore,true));fields.Children.Add(top);
            var track=new Grid{Height=6,Margin=new Thickness(0,6,0,7)};
            track.Children.Add(new Border{CornerRadius=new CornerRadius(3),Background=hc?W.SystemColors.WindowBrush:Brush("#19234661"),BorderThickness=new Thickness(hc||low&&pct==0?1:0),BorderBrush=color});
            if(stale||!known)track.Children.Add(new W.Shapes.Rectangle{StrokeDashArray=new DoubleCollection{3,3},Stroke=color,RadiusX=3,RadiusY=3,StrokeThickness=1});
            else if(pct>0){
                var fill=new Border{CornerRadius=new CornerRadius(3),HorizontalAlignment=MHA.Left,Background=hc?W.SystemColors.HighlightBrush:color};
                track.SizeChanged+=(_,_)=>fill.Width=track.ActualWidth*pct/100d;
                track.Children.Add(fill);
            }
            fields.Children.Add(track);fields.Children.Add(Label(note,12,low?color:Sub,low));body.Children.Add(fields);
            return body;
        }
        public void Popup(){
            new W.Interop.WindowInteropHelper(this).EnsureHandle();
            BuildContent();Show();if(!noActivate)Activate();
            if(SystemParameters.ClientAreaAnimation&&!hc)root.BeginAnimation(OpacityProperty,new DoubleAnimation(.55,1,TimeSpan.FromMilliseconds(135)));
        }
        public void BuildContent(){
            var devs=source()??new List<DevInfo>();
            var a=Screen.FromPoint(System.Windows.Forms.Cursor.Position).WorkingArea;
            var src=W.Interop.HwndSource.FromHwnd(new W.Interop.WindowInteropHelper(this).Handle);
            var m=src?.CompositionTarget?.TransformFromDevice??Media.Matrix.Identity;
            var box=new StackPanel();
            root.Child=null;
            if(list.Parent is WC.Panel previous)previous.Children.Remove(list);
            var header=new DockPanel{Height=55,Margin=new Thickness(20,0,12,0)};
            header.Children.Add(ControlButton("\uE711","关闭",Hide));
            var reload=ControlButton("\uE72C","刷新电量",()=>{if(!refreshing&&refresh!=null){refreshing=true;refresh();BuildContent();}});
            header.Children.Add(reload);
            int fresh=devs.Count(d=>d.Pct.HasValue&&!d.Offline&&(DateTime.UtcNow-d.Seen).TotalMinutes<=10);
            var count=Label(refreshing?"刷新中…":$"{fresh} / {devs.Count} 台有读数",12,Sub);count.Margin=new Thickness(0,0,10,0);DockPanel.SetDock(count,WC.Dock.Right);header.Children.Add(count);
            header.Children.Add(Label("设备电量",20,Fore,true));box.Children.Add(header);
            box.Children.Add(new Border{Height=1,Background=hc?Fore:Brush("#23224B68"),Margin=new Thickness(21,0,21,0)});
            var stack=new StackPanel();
            if(devs.Count==0)stack.Children.Add(new Border{Child=Label("正在读取设备电量…",14,Sub),Margin=new Thickness(21,18,21,18)});
            foreach(var d in devs)stack.Children.Add(Device(d));
            list.MaxHeight=Math.Max(92,Math.Min(480,a.Height*m.M22-116));
            list.Content=stack;box.Children.Add(list);root.Child=box;
            root.Measure(new W.Size(WidthDip,double.PositiveInfinity));Height=Math.Ceiling(root.DesiredSize.Height)+6;
            Left=a.Right*m.M11-Width-12;Top=a.Bottom*m.M22-Height-12;
        }
        public void Updated(){refreshing=false;if(IsVisible)BuildContent();}
    }
}

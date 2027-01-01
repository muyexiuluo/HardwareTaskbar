// 由 大龙虾 于 2026-09-04 创建，用于 HardwareTaskbar 悬浮窗定位与跟随逻辑
// 2026-09-04 改版（老大要求"直接在任务栏显示"）：
//   - 锚点 = Shell_TrayWnd 内的 TrayNotifyWnd（托盘区，实测 Win11 24H2 2560x1440:
//     Shell_TrayWnd=(0,1392)-(2560,1440)，TrayNotifyWnd=(2217,1392)-(2560,1440)）
//   - 位置 = 任务栏条内右对齐：x = 托盘左缘 - 窗宽 - 8，垂直贴任务栏条（条内顶部对齐），
//     不再贴在任务栏上方（旧 WPF 版 y=tbTop-h 飘在上方带黑块，老大不认）
//   - 窗口高 = 任务栏条高（DIP），双行内容在条内垂直居中
//   - 不允许鼠标拖动（老大 2026-09-04 要求）：位置永远锚定任务栏托盘区，无自由拖动
//   - "隐身"菜单：勾选=隐藏，取消勾选=显示；隐身态看门狗不定位不强制显示
//   - 保留：250ms 轮询任务栏矩形、Win+D 最小化恢复、WM_DISPLAYCHANGE、跨屏 DPI 换算
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using HardwareTaskbar.ViewModels;
using Color = System.Windows.Media.Color;
using Point = System.Windows.Point;

namespace HardwareTaskbar.Views;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm;
    private readonly DispatcherTimer _repositionTimer; // 250ms 轮询任务栏矩形（覆盖位置变化）
    private System.Windows.Controls.ContextMenu? _ctxMenu;

    /// <summary>当前隐身勾选态（文字右键菜单用）。</summary>
    public bool StealthState => _stealth;

    /// <summary>打开设置窗口（文字右键菜单用，与托盘同一入口）。</summary>
    public event Action? OpenSettingsRequested;

    /// <summary>退出（文字右键菜单用，与托盘同一入口）。</summary>
    public event Action? ExitRequested;

    /// <summary>右键菜单勾选态变化（托盘菜单同步用）。</summary>
    public event Action<bool>? StealthChangedFromMenu;

    /// <summary>把外部隐身变化同步到文字右键菜单的勾选项（托盘菜单切换后调用）。</summary>
    public void SyncStealthMenu(bool on)
    {
        if (_stealthMenuItem is not null) _stealthMenuItem.IsChecked = on;
    }

    private System.Windows.Controls.MenuItem? _stealthMenuItem;

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern IntPtr FindWindow(string? lpClassName, string? lpWindowName);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr childAfter, string? lpszClass, string? lpszWindow);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    // 取窗口类名（2026-10-13：全屏判定要排除桌面 shell 窗口）
    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    // ---- Z-order 强制置顶（2026-09-04：Win11 任务栏本体 + XAML 岛层都在 topmost 组，
    //      点击任务栏激活它 = 任务栏跳到 topmost 组最前 = 盖住本窗口；
    //      点"暂停→再暂停"能恢复是因为 WPF 重新 Show 会顶回最前，所以每 150ms
    //      无条件 SetWindowPos(HWND_TOPMOST) 把窗口抬回 topmost 组顶部，不移动不激活零闪烁）----
    private static readonly IntPtr HWND_TOPMOST = new(-1);
    private const uint SWP_NOSIZE = 0x0001, SWP_NOMOVE = 0x0002, SWP_NOACTIVATE = 0x0010;

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    // 不抢焦点：点任务栏时本窗口绝不能变成激活窗口（WS_EX_NOACTIVATE = 0x08000000）
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_NOACTIVATE = 0x08000000;

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    // 鼠标捕获（全屏拖动用，见 OnLButtonDown 注释）
    [DllImport("user32.dll")]
    private static extern IntPtr SetCapture(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    // ---- 被盖检测（2026-09-04：Win11 24H2 任务栏 XAML 岛层在 topmost 组里压住本窗口，
    //      SetWindowPos(HWND_TOPMOST) 抬不过去；唯一可靠恢复 = WPF 重走 Show 路径
    //      （老大手动"勾→取消暂停"能恢复就是这个原理）。每 150ms 用 WindowFromPoint
    //      检测窗口中心点，被别的窗口盖住就强制重显）----
    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int x; public int y; }

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(POINT pt);

    // 注意：GetDpiForWindow 是 Win10+ 的 user32.dll API（不是 shcore.dll）
    [DllImport("user32.dll")]
    private static extern int GetDpiForWindow(IntPtr hwnd, out uint dpiX, out uint dpiY);

    // 任务栏所在显示器的 DPI（定位换算必须用它，不能用窗口自己的 DPI——
    // 窗口跨屏时两边 DPI 不同，用窗口 DPI 会把任务栏矩形算飞，窗口飘到副屏）
    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags); // MONITOR_DEFAULTTONEAREST=2

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hMonitor, uint dpiType, out uint dpiX, out uint dpiY); // MD_EFFECTIVE_DPI=0

    // ---- 跟随任务栏生死（2026-09-08 老大定案：任务栏在=显示，任务栏收起=消失）----
    // 任务栏生死跟随需要：IsWindowVisible（Shell_TrayWnd 自动隐藏时不可见）
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);

    // 主显示器判定必须用 GetMonitorInfo（自包含，不依赖任何 WPF/WinForms 屏幕 API）。
    // 2026-09-08 事故根因：这里原来用 SystemParameters.PrimaryScreenHeight*dpi 当主屏高，
    // 但 PrimaryScreenHeight 是 DIP（@200% 缩放 = 960），×2.0 = 1920；而 Win11 24H2 对
    // Per-Monitor V2 进程返回的 GetWindowRect 是逻辑像素（任务栏实测 0..1392）。
    // 1392 > 1919 恒假 → TaskbarVisible 恒 false → Reposition/BumpTopmost/看门狗
    // 全部把窗口推到 (-32000) 且永远不回来（窗口坐标实锤 -21845,-21845，只剩托盘）。
    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public uint cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    /// <summary>任务栏当前是否可见（全屏检测的唯一依据：任务栏在=显示，收起=消失）。
    /// App 的 Explorer 看门狗与 BumpTopmost 的强制重显都看这个，避免和跟随逻辑打架。
    /// 判定：Shell_TrayWnd 可见 且 其矩形与主显示器矩形有交集（双保险防"推到屏外"假象）。</summary>
    public bool TaskbarVisible
    {
        get
        {
            IntPtr t = FindWindow("Shell_TrayWnd", null);
            if (t == IntPtr.Zero) return false;
            if (!IsWindowVisible(t)) return false;
            if (!GetWindowRect(t, out RECT tr)) return false;
            MONITORINFO mi = new();
            mi.cbSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf(typeof(MONITORINFO));
            IntPtr mon = MonitorFromWindow(t, 2); // MONITOR_DEFAULTTONEAREST
            if (mon == IntPtr.Zero || !GetMonitorInfo(mon, ref mi)) return false;
            RECT pr = mi.rcMonitor; // 主显示器矩形，与 tr 同为逻辑像素，可直接比较
            return tr.Top < pr.Bottom - 1 && tr.Bottom > pr.Top + 1;
        }
    }





    // ---- "全屏时隐藏"（2026-09-23 老大要求）：前台窗口覆盖整个其所在显示器 → 视为全屏。
    //      与 TaskbarVisible 组成 OR 条件驱动隐藏；无边框全屏/播放器 F/多数游戏全覆盖。
    //      ±2px 容差防 DPI 取整误差；只比窗口所在显示器（多显示器不误判）。----
    /// <summary>当前前台窗口是否处于全屏（矩形 ⊇ 其所在显示器矩形，±2px 容差）。</summary>
    public bool FullscreenActive
    {
        get
        {
            IntPtr fg = GetForegroundWindow();
            if (fg == IntPtr.Zero) return false;
            // 自己（透明窗口）在前台时不算全屏，省一次矩形比较
            var own = new WindowInteropHelper(this).Handle;
            if (fg == own) return false;
            // 裸桌面（开机啥都没开/Win+D）时前台窗口是桌面 shell 本身
            // （Progman，或其 WorkerW 子层），它的矩形 = 整个虚拟桌面，永远 ⊇ 屏幕，
            // 不加排除会导致空桌面被误判成全屏、面板被藏掉（2026-10-13 老大拍板修）。
            var cls = new StringBuilder(64);
            if (GetClassName(fg, cls, cls.Capacity) > 0)
            {
                string c = cls.ToString();
                if (c == "Progman" || c == "WorkerW") return false;
            }
            if (!GetWindowRect(fg, out RECT fr)) return false;
            IntPtr mon = MonitorFromWindow(fg, 2); // MONITOR_DEFAULTTONEAREST：窗口所在显示器
            if (mon == IntPtr.Zero) return false;
            MONITORINFO mi = new();
            mi.cbSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf(typeof(MONITORINFO));
            if (!GetMonitorInfo(mon, ref mi)) return false;
            RECT pr = mi.rcMonitor;
            const int tol = 2; // DPI 取整容差
            return fr.Left <= pr.Left + tol && fr.Top <= pr.Top + tol &&
                   fr.Right >= pr.Right - tol && fr.Bottom >= pr.Bottom - tol;
        }
    }

    /// <summary>"全屏时隐藏"配置开关（由 App 在配置变化时注入，150ms 轮询消费）。</summary>
    public bool HideOnFullscreen { get; set; }

    // ---- 全屏拖动（2026-11-01 老大要求）：全屏 + 不隐藏时窗口可鼠标拖动让开画面，
    //      拖过的位置写入 hwtb-drag.txt 由 App 合并进 config.json（持久化）；
    //      下次进全屏从记住位置出现，退出全屏由锚点差值检查自动拉回原位。
    //      2026-09-04 "任何情况都不允许拖拽" 仅被本场景解禁，非全屏锚定语义不变。----
    private bool _dragging;
    private Point _dragGrabOffset; // 按下点相对窗口左上角的偏移（DIP）

    // 整块文字区域的"透明命中底"：alpha=1/255，肉眼不可见。
    // 分层窗口按逐像素 alpha 做命中测试：alpha=0 鼠标穿透到下层，alpha>0 才交给本窗口；
    // 任务栏态和全屏态都铺上它：鼠标落在文字区域任意位置都能命中（不是只有字形像素）。
    private static readonly SolidColorBrush HitBrush = CreateHitBrush();
    private static SolidColorBrush CreateHitBrush()
    {
        var b = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0));
        b.Freeze();
        return b;
    }

    // 三态手型（2026-12-30 老大给图定版）：
    //   任务栏不可拖 = 小手指针；全屏可拖悬停 = 张开手掌；按住/拖动 = 握拳（手指短）。
    // 随程序发布在 Assets/Cursors/*.cur（Cursor(string,true) 按 DPI 选帧）；
    // 文件缺失/加载失败退回系统手型，不影响拖动。
    private static readonly Cursor PointerCursor = LoadCursorFile("hand-pointer.cur") ?? Cursors.Hand;
    private static readonly Cursor OpenHandCursor = LoadCursorFile("hand-open.cur") ?? Cursors.Hand;
    private static readonly Cursor GrabCursor = LoadCursorFile("hand-grab.cur") ?? Cursors.Hand;

    private static Cursor? LoadCursorFile(string fileName)
    {
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "Assets", "Cursors", fileName);
            return File.Exists(path) ? new Cursor(path, true) : null; // true = 按系统光标大小/DPI 选帧
        }
        catch
        {
            return null;
        }
    }

    /// <summary>全屏可见态（不隐藏时）：位置由记住的拖动位置接管，可拖动。</summary>
    public bool FullscreenDragMode => !HideOnFullscreen && FullscreenActive;

    /// <summary>上次拖到的位置（config 注入，DIP 虚拟屏幕坐标；null = 从未拖过）。</summary>
    public (double X, double Y)? FullscreenDragPos { get; set; }

    /// <summary>应处于隐藏态的统一判定（跟随任务栏 OR 全屏隐藏）。
    /// Reposition/BumpTopmost/PulseShow/App 看门狗共用，避免多处判断漂移。</summary>
    private bool ShouldBeHidden => !TaskbarVisible || (HideOnFullscreen && FullscreenActive);
    public MainWindow(MainViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        DataContext = vm;

        // 初始不显示，等定位成功再 Show
        Visibility = Visibility.Hidden;

        // 任务栏位置/分辨率变化 + Z-order 看门狗：150ms 轮询，变了就重定位，
        // 每轮无条件把窗口抬回 topmost 组最前（防任务栏 XAML 岛层盖住）；
        // 并跟随任务栏生死：任务栏收起时 Hide，回来时自动恢复（老大 2026-09-08 定案）
        _repositionTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(150) };
        _repositionTimer.Tick += (_, _) => Reposition();
        _repositionTimer.Start();

        // 系统 DPI 变化（缩放改变/多显示器移动）——lambda 避开 WinForms/WPF 类型名歧义
        SystemParameters.StaticPropertyChanged += (s, _) =>
        {
            _lastPos = null;
            Dispatcher.BeginInvoke(new Action(Reposition));
        };

        // Explorer 重启 → Shell_TrayWnd 消失再重现；250ms 轮询会自然恢复，
        // 但这里显式监听 WM_DISPLAYCHANGE 兜底
        SourceInitialized += (_, _) =>
        {
            var handle = new WindowInteropHelper(this).Handle;
            if (handle != IntPtr.Zero)
            {
                int ex = GetWindowLong(handle, GWL_EXSTYLE);
                SetWindowLong(handle, GWL_EXSTYLE, ex | WS_EX_NOACTIVATE);
            }
            HwndSource.FromHwnd(handle)?.AddHook(WindowProc);
        };

        // 非全屏：不允许鼠标拖动（老大 2026-09-04 要求），位置由 Reposition 锚定托盘区；
        // 全屏+不隐藏：允许拖动（2026-11-01，见 OnLButtonDown 的 FullscreenDragMode 判定）

        // 文字右键菜单（2026-09-13 老大要求，与托盘对齐：设置…/隐身/退出，无重置位置）
        BuildContextMenu();
        MouseRightButtonUp += OnRightClick;

        // 全屏拖动（2026-11-01）：事件接线；实际是否允许拖由 OnLButtonDown 里的
        // FullscreenDragMode 判定（非全屏/隐身一律不动，保持 2026-09-04 语义）
        MouseLeftButtonDown += OnLButtonDown;
        MouseMove += OnMouseMove;
        MouseLeftButtonUp += OnMouseUp;
        LostMouseCapture += OnMouseCaptureLost;
    }

    private void BuildContextMenu()
    {
        _ctxMenu = new System.Windows.Controls.ContextMenu();
        var settings = new System.Windows.Controls.MenuItem { Header = "设置…" };
        settings.Click += (_, _) => OpenSettingsRequested?.Invoke();
        _stealthMenuItem = new System.Windows.Controls.MenuItem { Header = "隐身" };
        _stealthMenuItem.Click += (_, _) =>
        {
            bool? cur = _stealthMenuItem.IsChecked;
            bool on = !(cur ?? false);
            _stealthMenuItem.IsChecked = on;
            StealthChangedFromMenu?.Invoke(on);
        };
        var exit = new System.Windows.Controls.MenuItem { Header = "退出" };
        exit.Click += (_, _) => ExitRequested?.Invoke();
        _ctxMenu.Items.Add(settings);
        _ctxMenu.Items.Add(_stealthMenuItem);
        _ctxMenu.Items.Add(new System.Windows.Controls.Separator());
        _ctxMenu.Items.Add(exit);
    }

    private void OnRightClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        // 只在文字命中处弹；空白透明区不响应（窗口本身逐像素 alpha，空白处点不到）
        _stealthMenuItem!.IsChecked = _stealth;
        _ctxMenu!.PlacementTarget = this;
        _ctxMenu.IsOpen = true;
        e.Handled = true;
    }

    private Point? _lastPos;

    /// <summary>清自定义位置，立即重新锚定到任务栏内右对齐。</summary>
    public void ResetPosition()
    {
        _lastPos = null;
        Reposition();
    }

    /// <summary>把窗口嵌到当前任务栏条内、右对齐锚定托盘区（屏幕底边或顶边，随任务栏位置）。</summary>
    private void Reposition()
    {
        UpdateHitRegionAndCursor();

        // 隐身：不定位、不强制显示（2026-09-04 修复：原来看门狗每 150ms 见窗口隐藏就强制
        // Visibility=Visible，把托盘"隐身"秒撤销，表现为点隐身不消失）
        if (_stealth) return;
        IntPtr taskbar = FindWindow("Shell_TrayWnd", null);
        if (taskbar == IntPtr.Zero) return; // Explorer 还没起来，下一轮再试
        if (!GetWindowRect(taskbar, out RECT r)) return;

        // 跟随任务栏生死（老大 2026-09-08 定案）：本窗依附任务栏显示，
        // 任务栏在（可见）→ 显示；任务栏收起（自动隐藏，全屏时系统会收起任务栏）→ 藏起来。
        // 不枚举任何应用窗口（之前 Z 序/前台窗口两版都被 Win11 常驻全屏层坑过）。
        // 不在屏幕上 → 隐藏（2026-09-23：应隐藏 = 任务栏收起 OR "全屏时隐藏"开启且前台窗口全屏）
        if (ShouldBeHidden)
        {
            if (Visibility == Visibility.Visible)
            {
                // 同隐身手法：物理移出屏幕再 Hide，防 DWM 残影
                Left = -32000;
                Top = -32000;
                _lastPos = null; // 任务栏回来时强制重新定位
                Hide();
            }
            return;
        }

        // Win+D/显示桌面会把 Topmost 窗口也最小化，必须每轮检测并恢复，
        // 否则窗口永久消失（Visibility 在最小化时仍是 Visible，旧看门狗抓不到）
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;

        // 用任务栏所在显示器的 DPI 把物理像素矩形换算成 DIP
        // （WPF 的 Left/Top 是虚拟屏幕 DIP 坐标，与窗口当前 DPI 无关）
        double tbDpi = GetTaskbarDpiScale(taskbar);
        double screenHPx = SystemParameters.PrimaryScreenHeight * tbDpi;
        // 任务栏在屏幕下半部分 → 底部任务栏；否则顶部
        bool taskbarAtBottom = r.Top > screenHPx / 2;
        double tbTop = r.Top / tbDpi;
        double tbH = (r.Bottom - r.Top) / tbDpi;

        // 锚点：托盘区 TrayNotifyWnd（旧版右对齐锚）；找不到时退化为任务栏右缘
        double anchorRight = r.Right / tbDpi;
        double anchorLeft = r.Right / tbDpi;
        IntPtr tray = FindWindowEx(taskbar, IntPtr.Zero, "TrayNotifyWnd", null);
        if (tray != IntPtr.Zero && GetWindowRect(tray, out RECT tr))
        {
            anchorLeft = tr.Left / tbDpi;
            anchorRight = tr.Right / tbDpi;
        }

        // 高度由内容自适应（WidthAndHeight），垂直居中于任务栏条内
        double winW = ActualWidth > 0 ? ActualWidth : 200;
        double winH = ActualHeight > 0 ? ActualHeight : 36;
        // 任务栏条内右对齐，紧贴托盘区（2026-09-04 老大要求：右缘贴系统托盘“向上箭头”；
        // 2026-10-24 老大要求再缩进 2 个汉字宽，随字号缩放：旧 gap=1字 → 新 gap=-1字，
        // 窗口是 AllowsTransparency 透明窗，伸入托盘区的一截是透明像素，点击可穿透，无副作用）
        double gap = _vm != null && _vm.FontSize > 0 ? -_vm.FontSize : 0;
        double x = anchorLeft - winW - gap;
        double y = taskbarAtBottom ? (tbTop + (tbH - winH) / 2) : (r.Bottom / tbDpi - tbH + (tbH - winH) / 2);

        // 全屏+不隐藏（2026-11-01 老大要求）：位置由"记住的拖动位置"接管，不再锚定托盘区。
        // 有记住位置→停在那里（幂等，每 tick 设同一值零闪烁）；无→走下方默认锚点。
        // 退出全屏：_lastPos 带着拖动位置，下方锚点差值检查自动拉回任务栏原位。
        // 2026-11-01 二轮修复：拖动中（_dragging）也必须在本分支 return，不能掉进下方
        // 默认锚点逻辑——旧版条件 `&& !_dragging` 导致拖动时 150ms tick 每轮把窗口
        // 拽回托盘锚点，与拖动互相打架 = 老大实测"无法拖动"的根因之一。
        if (FullscreenDragMode)
        {
            if (!_dragging && FullscreenDragPos is { } p)
            {
                Left = p.X; Top = p.Y; _lastPos = new Point(p.X, p.Y);
            }
            if (Visibility != Visibility.Visible)
                Visibility = Visibility.Visible;
            BumpTopmost();
            return;
        }

        if (_lastPos is null || Math.Abs(_lastPos.Value.X - x) > 0.5 || Math.Abs(_lastPos.Value.Y - y) > 0.5)
        {
            Left = x;
            Top = y;
            _lastPos = new Point(x, y);
            if (Visibility != Visibility.Visible)
                Visibility = Visibility.Visible;
        }
        // 位置没变但窗口被隐藏/最小化 → 补一次显示
        else if (Visibility != Visibility.Visible || WindowState == WindowState.Minimized)
        {
            if (WindowState == WindowState.Minimized)
                WindowState = WindowState.Normal;
            if (Visibility != Visibility.Visible)
                Visibility = Visibility.Visible;
        }

        // 每轮无条件抬 Z-order + 被盖检测：点任务栏后任务栏 XAML 岛层会盖住本窗口，
        // 检测窗口中心点被谁占着，不是自己就强制走 WPF 重显路径（唯一可靠的恢复手段）
        BumpTopmost();
    }

    /// <summary>隐身模式（托盘"隐身"勾选态）。
    /// 2026-09-04 修复：窗口嵌在任务栏条内时，单纯 Hide() 会让 DWM 保留该区域的旧合成帧
    /// （残影），直到任务栏被激活重绘才消失（老大实测：点隐身不立刻消失，点一下任务栏空白才消失）。
    /// 所以隐身 = 先物理移到屏幕外(-32000)再 Hide；取消 = 拉回锚点再 Show。</summary>
    private bool _stealth;
    /// <summary>当前是否处于手动隐身态（探针/诊断用）。</summary>
    public bool IsStealth => _stealth;
    public void SetStealth(bool on)
    {
        _stealth = on;
        if (on)
        {
            // 移到屏幕外：窗口离开屏幕，DWM 必须重绘任务栏区域，残影不可能留存
            Left = -32000;
            Top = -32000;
            _lastPos = null; // 取消隐身时强制重新定位
            Hide();
        }
        else
        {
            if (WindowState == WindowState.Minimized)
                WindowState = WindowState.Normal;
            // 先 Show（此时还在 -32000 屏外，用户看不到闪烁），再拉回任务栏锚点
            Show();
            Activate(); // WPF 重走显示路径 = 把窗口顶到 topmost 组最前
            _lastPos = null;
            Reposition();
        }
    }

    /// <summary>窗口在屏幕上的实际矩形（物理像素，隐身验证用；隐身态应在 -32000 屏外）。</summary>
    public (int L, int T, int R, int B)? GetWindowRectPx()
    {
        var h = new WindowInteropHelper(this).Handle;
        if (h == IntPtr.Zero) return null;
        return GetWindowRect(h, out var r) ? (r.Left, r.Top, r.Right, r.Bottom) : null;
    }

    /// <summary>把窗口抬回 topmost 组最前（不动位置不激活，零闪烁）。
    /// 点任务栏消失问题已验证此法有效（老大 19:27 确认）。不用 WindowFromPoint 被盖检测——
    /// WPF 透明窗口是逐像素 alpha 分层窗口，透明像素不参与命中测试，检测会误报
    /// （2026-09-04 实测 12s 误报 19 次 = 屏幕闪烁）。</summary>
    private void BumpTopmost()
    {
        if (_stealth) return; // 隐身：不显示不抬
        var h = new WindowInteropHelper(this).Handle;
        if (h == IntPtr.Zero) return;
        if (Visibility != Visibility.Visible)
        {
            // 被隐藏：预期隐藏（任务栏收起/全屏隐藏）时不恢复；否则恢复显示
            if (!ShouldBeHidden)
            {
                if (WindowState == WindowState.Minimized)
                    WindowState = WindowState.Normal;
                Show();
            }
            return;
        }
        SetWindowPos(h, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
    }

    /// <summary>更新整块文字区域的命中底和三态光标。隐身态清空，其余状态命中区常开。</summary>
    private void UpdateHitRegionAndCursor()
    {
        bool canDrag = FullscreenDragMode && !_stealth;
        if (_stealth)
        {
            TextHitArea.Background = null;
            Cursor = null;
            return;
        }
        // TextHitArea 包住整个 Grid（含 Grid 的 14,3 内边距），就是整块文字区域。
        // 用非零 alpha 的透明底让它参与分层窗口命中测试；1/255 肉眼不可见。
        // 普通任务栏也常开：这样非全屏时悬停才能显示第一种"指针手"。
        TextHitArea.Background = HitBrush;
        // 光标挂在 Window 上：文字区域内的字形/空隙/内边距命中后都用这里的状态。
        Cursor = canDrag ? (_dragging ? GrabCursor : OpenHandCursor) : PointerCursor;
    }

    /// <summary>重显脉冲：完整走 WPF Hide→Show→Activate 路径。
    /// 窗口在任务栏区域内首次 Show 时 DWM 不合成内容（空白透明，数据到了也不画），
    /// 必须一次完整重显才合成（与手动"暂停→取消"同原理）。启动后由 App 首帧调用两次。</summary>
    public void PulseShow()
    {
        if (_stealth || ShouldBeHidden) return; // 任务栏收起/全屏隐藏时不脉冲重显（与跟随逻辑一致）
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Hide();
        Show();
        Activate();
        var h = new WindowInteropHelper(this).Handle;
        if (h != IntPtr.Zero)
            SetWindowPos(h, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
    }

    /// <summary>任务栏所在显示器的有效 DPI 比例（物理像素 → DIP 的除数）。</summary>
    private static double GetTaskbarDpiScale(IntPtr taskbarHwnd)
    {
        IntPtr mon = MonitorFromWindow(taskbarHwnd, 2); // MONITOR_DEFAULTTONEAREST
        if (mon != IntPtr.Zero && GetDpiForMonitor(mon, 0, out uint dpiX, out _) == 0 && dpiX > 0)
            return dpiX / 96.0;
        return 1.0;
    }

    private double GetDpiScale()
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (handle != IntPtr.Zero && GetDpiForWindow(handle, out uint dpiX, out _) == 0)
            return dpiX / 96.0;
        return 1.0;
    }

    // ---- 全屏拖动鼠标处理（2026-11-01；2026-12-30 三态手型：
    //      任务栏不可拖 = 指针手；全屏可拖悬停 = 张手；按住/拖动 = 握拳）----
    private void OnLButtonDown(object sender, MouseButtonEventArgs e)
    {
        // 只在全屏可见态允许拖（非全屏/隐身/隐藏时保持原"不许拖"语义）；
        // 此时整块文字区域都已由 UpdateHitRegionAndCursor 打开命中，按下位置不必落在字形上
        if (!FullscreenDragMode || _stealth) return;
        _dragging = true;
        // 抓握光标：Window.Cursor 与全局 OverrideCursor 双保险，按住瞬间从张手切握拳，
        // 拖动到窗口外也保持握拳（ReleaseMouseCapture 前一直有效）
        Cursor = GrabCursor;
        Mouse.OverrideCursor = GrabCursor;
        Mouse.UpdateCursor();
        // 抓取偏移 = 抓取点在窗口坐标系（DIP）内的位置，全程只用窗口相对量：
        // PointToScreen 在 Per-Monitor V2 下返回物理像素，与 Left/Top（虚拟屏 DIP）不同系，
        // 混用在非 100% 缩放下拖动不 1:1 跟手。
        _dragGrabOffset = e.GetPosition(this);
        // 捕获：本窗口是 AllowsTransparency + WS_EX_NOACTIVATE，Win32 SetCapture 保证
        // 光标移出窗口后 WM_MOUSEMOVE 仍路由到本窗口（拖动不丢失）
        var hd = new WindowInteropHelper(this).Handle;
        if (hd != IntPtr.Zero) SetCapture(hd);
        CaptureMouse();
    }

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        if (!_dragging) return;
        // 窗口新位置 = 当前位置 + (鼠标窗口内当前位置 - 抓取点窗口内位置)；
        // 两个量同在窗口 DIP 系，差值直接可用，任意缩放/多显示器都精确跟手
        Point cur = e.GetPosition(this);
        double nx = Left + (cur.X - _dragGrabOffset.X);
        double ny = Top + (cur.Y - _dragGrabOffset.Y);
        // 夹进虚拟屏幕：防止拖丢（SystemParameters 虚拟屏 = WPF DIP 坐标系）
        nx = Math.Clamp(nx, SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenWidth - ActualWidth);
        ny = Math.Clamp(ny, SystemParameters.VirtualScreenTop, SystemParameters.VirtualScreenHeight - ActualHeight);
        Left = nx; Top = ny; _lastPos = new Point(nx, ny); // _lastPos 同步，tick 在拖动分支不再动位置
    }

    private void OnMouseUp(object sender, MouseButtonEventArgs e)
    {
        EndDrag(rememberPosition: true);
    }

    /// <summary>鼠标捕获被系统打断（Alt+Tab/窗口隐藏等）时也要复位抓握光标与拖动状态。</summary>
    private void OnMouseCaptureLost(object sender, MouseEventArgs e)
    {
        EndDrag(rememberPosition: true);
    }

    private void EndDrag(bool rememberPosition)
    {
        if (!_dragging) return;
        _dragging = false;
        Mouse.OverrideCursor = null; // 抓握态只在按住期间
        if (IsMouseCaptured) ReleaseMouseCapture();
        var hu = new WindowInteropHelper(this).Handle;
        if (hu != IntPtr.Zero) ReleaseCapture();
        if (rememberPosition)
        {
            // 立即同步内存记住位置：App 看门狗回写 config 有最长 1s 延迟，
            // 不同步的话松手后下一次 tick 会用旧位置把窗口拽回去闪一下
            FullscreenDragPos = (Left, Top);
            WriteDragPosFile(); // 持久化：App 看门狗消费后合并进 config.json
        }
        // 松手/失焦后恢复悬停张手（或非可拖态的无手型）
        UpdateHitRegionAndCursor();
        Mouse.UpdateCursor();
    }

    /// <summary>把当前拖动位置写入 hwtb-drag.txt 控制文件（exe 同目录，
    /// App 的 1s 看门狗消费并合并进 config.json——本进程是提权的，配置落盘统一走 App 侧）。</summary>
    private void WriteDragPosFile()
    {
        try
        {
            File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "hwtb-drag.txt"),
                $"{Left:F1},{Top:F1}");
        }
        catch
        {
            // 写失败不致命：本次运行内位置仍生效
        }
    }

    private const int WM_DISPLAYCHANGE = 0x007E;
    private IntPtr WindowProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_DISPLAYCHANGE)
        {
            _lastPos = null;
            Dispatcher.BeginInvoke(new Action(Reposition));
        }
        return IntPtr.Zero;
    }

    protected override void OnClosed(EventArgs e)
    {
        _repositionTimer.Stop();
        base.OnClosed(e);
    }
}

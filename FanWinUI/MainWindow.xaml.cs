using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using FanUi.Controls;
using FanUi.Services;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using System.Threading.Tasks;
using Microsoft.UI.Input;
using Windows.Graphics;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Controls.Primitives;
using Windows.UI;
using WinRT.Interop;
using FanCtrl;

namespace FanUi
{
    public sealed partial class MainWindow : Window
    {
        // ---- 内核 / 后端 ----
        private DispatcherTimer _controlTimer;
        private DispatcherTimer _sampleTimer;
        private DispatcherTimer _slowTimer;

        private bool _coreOk;
        private bool _autoRun;
        private int _pollSec = 3;
        // 异常事件快照：内存里滚 3 分钟，触发时落盘到程序目录 events\（数量/体积都有上限）
        private readonly Services.EventLog _events = new Services.EventLog();
        private DateTime _updateChecked = DateTime.MinValue;
        private bool _updateBusy;
        private int _presetMode = 2;      // 0 安静 1 性能 2 自定义
        private int _pwrPreset = -1;
        private int _pwrSlow = 54, _pwrFast = 70, _pwrTctl = 87;
        private bool _tctlCustom;
        // 防还原：记录用户最后一次写入的目标值，定时比对漂移后重写
        private bool _keepOn;
        private int _keepTick;
        private bool _dark = true;
        // 空值表示使用默认品牌红；非空保存为不带 # 的 RRGGBB。
        private string _accentHex;
        private bool _curveDirty;
        private bool _loadingCurve;
        private int[] _customValues;
        private int[] _customValues2;
        // 「同时控制」用的那条统一曲线。独立控制的两条（_customValues/_customValues2）与它分开保存，
        // 这样在 独立 → 同时 → 独立 来回切换后，两条独立曲线不会被统一曲线覆盖成一样的。
        private int[] _unifiedValues;
        // 曲线模式：false = 一条曲线管两个风扇（默认，和旧版行为一致）；true = 每个风扇各一条。
        private bool _curveSplit;
        private string _barStartHex, _barEndHex;
        private static readonly Windows.UI.Color DefaultBarStart = Windows.UI.Color.FromArgb(255, 0x2F, 0x5B, 0xFF);
        private static readonly Windows.UI.Color DefaultBarEnd = Windows.UI.Color.FromArgb(255, 0xFF, 0x1A, 0x2E);
        // 分控时当前正在编辑哪一路（0 = 风扇 1，1 = 风扇 2），只影响界面显示。
        private int _curveFanSel;

        // 各档位曲线（升序温度：待机 … >95）
        private static readonly int[] PerfCurveArr = { 25, 30, 35, 40, 45, 50, 55, 58, 60, 60, 60, 60, 60, 60 };
        private static readonly int[] QuietCurveArr = { 0, 0, 0, 0, 8, 12, 16, 22, 28, 34, 40, 46, 52, 60 };
        private bool _autoReloadCfg;
        private bool _autoStartWanted;
        private bool _bootNoUac = true;     // 仅Direct：true = 计划任务（不弹 UAC），false = 注册表 Run（弹 UAC）
        private DateTime _cfgStamp = DateTime.MinValue;

        private Ryzen.Info _pwr;

        /// <summary>SMU 读到的功耗/温度墙是否可信。刚开机 PM 表还没准备好时会给出垃圾值（-1 或 1e38），
        /// 这时不能拿去填数字框，也不能拼成「持续 1e38 W」这种字符串。</summary>
        private bool PwrLimitsOk => _pwr != null
            && _pwr.SlowLimit > 5 && _pwr.SlowLimit < 500
            && _pwr.FastLimit > 5 && _pwr.FastLimit < 500
            && _pwr.TctlLimit > 30 && _pwr.TctlLimit < 130;

        // ---- 内存 ----
        private long _memThreshold = 90;
        private bool _uiReady;
        private bool _memAuto;
        private DateTime _lastClean = DateTime.MinValue;

        //  自动清理要「晚一点、稳一点」才动手：界面刚打开就清，正好赶上界面重绘最吃页的时候，
        //  整个程序会被自己的清理拖住，看起来就是「一打开就卡」。
        //  _memArmAt 之前一律不清；阈值还要连续命中 _memOverStreak 次（2 秒一次）才算真的高。
        private DateTime _memArmAt = DateTime.Now.AddSeconds(60);
        private int _memOverStreak;

        // ---- 托盘 ----
        private TrayIcon _tray;
        private bool _exiting;

        // ---- ini ----
        private readonly string _iniPath = Path.Combine(AppContext.BaseDirectory, "ui.ini");

        public MainWindow()
        {
            InitializeComponent();
            Title = "REDMI G PRO 2022 FanController";
            try { HomeScroll.ViewChanged += SnapScrollOffset; SettingsScroll.ViewChanged += SnapScrollOffset; } catch { }
            _startHidden = HasTrayArg();
            _allowShow = !_startHidden;
            // 托盘启动时窗口从头到尾没显示过，直接按"不可见"算，别白跑界面刷新和帧动画
            _uiVisible = !_startHidden;
            ResizeForDpi();
            HookMinSize();
            MigrateOldConfigFiles();
            LoadSettings();
            ApplyTheme();
            try
            {
                var ico = System.IO.Path.Combine(AppContext.BaseDirectory, "app.ico");
                if (System.IO.File.Exists(ico)) AppWindow.SetIcon(ico);
            }
            catch { }

            HookTray();
            HookTpHotkey();
            UpdateHotkeyUi();
            RootGrid.Loaded += (s, e) =>
            {
                _uiReady = true;
                UpdateRootScale(new Windows.Foundation.Size(RootGrid.ActualWidth, RootGrid.ActualHeight));
            };
            HookClose();

            if (_startHidden)
            {
                // App.OnLaunched 不会激活窗口，这里再确保它没被显示过。
                try { AppWindow.Hide(); } catch { }
                // 开机自启进托盘：等初始化完全落定后把工作集压回页面文件，
                // 常驻内存能从 ~160 MB 降到几十 MB（页面需要时会自动读回来）。
                var trimTimer = new Microsoft.UI.Xaml.DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
                trimTimer.Tick += (s8, e8) =>
                {
                    trimTimer.Stop();
                    Services.MemTrim.TrimSelf();
                };
                trimTimer.Start();
            }
            ApplyButtonHovers();
            _svcPanelShown = SvcPanel != null && SvcPanel.Visibility == Visibility.Visible;
            TxtAboutVer.Text = "REDMI G PRO 2022 FanController   v"
                + typeof(MainWindow).Assembly.GetName().Version.ToString(2);

            // 标题栏那两个按钮在非客户区，必须等布局出来才有正确的矩形，
            // 否则开机第一帧拿到的全是 0，穿透区是空的，鼠标事件就进不来。
            RootGrid.Loaded += (s4, e4) => UpdateTitleBarPassthrough();
            TopBar.SizeChanged += (s5, e5) => UpdateTitleBarPassthrough();
            RootGrid.SizeChanged += (s6, e6) => UpdateTitleBarPassthrough();

            EnsureAllButtonsPainted(Content as DependencyObject);
            RootGrid.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler((s7, e7) =>
            {
                var np = e7.GetCurrentPoint(RootGrid).Position;
                if (np.X == _lastPtr.X && np.Y == _lastPtr.Y) return;   // 子元素平移也会触发 Moved，位置没变就免扫
                _lastPtr = np;
                long nowMs = Environment.TickCount64;
                if (nowMs - _lastSweepMs < 16) return;                  // 最多每秒 60 次
                _lastSweepMs = nowMs;
                SweepHover(np);
            }), true);
            RootGrid.PointerExited += (s8, e8) =>
            {
                _lastPtr = new Windows.Foundation.Point(-99999, -99999);
                SweepHover(_lastPtr);
            };
            // 指针不动、界面自己动了（比如内存数字变长把按钮顶走）：用最后的位置重新判定一次。
            // 这是「鼠标明明不在按钮上，按钮却一直放大着」的根治办法。
            _sliders.Clear();
            foreach (var sl in new FrameworkElement[] { NumSlowW, NumFastW, NumTctlW, NumMemThreshold })
                if (sl is Controls.FlatSlider fs) _sliders.Add(fs);

            RootGrid.LayoutUpdated += (s10, e10) =>
            {
                _rectDirty = true;                    // 位置可能变了，矩形缓存作废（真正重算推迟到下次扫描）
                long now = Environment.TickCount64;
                if (now - _lastSweepMs < 120) return;
                if (!AnyButtonOver()) return;         // 没人悬停就不用扫，省开销
                _lastSweepMs = now;
                SweepHover(_lastPtr);
            };

            _hoverTimer = new Microsoft.UI.Xaml.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1000) };
            _hoverTimer.Tick += (s9, e9) => { _rectDirty = true; ReassertPaints(); };
            _hoverTimer.Start();
            // 模板化控件（对话框、NumberBox 内部按钮）在 Loaded 之后才成型，再补一次
            RootGrid.Loaded += (s3, e3) =>
            {
                EnsureAllButtonsPainted(Content as DependencyObject);
                // 首页内容超过一屏后，首轮布局会把 ScrollViewer 带到中间：载入后把位置拉回顶部
                ResetHomeScrollTop();
                var scrollFix = new Microsoft.UI.Xaml.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
                scrollFix.Tick += (s5, e5) => { scrollFix.Stop(); ResetHomeScrollTop(); };
                scrollFix.Start();
            };
            MemBarHost.SizeChanged += (s2, e2) => RefreshMemBar();

            ShowCurveForMode();
            Curve.ValuesChanged += (s, e) =>
            {
                if (_loadingCurve) return;
                if (_presetMode == 2)
                {
                    // 同控时编辑的是统一曲线，不能写到独立控制的风扇 1 曲线上。
                    if (_curveSplit) _customValues = Curve.GetValues();
                    else _unifiedValues = Curve.GetValues();
                }
                _curveDirty = true;
                RefreshApplyButton();
            };
            Curve2.ValuesChanged += (s, e) =>
            {
                if (_loadingCurve) return;
                if (_presetMode == 2 && _curveSplit) _customValues2 = Curve2.GetValues();
                _curveDirty = true;
                RefreshApplyButton();
            };

            _coreOk = InitCore();
            ApplyPlatformUi();
            ApplyCurveModeToCore();
            // 重启后界面上的「安静/性能」只是从 ini 恢复了变量，内核却是从 FanSetting.cfg 读的旧曲线：
            // 按记住的档位重新套一次，界面显示的档位和内核实跑的曲线才对得上。
            if (_coreOk) ApplyFanPreset(_presetMode);

            BuildTimers();
            UpdateAll();

            // 观感：卡片投影（失败自动忽略）
            Effects.CardShadows(CardMonitor, CardPower, CardMemClean, CardPerf, CardTools);

            KillKeyboard();

            // 进场：左栏卡片依次上浮淡入，右栏曲线卡随后
            try
            {
                int k = 0;
                if (LeftStack != null)
                    foreach (var child in LeftStack.Children)
                        if (child is FrameworkElement fe) Motion.FadeUp(fe, 40 * (k++), 14);
                Motion.FadeUp(CurveCard, 40 * k + 20, 14);
            }
            catch { }
        }

        // =========================================================================================
        //  窗口尺寸 / DPI
        // =========================================================================================
        private void ResizeForDpi()
        {
            try
            {
                IntPtr hwnd = WindowNative.GetWindowHandle(this);
                double scale = GetDpiForWindow(hwnd) / 96.0;
                if (scale < 1.0) scale = 1.0;

                var id = Win32Interop.GetWindowIdFromWindow(hwnd);
                var appWindow = AppWindow.GetFromWindowId(id);
                appWindow.ResizeClient(new Windows.Graphics.SizeInt32(
                    (int)Math.Round(1120 * scale), (int)Math.Round(800 * scale)));
            }
            catch { }
        }

        [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr hwnd);

        // =========================================================================================
        //  整窗等比缩放：按窗口高度换算缩放系数，宽高都跟着放大，不留大片空白
        //  设计基准 1120 x 800，缩放范围 0.8 ~ 1.8
        // =========================================================================================
        private const double DesignH = 800.0;

        private void OnRootSizeChanged(object sender, SizeChangedEventArgs e)
        {
            UpdateRootScale(e.NewSize);
        }

        private void UpdateRootScale(Windows.Foundation.Size size)
        {
            try
            {
                if (size.Width < 10 || size.Height < 10) return;
                double s = Math.Clamp(size.Height / DesignH, 0.8, 1.8);
                RootScale.ScaleX = s;
                RootScale.ScaleY = s;
                ScaleHost.Width = size.Width / s;
                ScaleHost.Height = size.Height / s;
            }
            catch { }
        }

        // =========================================================================================
        //  平台适配
        //  酷睿版固件只开放了 Bitland WMI：能读温度和转速、能切四档性能模式 / 按键锁 / 显卡模式，
        //  但没有风扇读写入口，功耗墙也是 Ryzen SMU 独有的。所以这两张卡整个收起来。
        // =========================================================================================
        private void ApplyPlatformUi()
        {
            if (!PlatformInfo.IsIntel) return;

            try { CardPower.Visibility = Visibility.Collapsed; } catch { }   // 功耗上限（Ryzen SMU）
            try { CardTools.Visibility = Visibility.Collapsed; } catch { }   // 风扇模式 + 曲线设定
            try { BtnEcCal.Visibility = Visibility.Collapsed; } catch { }    // 风扇控制校准

            // 两张卡收起后原地留两个坑，把剩下的两张往前挪：性能模式、内存清理并排在第二行。
            try
            {
                Grid.SetRow(CardPerf, 1);
                Grid.SetColumn(CardPerf, 0);
                Grid.SetRow(CardMemClean, 1);
                Grid.SetColumn(CardMemClean, 1);
                CardMemClean.Margin = new Thickness(0);
            }
            catch { }
        }

        private string _scopeNote;
        private bool _svcPanelShown;

        // 服务面板原本是否显示（不适配时临时收起，恢复时按这个还原）

        /// <summary>
        /// 内核判定“本机不在适配范围”（别的品牌 / 固件没有 Bitland WMI）时，把数据卡片全收起来、
        /// 只留一条说明——否则窗口里是一堆永远不会变的空数字，看起来像程序坏了。
        /// 状态没变化就直接返回，避免每秒重排一次布局。
        /// </summary>
        private void ApplyScopeNotice(string note)
        {
            note = note ?? "";
            if (string.Equals(note, _scopeNote)) return;
            _scopeNote = note;
            bool outOfScope = note.Length > 0;
            try
            {
                ScopeNotice.Visibility = outOfScope ? Visibility.Visible : Visibility.Collapsed;
                if (outOfScope) TxtScopeNotice.Text = note;
                foreach (var card in new FrameworkElement[] { CardMonitor, CardPower, CardPerf, CardTools })
                    if (card != null) card.Visibility = outOfScope ? Visibility.Collapsed : Visibility.Visible;

                // 不适配的机器上「硬件开关」页（热键 / 睿频 / 显卡模式）也没有意义，整页收起来
                if (BtnNavSwitch != null) BtnNavSwitch.Visibility = outOfScope ? Visibility.Collapsed : Visibility.Visible;
                if (outOfScope && _navPage == "switch") ShowPage("home");

                // 设置页：只留说明 + 关于 + 退出程序
                if (ScopeNoticeSet != null) ScopeNoticeSet.Visibility = outOfScope ? Visibility.Visible : Visibility.Collapsed;
                // 外观与诊断是独立工具页，不因机器不适配风扇内核而收起。
                if (SettingsRunBlock != null) SettingsRunBlock.Visibility = outOfScope ? Visibility.Collapsed : Visibility.Visible;
                if (BtnReloadCfg != null) BtnReloadCfg.Visibility = outOfScope ? Visibility.Collapsed : Visibility.Visible;
                if (SvcPanel != null) SvcPanel.Visibility = (!outOfScope && _svcPanelShown) ? Visibility.Visible : Visibility.Collapsed;
                if (BtnEcCal != null) BtnEcCal.Visibility = outOfScope ? Visibility.Collapsed : Visibility.Visible;   // 不适配时不开放 EC 校准

                if (!outOfScope) ApplyPlatformUi();   // 恢复成正常机器时，重新按平台收一遍卡片
            }
            catch { }
        }

        // =========================================================================================
        //  内核初始化
        // =========================================================================================
        private bool InitCore()
        {
            CoreStatus st;
            try { st = FanCtrl.Core.Initialize(); }
            catch (Exception ex)
            {
#if DIRECT
                SetStatusPersistent("风扇内核初始化失败：" + ex.Message, warn: true);
#else
                SetStatusPersistent("风扇服务 RedmiFanService 未运行：" + ex.Message, warn: true);
#endif
                return false;
            }

            if (st != CoreStatus.Ready)
            {
                SetStatusPersistent(FanCtrl.Core.StatusText, warn: true);
                return false;
            }

            // 温度源：0 = 直接用内核的 _temp1/_temp2（现在两位都来自 BIOS WMI 功能 9）
            try { FanCtrl.Core.SetTempSource(0); } catch { }

            _autoRun = true;
            SetStatusPersistent("自动调速：运行中", warn: false);
            return true;
        }

        // =========================================================================================
        //  定时器
        // =========================================================================================
        private void BuildTimers()
        {
            // 控制节拍：每 250 ms 跑一次 autoControl。
            _controlTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
            _controlTimer.Tick += OnControlTick;

            _sampleTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(_pollSec) };
            _sampleTimer.Tick += OnSampleTick;

            _slowTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            _slowTimer.Tick += OnSlowTick;

            // 性能模式回读：窗口开着时 1 秒一次（Fn+K 切完基本立刻能看到），收进托盘后 6 秒一次省事
            _perfTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _perfTimer.Tick += OnPerfTick;

            _controlTimer.Start();
            _sampleTimer.Start();
            _slowTimer.Start();
            _perfTimer.Start();

            RefreshAutoStartAsync();
            RefreshPerfMode();
            RefreshSwitchUi();
            CheckUpdate();
        }

        // =========================================================================================
        //  性能模式（BIOS/EC 的 WMI 命令 8：静谧 / 均衡 / 极速 / 狂派）
        // =========================================================================================
        private Microsoft.UI.Xaml.DispatcherTimer _perfTimer;
        private int _perfMode = -1;          // -1 = 没读到
        private bool _perfReading;
        private long _perfStamp;
        private int _perfLogged = -99;

        private void RefreshPerfMode()
        {
            if (_perfReading) return;
            _perfReading = true;
            Task.Run(() =>
            {
                int m = MiWmi.GetMode();
                DispatcherQueue.TryEnqueue(() =>
                {
                    _perfReading = false;
                    _perfMode = m;
                    UpdatePerfUi();
                });
            });
        }

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        private void OnPerfTick(object sender, object e)
        {
            try
            {
                // 窗口在后台/托盘里就不必每秒问 BIOS
                bool shown = IsWindowVisible(WindowNative.GetWindowHandle(this));
                long now = Environment.TickCount64;
                if (!shown && now - _perfStamp < 6000) return;
                _perfStamp = now;
                RefreshPerfMode();
                // 页面可见时每 5 秒回读一次：内核自修复了地址，这里会自己变过来
                if (_navPage == "diagnostics" && !_diagCleared && (++_ecMapTick % 5) == 0)
                    UpdateEcMapLine();
            }
            catch { }
        }

        private void UpdatePerfUi()
        {
            try
            {
                _perfLogged = _perfMode;
                var map = new[] { BtnPm0, BtnPm1, BtnPm2, BtnPm3 };
                for (int i = 0; i < map.Length; i++)
                {
                    bool on = i == _perfMode;
                    PaintButton(map[i], on ? _cVioletTint : _cOutline,
                                on ? _hovVioletTint : HovOutline,
                                on ? _prsVioletTint : PrsOutline);
                    map[i].Foreground = on
                        ? new SolidColorBrush(_cVioletA)
                        : (Brush)Application.Current.Resources["TextDim"];
                    map[i].BorderBrush = on
                        ? new SolidColorBrush(_cVioletA)
                        : (Brush)Application.Current.Resources["CardBorder"];
                }

            }
            catch { }
        }

        private async void OnPerfMode(object sender, RoutedEventArgs e)
        {
            if (!(sender is Button b) || !(b.Tag is string tag)) return;
            await SetPerfModeAsync(int.Parse(tag));
        }

        /// <summary>托盘二级菜单点选的性能模式（界面上的按钮和它走同一条路）。</summary>
        private async void ApplyPerfModeFromTray(int idx)
        {
            try { await SetPerfModeAsync(idx); }
            catch { }
        }

        private async Task SetPerfModeAsync(int idx)
        {
            if (idx < 0 || idx >= MiWmi.ModeNames.Length) return;
            if (idx == _perfMode) return;

            bool ok = await Task.Run(() => MiWmi.SetMode(idx));
            if (ok)
            {
                _perfMode = idx;
                UpdatePerfUi();
                SetStatus("性能模式已切到「" + MiWmi.ModeNames[idx] + "」", false);
            }
            else
            {
                RefreshPerfMode();
                SetStatus("「" + MiWmi.ModeNames[idx] + "」没生效（极速/狂派通常要插原装圆口电源，也可能被智控中心占用）", true);
            }
        }

        // =========================================================================================
        //  整机开关（显卡模式 / 按键锁 / 睿频）——都是 BIOS 的 WMI 接口 + 电源选项，无需额外驱动
        // =========================================================================================
        private int _gpuMode = -1;          // 当前实际生效：0 混合 / 1 直连 / -1 读不到
        private int _gpuPending = -1;       // 已改、还没重启
        private bool _swReading;
        private bool _gpuBusy;
        private bool _turboBusy;

        private void RefreshSwitchUi()
        {
            if (_swReading) return;
            _swReading = true;
            Task.Run(() =>
            {
                int gpu = MiWmi.GetGpuMode();
                int tp = MiWmi.GetKey(MiWmi.KeyTouchpad);
                int win = MiWmi.GetKey(MiWmi.KeyWinKey);
                int turbo = TurboSwitch.Get();
                DispatcherQueue.TryEnqueue(() =>
                {
                    _swReading = false;
                    if (gpu >= 0) _gpuMode = gpu;
                    UpdateGpuUi();
                    SetChip(ChkTouchpad, tp);
                    SetChip(ChkWinKey, win);
                    if (turbo >= 0)
                    {
                        _turboBusy = true;
                        SwTurbo.IsOn = turbo == 1;
                        _turboBusy = false;
                    }
                    TxtTurbo.Text = turbo < 0 ? "CPU 睿频（读不到）"
                        : turbo == 1 ? "CPU 睿频 · 已开启" : "CPU 睿频 · 已关闭";
                });
            });
        }

        private void UpdateGpuUi()
        {
            try
            {
                var map = new[] { BtnGpu0, BtnGpu1 };
                int eff = _gpuPending >= 0 ? _gpuPending : _gpuMode;
                for (int i = 0; i < map.Length; i++)
                {
                    bool on = i == eff;
                    PaintButton(map[i], on ? _cVioletTint : _cOutline,
                                on ? _hovVioletTint : HovOutline,
                                on ? _prsVioletTint : PrsOutline);
                    map[i].Foreground = on
                        ? new SolidColorBrush(_cVioletA)
                        : (Brush)Application.Current.Resources["TextDim"];
                    map[i].BorderBrush = on
                        ? new SolidColorBrush(_cVioletA)
                        : (Brush)Application.Current.Resources["CardBorder"];
                }

            }
            catch { }
        }

        private void SetChip(ToggleButton t, int state)
        {
            if (t == null) return;
            PaintChip(t);
            if (state < 0) { t.IsEnabled = false; t.Opacity = 0.5; return; }
            t.IsEnabled = true;
            t.Opacity = 1;
            bool on = state == 1;
            if (t.IsChecked != on) t.IsChecked = on;
        }

        private async void OnGpuMode(object sender, RoutedEventArgs e)
        {
            if (_gpuBusy || !(sender is Button b) || !(b.Tag is string tag)) return;
            int idx = int.Parse(tag);
            if (idx == (_gpuPending >= 0 ? _gpuPending : _gpuMode)) return;

            _gpuBusy = true;
            bool ok = await Task.Run(() => MiWmi.SetGpuMode(idx));
            _gpuBusy = false;
            if (ok)
            {
                _gpuPending = idx == _gpuMode ? -1 : idx;
                UpdateGpuUi();
                SetStatus(_gpuPending < 0
                    ? "显卡模式已还原为当前值"
                    : "显卡模式已改为「" + (idx == 1 ? "独显直连" : "混合模式") + "」，重启后生效", false);
            }
            else
            {
                UpdateGpuUi();
                SetStatus("显卡模式没写进去（需要管理员权限，或本机没有这个 BIOS 接口）", true);
            }
        }

        private async void OnKeyLock(object sender, RoutedEventArgs e)
        {
            if (!(sender is ToggleButton t) || !(t.Tag is string tag)) return;
            byte sub = byte.Parse(tag);
            bool want = t.IsChecked == true;
            string name = sub == 0 ? "触控板锁" : "Win 键锁";
            bool ok = await Task.Run(() => MiWmi.SetKey(sub, want));
            if (ok)
            {
                PaintChip(t);
                SetStatus(name + (want ? " 已开启" : " 已关闭"), false);
            }
            else
            {
                t.IsChecked = !want;
                PaintChip(t);
                SetStatus(name + " 没写进去（需要管理员权限）", true);
            }
        }

        private async void OnTurboToggled(object sender, RoutedEventArgs e)
        {
            if (_turboBusy) return;
            bool on = SwTurbo.IsOn;
            bool ok = await Task.Run(() => TurboSwitch.Set(on));
            TxtTurbo.Text = "CPU 睿频 · " + (ok ? (on ? "已开启" : "已关闭") : "没改成功");
            if (!ok)
            {
                _turboBusy = true;
                SwTurbo.IsOn = !on;
                _turboBusy = false;
                SetStatus("睿频开关没写进去（电源计划被别的软件锁定？）", true);
            }
            else
            {
                SetStatus(on ? "CPU 睿频已开启，立即生效" : "CPU 睿频已关闭，频率不再超基频", false);
            }
        }

        // =========================================================================================
        //  页面切换：左侧导航 6 页，同一窗口里换 Visibility（不弹窗、不搬控件）
        // =========================================================================================
        private string _navPage = "home";

        private void ShowPage(string page)
        {
            try
            {
                if (page == _navPage) return;

                if (_navPage == "switch" && _recordingSlot >= 0) CancelHotkeyCapture();
                if (page == "settings")
                {
                    LoadSettingsIntoPage();
                    _diagCleared = false;          // 重新进页面就把这一行显示回来
                    UpdateEcMapLine();
                }
                if (page == "switch")
                {
                    RefreshSwitchUi();   // 热键（FanHotkey.exe）在别处翻过状态，进来时回读一次
                    UpdateHotkeyUi();
                }
                if (page == "home") ResetHomeScrollTop();

                _navPage = page;
                MainContent.Visibility = page == "home" ? Visibility.Visible : Visibility.Collapsed;
                SwitchPage.Visibility = page == "switch" ? Visibility.Visible : Visibility.Collapsed;
                SettingsPage.Visibility = page == "settings" ? Visibility.Visible : Visibility.Collapsed;
                AppearancePage.Visibility = page == "appearance" ? Visibility.Visible : Visibility.Collapsed;
                DiagnosticsPage.Visibility = page == "diagnostics" ? Visibility.Visible : Visibility.Collapsed;
                if (page == "appearance") UpdateBarGradientUi();

                SetNavActive(page);
                // 换页后新露出来的按钮还没登记悬停配色，补一遍（否则点上去没有任何反馈）
                EnsureAllButtonsPainted(Content as DependencyObject);

                FrameworkElement target =
                    page == "switch" ? SwitchPage :
                    page == "settings" ? SettingsPage :
                    page == "appearance" ? AppearancePage :
                    page == "diagnostics" ? DiagnosticsPage : MainContent;
                Motion.FadeUp(target, 0, 10);
            }
            catch (Exception ex)
            {
                SetStatus("切换页面失败：" + ex.Message, true);
            }
        }

        /// <summary>把左侧导航的高亮块挪到当前页面，同时把那一项的字点亮。</summary>
        /// <summary>导航按钮的悬停反馈：选中的那一项只放大，不刷底色（底下的 NavActiveBg 要留着）。</summary>
        private void ApplyNavHover()
        {
            var navHover = _dark ? Windows.UI.Color.FromArgb(255, 0x1E, 0x1E, 0x26)
                                 : Windows.UI.Color.FromArgb(255, 0xE2, 0xE2, 0xE9);
            var navPress = _dark ? Windows.UI.Color.FromArgb(255, 0x2A, 0x2A, 0x34)
                                 : Windows.UI.Color.FromArgb(255, 0xD5, 0xD5, 0xDE);
            string sel = _navPage ?? "home";
            PaintButton(BtnNavHome, _cOutline, sel == "home" ? _cOutline : navHover, sel == "home" ? _cOutline : navPress);
            PaintButton(BtnNavSwitch, _cOutline, sel == "switch" ? _cOutline : navHover, sel == "switch" ? _cOutline : navPress);
            PaintButton(BtnNavSettings, _cOutline, sel == "settings" ? _cOutline : navHover, sel == "settings" ? _cOutline : navPress);
            PaintButton(BtnNavDiagnostics, _cOutline, sel == "diagnostics" ? _cOutline : navHover, sel == "diagnostics" ? _cOutline : navPress);
            PaintButton(BtnAppearance, _cOutline, sel == "appearance" ? _cOutline : navHover, sel == "appearance" ? _cOutline : navPress);
        }

        private void SetNavActive(string page)
        {
            _navPage = page;
            try
            {
                bool home = page == "home";
                bool sw = page == "switch", sett = page == "settings", diag = page == "diagnostics";
                bool appearance = page == "appearance";

                NavHomeBg.Visibility = home ? Visibility.Visible : Visibility.Collapsed;
                NavSwitchBg.Visibility = sw ? Visibility.Visible : Visibility.Collapsed;
                NavSettingsBg.Visibility = sett ? Visibility.Visible : Visibility.Collapsed;
                NavDiagnosticsBg.Visibility = diag ? Visibility.Visible : Visibility.Collapsed;

                Brush main = (Brush)Application.Current.Resources["TextMain"];
                Brush dim = (Brush)Application.Current.Resources["TextDim"];
                BtnNavHome.Foreground = home ? main : dim;
                BtnNavSwitch.Foreground = sw ? main : dim;
                BtnNavSettings.Foreground = sett ? main : dim;
                BtnNavDiagnostics.Foreground = diag ? main : dim;
                BtnAppearance.Foreground = appearance ? main : dim;
                ApplyNavHover();
            }
            catch { }
        }

        private void OnNavHome(object sender, RoutedEventArgs e) { ShowPage("home"); }
        private void OnNavAppearance(object sender, RoutedEventArgs e) { ShowPage("appearance"); }
        private void OnNavDiagnostics(object sender, RoutedEventArgs e)
        {
            _diagCleared = false;
            UpdateEcMapLine();
            ShowPage("diagnostics");
        }
        /// <summary>风扇模式卡里的「曲线设定」折叠块：点一下就地展开/收起温度曲线。</summary>
        private void OnToolHeader(object sender, RoutedEventArgs e)
        {
            try
            {
                bool openCurve = CurveBody.Visibility != Visibility.Visible;
                CurveBody.Visibility = openCurve ? Visibility.Visible : Visibility.Collapsed;
                TxtCurveChevron.Text = openCurve ? "收起 ▴" : "展开 ▾";
                if (openCurve) Motion.FadeUp(CurveBody, 0, 0);
            }
            catch { }
        }

        /// <summary>功耗上限卡：三个预设常显，「自定义上限」折叠块里是三条滑块、写入按钮和说明。</summary>
        private void OnPowerMore(object sender, RoutedEventArgs e)
        {
            try
            {
                bool open = PowerMoreBody.Visibility != Visibility.Visible;
                PowerMoreBody.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
                TxtPowerMoreChevron.Text = open ? "收起 ▴" : "展开 ▾";
                if (open) Motion.FadeUp(PowerMoreBody, 0, 0);
            }
            catch { }
        }

        /// <summary>内存清理卡：进度条下面的「清理选项」折叠开关。</summary>
        private void OnMemMore(object sender, RoutedEventArgs e)
        {
            try
            {
                bool open = MemMoreBody.Visibility != Visibility.Visible;
                MemMoreBody.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
                TxtMemMoreChevron.Text = open ? "收起 ▴" : "展开 ▾";
                if (open) Motion.FadeUp(MemMoreBody, 0, 0);
            }
            catch { }
        }

        private void ResetHomeScrollTop()
        {
            try { if (HomeScroll != null) HomeScroll.ChangeView(null, 0, null, true); } catch { }
        }

        // WinUI 的 ScrollViewer 滚停后偏移量可能是小数 DIP：整块内容被亚像素平移，文字就发虚。
        // 滚动停稳（IsIntermediate=false）后把偏移量对齐到整数物理像素，文字恢复清晰。
        private bool _scrollSnapBusy;

        private void SnapScrollOffset(object sender, ScrollViewerViewChangedEventArgs e)
        {
            var sv = sender as ScrollViewer;
            if (sv == null) return;
            if (e.IsIntermediate || _scrollSnapBusy) return;
            try
            {
                double scale = 1.0;
                try { if (RootGrid.XamlRoot != null) scale = RootGrid.XamlRoot.RasterizationScale; } catch { }
                if (scale <= 0) scale = 1.0;
                double v = sv.VerticalOffset;
                double snapped = Math.Round(v * scale) / scale;
                if (Math.Abs(snapped - v) > 0.01)
                {
                    _scrollSnapBusy = true;
                    try { sv.ChangeView(null, snapped, null, true); }
                    catch { }
                    finally { _scrollSnapBusy = false; }
                }
            }
            catch { }
        }
        private void OnNavSwitch(object sender, RoutedEventArgs e) { ShowPage("switch"); }
        private void OnNavSettings(object sender, RoutedEventArgs e) { ShowPage("settings"); }

        /// <summary>计划任务存在与否只能问一次 schtasks，别放进 2 秒轮询里。</summary>
        private void RefreshAutoStartAsync()
        {
            Task.Run(() =>
            {
                bool on = AutoStartEnabled();
                DispatcherQueue.TryEnqueue(() =>
                {
                    _autoStartWanted = on;
                });
            });
        }

        /// <summary>只有内容真的变了才赋值：TextBlock.Text 每次都触发一次 measure。</summary>
        private static void SetText(Microsoft.UI.Xaml.Controls.TextBlock tb, string s)
        {
            if (tb != null && tb.Text != s) tb.Text = s;
        }

        private void OnControlTick(object sender, object e)
        {
            if (!_coreOk || !_autoRun || _ecCalibrating) return;
            try
            {
                FanCtrl.Core.PumpControl();
            }
            catch { }
        }

        private void OnSampleTick(object sender, object e)
        {
            if (!_coreOk || _ecCalibrating) return;
            try
            {
                FanCtrl.Core.PollTemperatureOnly();
                // 显示用寄存器（风扇转速/目标/PWM）每次读取都要走 EC 端口 + SMI，
                // 是这一轮里最贵的部分。收在托盘里没人看，跳过；重新显示时补一次全量。
                if (_uiVisible) FanCtrl.Core.PollDisplayOnly();
                FanTelemetry();
            }
            catch { }
        }

        // 开机自启
        //  Service：当前用户的 Run 键（普通权限就能读写，不需要计划任务也不弹 UAC）。
        //  Direct：可选「弹 UAC」= Run 键（exe 是 requireAdministrator，登录后会弹一次）；
        //              或「不弹 UAC」= 计划任务（ONLOGON + 最高权限，登录后静默提权启动）。
        private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string RunValueName = "REDMI G PRO 2022 FanController";
        private const string BootTaskName = "REDMI G PRO 2022 FanController";

        private static string AutoStartCommand()
        {
            string exe = Path.Combine(AppContext.BaseDirectory, "REDMI G PRO 2022 FanController.exe");
            return "\"" + exe + "\" --tray";
        }

        /// <summary>HKCU Run 里有没有我们登记的启动项。</summary>
        private static bool RunEntryEnabled()
        {
            try
            {
                using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKeyPath))
                {
                    return k != null && (k.GetValue(RunValueName) as string) == AutoStartCommand();
                }
            }
            catch { return false; }
        }

        /// <summary>开机自启（按当前所选方式）是否已经登记。</summary>
        private bool AutoStartEnabled()
        {
#if DIRECT
            return _bootNoUac ? BootTaskEnabled() : RunEntryEnabled();
#else
            return RunEntryEnabled();
#endif
        }

#if DIRECT
        /// <summary>跑 schtasks.exe，返回退出码（-1 = 起不来）。</summary>
        private static int RunSchtasks(string args, out string output)
        {
            try
            {
                var psi = new System.Diagnostics.ProcessStartInfo("schtasks.exe", args)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                using (var p = System.Diagnostics.Process.Start(psi))
                {
                    if (p == null) { output = ""; return -1; }
                    output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
                    p.WaitForExit(8000);
                    return p.HasExited ? p.ExitCode : -2;
                }
            }
            catch (Exception ex) { output = ex.Message; return -1; }
        }

        private static bool BootTaskEnabled()
        {
            string o;
            return RunSchtasks("/Query /TN \"" + BootTaskName + "\"", out o) == 0;
        }

        /// <summary>建/删「登录时以最高权限运行」的计划任务（不弹 UAC）。</summary>
        private bool SetBootTask(bool on)
        {
            string o;
            if (on)
            {
                string tr = "\\\"" + Path.Combine(AppContext.BaseDirectory, "REDMI G PRO 2022 FanController.exe") + "\\\" --tray";
                int rc = RunSchtasks("/Create /TN \"" + BootTaskName + "\" /TR \"" + tr + "\" /SC ONLOGON /RL HIGHEST /F", out o);
                if (rc != 0)
                {
                    SetStatus("创建开机计划任务失败：" + (o ?? "").Trim(), true);
                    return false;
                }
                return true;
            }
            RunSchtasks("/Delete /TN \"" + BootTaskName + "\" /F", out o);
            return true;
        }
#endif

        private void ApplyAutoStart(bool on)
        {
            try
            {
#if DIRECT
                if (_bootNoUac)
                {
                    if (!SetBootTask(on)) return;
                    // 清掉可能留下的 Run 键，免得下次登录弹 UAC 再开一遍
                    try
                    {
                        using (var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RunKeyPath))
                            if (k != null) k.DeleteValue(RunValueName, false);
                    }
                    catch { }
                    SetStatus(on ? "已登记开机自启（计划任务 · 静默启动，不弹 UAC）" : "已取消开机自启（计划任务已删除）", false);
                }
                else
#endif
                {
                    using (var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RunKeyPath))
                    {
                        if (k == null) { SetStatus("自启设置失败：打不开注册表 Run 键", true); return; }
                        if (on) k.SetValue(RunValueName, AutoStartCommand(), Microsoft.Win32.RegistryValueKind.String);
                        else k.DeleteValue(RunValueName, false);
                    }
#if DIRECT
                    // 换了方式：把另一种（计划任务）清掉，避免登录时启动两次
                    try { string o2; RunSchtasks("/Delete /TN \"" + BootTaskName + "\" /F", out o2); } catch { }
                    SetStatus(on ? "已登记开机自启（登录后会弹一次 UAC，点「是」才启动）" : "已取消开机自启", false);
#else
                    SetStatus(on ? "已登记开机自启（登录后以普通权限启动）" : "已取消开机自启", false);
#endif
                }
            }
            catch (Exception ex)
            {
                SetStatus("自启设置失败：" + ex.Message, true);
                return;
            }

            Task.Run(() =>
            {
                System.Threading.Thread.Sleep(700);
                bool real = AutoStartEnabled();
                DispatcherQueue.TryEnqueue(() =>
                {
                    _autoStartWanted = real;
                    if (real != on) SetStatus(real ? "开机自启已启用" : "开机自启未启用", !real);
                });
            });
        }

        private void CheckCfgReload()
        {
            if (!_autoReloadCfg) return;
            try
            {
                string cfg = Path.Combine(AppContext.BaseDirectory, "FanSetting.cfg");
                if (!File.Exists(cfg)) return;
                var t = File.GetLastWriteTimeUtc(cfg);
                if (_cfgStamp == DateTime.MinValue) { _cfgStamp = t; return; }
                if (t == _cfgStamp) return;
                _cfgStamp = t;
                if (_curveDirty) return;   // 用户正在改曲线，别抢
                Curve.SetValues(LoadCurve(0));
                Curve2.SetValues(LoadCurve(1));
                _curveDirty = false;
                RefreshApplyButton();
                SetStatus("cfg 已更新，曲线已重载", false);
            }
            catch { }
        }

        private int _slowTickN;

        private void OnSlowTick(object sender, object e)
        {
            if (_ecCalibrating) return;
            try
            {
                _slowTickN++;
                // 窗口不可见时没人看功耗，SMU 每 10 秒读一次就够（每次都要过 PCI 互斥体 + IOCTL）
                // 服务被卸载后（_coreOk=false）不要再碰管道：FanPipe 连接一次要等 3~4 秒，
                // 在界面线程上就会每 2 秒卡一下。等服务装回来（_coreOk=true）再恢复读取。
                if (_coreOk && (_uiVisible || (_slowTickN % 5 == 0)))
                    _pwr = Ryzen.Read();
                if (++_keepTick >= 5) { _keepTick = 0; KeepAlive(); }
                // 托盘里不需要刷新界面文本（功耗/内存卡都看不见），省掉一批布局与重绘
                if (_uiVisible) { UpdatePower(); UpdateMemory(); }
                else if (_memAuto)
                {
                    // 界面看不见，但自动清理不能停：照样每 2 秒看一眼内存占用。
                    int mp = FanCtrl.MemClean.GetUsagePercent();
                    if (mp >= 0) AutoMemGate(mp >= _memThreshold);
                }
                // 硬件开关页开着时，每 2 秒回读一次：热键现在是 FanHotkey.exe 在翻状态，
                // 本程序收不到任何通知，不刷新的话页面上的触控板锁会一直停在旧值。
                if (_uiVisible && SwitchPage.Visibility == Visibility.Visible) RefreshSwitchUi();
                CheckCfgReload();
            }
            catch (Exception ex)
            {
                try { TxtPwrNote.Text = "后台刷新出错：" + ex.Message; } catch { }
            }
        }



        /// <summary>每 10 秒检查一次：SMU 里的限制被固件/EC 改回去就重写。</summary>
        private void KeepAlive()
        {
            try { KeepAliveCore(); }
            catch (Exception ex)
            {
                try
                {
                    TxtPwrNote.Text = "限制保持出错：" + ex.Message;
                    TxtPwrNote.Foreground = (Brush)Application.Current.Resources["WarnMain"];
                }
                catch { }
            }
        }

        private void KeepAliveCore()
        {
            if (!_coreOk || !_keepOn || _pwr == null) return;
            bool powerDrift = Math.Abs(_pwr.SlowLimit - _pwrSlow) >= 1.0
                           || Math.Abs(_pwr.FastLimit - _pwrFast) >= 1.0;
            bool tctlDrift = _tctlCustom && Math.Abs(_pwr.TctlLimit - _pwrTctl) >= 0.5;
            if (!powerDrift && !tctlDrift) return;            string err = null;
            if (powerDrift) err = Ryzen.SetLimits(_pwrSlow, _pwrFast);
            if (_tctlCustom) { string te = Ryzen.SetTctl(_pwrTctl); err = err ?? te; }

            _pwr = Ryzen.Read();
            if (err == null)
            {
                TxtPwrNote.Text = $"已重新写入限制：持续 {_pwrSlow} W · 加速 {_pwrFast} W"
                                  + (_tctlCustom ? $" · 温度墙 {_pwrTctl} °C" : "") + "。";
                TxtPwrNote.Foreground = (Brush)Application.Current.Resources["TextTitle"];
            }
            else
            {
                TxtPwrNote.Text = "限制被改回，重写失败：" + err;
                TxtPwrNote.Foreground = (Brush)Application.Current.Resources["WarnMain"];
            }
        }

        private void FanTelemetry()
        {
            var t = FanCtrl.Core.GetTelemetry();
            ApplyScopeNotice(t.PlatformNote);

            _tCpu = t.Sensor1Ok ? t.CpuTemp : -1;
            if (_sCpu < 0) _sCpu = _tCpu;

            // 风扇转速 / 目标转速也走平滑动画，和温度一样
            _tFan1 = t.Fan1Rpm;
            _tFan2 = t.Fan2Rpm;
            _fan1Goal = t.Fan1GoalRpm;
            _fan2Goal = t.Fan2GoalRpm;
            if (_sFan1 < 0) _sFan1 = _tFan1;
            if (_sFan2 < 0) _sFan2 = _tFan2;

            // CPU / GPU 温度都用 BIOS WMI 功能 9（内核 PollTempCore 已经把 Sensor1/2 接到 WMI）；
            // WMI 读不到时才退回 NVML。
            int gpu = t.Sensor2Ok ? t.GpuTemp : -1;
            if (gpu < 0 && _uiVisible) gpu = NvmlTemp.ReadCelsius();
            _tGpu = gpu;
            if (_sGpu < 0) _sGpu = _tGpu;

            // 显卡功耗也来自 NVML；窗口藏到托盘时不读，省一次驱动往返
            if (_uiVisible)
            {
                double gw = NvmlTemp.ReadPowerWatt();
                if (gw >= 0) _tGpuW = gw;
                if (_sGpuW < 0 && _tGpuW >= 0) _sGpuW = _tGpuW;
                if (_gpuLimitW <= 0) _gpuLimitW = NvmlTemp.ReadLimitWatt();
            }

            // 记一拍：收进托盘也照记（异常快照靠这条缓冲），但不做界面刷新
            _events.Sample(string.Format("{0} cpu={1} gpu={2} fan={3}/{4} goal={5}/{6} pkg={7} gpuW={8} perf={9} fanMode={10}",
                DateTime.Now.ToString("HH:mm:ss"), _tCpu, _tGpu, _tFan1, _tFan2, _fan1Goal, _fan2Goal,
                (int)_tCpuW, (int)_tGpuW, _perfMode, _presetMode));
            // 这台机器满载 90°C 以上是常态，温度过高不再记快照。
            // 「风扇停转」只在新鲜数据下判断：收在托盘时没调 PollDisplayOnly，转速还是上一轮的 0，会误报。
            if (_uiVisible && _tFan1 <= 0 && _tFan2 <= 0 && _tCpu >= 70) FireEvent("风扇停转", string.Format("CPU {0} °C，两路转速都是 0", _tCpu));

            // 收进托盘时窗口根本不可见：不做帧动画、不刷文本，直接让平滑值跟上目标值。
            // 重新显示时下一次采样会把所有数字补上。
            if (!_uiVisible)
            {
                _sCpu = _tCpu;
                _sGpu = _tGpu;
                _sFan1 = _tFan1;
                _sFan2 = _tFan2;
                _sCpuW = _tCpuW;
                _sGpuW = _tGpuW;
                return;
            }
            EnsureAnim();

            UpdateMeters();


        }

        // =========================================================================================
        //  功耗卡
        // =========================================================================================
        private void UpdatePower()
        {
            if (_pwr == null)
            {
                TxtPower.Text = "--";
                _tCpuW = -1; _sCpuW = -1;
                if (Ryzen.Stale)
                {
                    TxtPwrLimit.Text = "SMU 无响应";
                    TxtPwrNote.Text = Ryzen.LastError + " · 每 10 秒自动重连，一直不恢复请重启系统。";
                }
                else
                {
                    TxtPwrLimit.Text = Ryzen.Available ? "读取失败" : ("SMU 不可用：" + Ryzen.LastError);
                    TxtPwrNote.Text = "需要管理员权限；RyzenSMU.bin 必须与程序同目录。";
                }
                UpdateMeters();
                return;
            }

            // 开机初期 SMU 的 PM 表可能还没准备好，会给出 1e38 这种垃圾数值：直接显示会把
            // 「封装功耗」那一行撑成一长串数字、顶出卡片。只认 0.5–400 W 的读数，其余当无效。
            double pkgW = _pwr.PackageW;
            _tCpuW = (pkgW >= 0.5 && pkgW <= 400.0) ? pkgW : -1;
            if (_sCpuW < 0 && _tCpuW > 0) _sCpuW = _tCpuW;
            EnsureAnim();
            SetText(TxtPwrLimit, PwrLimitsOk
                ? $"限制  持续 {_pwr.SlowLimit:0} W · 加速 {_pwr.FastLimit:0} W · 温度墙 {_pwr.TctlLimit:0} °C"
                : "限制  读取中…（SMU 还没准备好）");
            SetText(TxtPwrNote, "写入 PPT / STAPM · 会自动保持，开机时写回。");
            UpdateMeters();
            HighlightPill(_pwrPreset);
            ReapplyUserLimits();
            SyncCustomBoxes();
        }

        // =========================================================================================
        //  底部窄状态条
        // =========================================================================================
        [StructLayout(LayoutKind.Sequential)]
        private struct SYSTEM_POWER_STATUS
        {
            public byte ACLineStatus;
            public byte BatteryFlag;
            public byte BatteryLifePercent;
            public byte SystemStatusFlag;
            public uint BatteryLifeTime;
            public uint BatteryFullLifeTime;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS status);

        private void UpdateStatusBar()
        {
            try
            {
                bool ready = false;
                try { ready = FanCtrl.Core.Status == FanCtrl.CoreStatus.Ready; } catch { }

            }
            catch { }
        }

        private bool _syncingPwr;
        private bool _pwrTouched;

        private bool _pwrReapplied;

        // 开机后 SMU 里的 PPT/温度墙会回到出厂值，这里把用户上次保存的自定义值重新写回去
        private void ReapplyUserLimits()
        {
            if (_pwrReapplied || _pwr == null || !Ryzen.Available) return;
            _pwrReapplied = true;
            if (_tctlCustom)
            {
                try { Ryzen.SetTctl(_pwrTctl); } catch { }
                _keepOn = true;
            }
            if (!_keepOn) return;
            try
            {
                string err = Ryzen.SetLimits(_pwrSlow, _pwrFast);
                if (err == null)
                {
                    _keepOn = true;
                    _pwr = Ryzen.Read();
                    _syncingPwr = true;
                    NumSlowW.Value = _pwrSlow;
                    NumFastW.Value = _pwrFast;
                    NumTctlW.Value = _pwrTctl;
                    _syncingPwr = false;
                    RefreshPwrSliderText();
                    TxtPwrNote.Text = $"已恢复上次设置：持续 {_pwrSlow} W · 加速 {_pwrFast} W" + (_tctlCustom ? $" · 温度墙 {_pwrTctl} °C" : "");
                }
                else
                {
                    TxtPwrNote.Text = "恢复上次设置失败：" + err;
                }
            }
            catch { }
        }

        private void SyncCustomBoxes()
        {
            if (_pwrTouched || _pwrPreset == 4) return;
            try
            {
                _syncingPwr = true;
                bool ok = PwrLimitsOk;
                if (NumSlowW != null && NumSlowW.FocusState == FocusState.Unfocused)
                    NumSlowW.AnimateTo(ok ? Math.Round(_pwr.SlowLimit) : _pwrSlow);
                if (NumFastW != null && NumFastW.FocusState == FocusState.Unfocused)
                    NumFastW.AnimateTo(ok ? Math.Round(_pwr.FastLimit) : _pwrFast);
                if (NumTctlW != null && NumTctlW.FocusState == FocusState.Unfocused)
                    NumTctlW.AnimateTo(ok ? Math.Round(_pwr.TctlLimit) : _pwrTctl);
            }
            catch { }
            finally
            {
                _syncingPwr = false;
                RefreshPwrSliderText();
            }
        }

        private void RefreshPwrSliderText()
        {
            if (TxtSlowW == null || TxtFastW == null) return;
            TxtSlowW.Text = $"{(int)Math.Round(NumSlowW.Value)} W";
            TxtFastW.Text = $"{(int)Math.Round(NumFastW.Value)} W";
            if (TxtTctl != null && NumTctlW != null)
                TxtTctl.Text = $"{(int)Math.Round(NumTctlW.Value)} °C";
        }

        private void OnPwrSliderChanged(object sender, EventArgs e)
        {
            if (_syncingPwr) return;
            var fs = sender as Controls.FlatSlider;
            // 过渡动画期间不算“用户改过”，否则预设档会被误标成自定义
            if (fs == null || !fs.IsAnimating) _pwrTouched = true;
            RefreshPwrSliderText();
        }

        private void HighlightPill(int idx)
        {
            var buttons = new[] { BtnPwrQuiet, BtnPwrBal, BtnPwrPerf };
            for (int i = 0; i < buttons.Length; i++)
            {
                bool on = (i == idx);
                PaintButton(buttons[i], on ? _cVioletTint : _cOutline,
                            on ? _hovVioletTint : HovOutline,
                            on ? _prsVioletTint : PrsOutline);
                buttons[i].Foreground = on
                    ? new SolidColorBrush(_cVioletA)
                    : (Brush)Application.Current.Resources["TextDim"];
                buttons[i].BorderBrush = on
                    ? new SolidColorBrush(_cVioletA)
                    : (Brush)Application.Current.Resources["CardBorder"];
            }
        }

        private void OnPowerPreset(object sender, RoutedEventArgs e)
        {
            if (!(sender is Button b) || !(b.Tag is string tag)) return;
            int idx = int.Parse(tag);

            string err = Ryzen.SetPreset(idx);
            if (err != null)
            {
                TxtPwrNote.Text = "写入失败：" + err;
                TxtPwrNote.Foreground = (Brush)Application.Current.Resources["WarnMain"];
                return;
            }

            _pwrPreset = idx;
            int[] slowArr = { 35, 54, 80, 80 };
            int[] fastArr = { 50, 70, 96, 96 };
            int pi = Math.Clamp(idx, 0, 3);
            _pwrSlow = slowArr[pi];
            _pwrFast = fastArr[pi];
            _keepOn = true;
            TxtPwrNote.Text = "已应用（会持续保持，被改回时自动重写）。";
            TxtPwrNote.Foreground = (Brush)Application.Current.Resources["TextTitle"];
            SaveSettings();
            _pwr = Ryzen.Read();
            UpdatePower();
        }

        private void OnTctlApply(object sender, RoutedEventArgs e)
        {
            int tctl = (int)Math.Round(double.IsNaN(NumTctlW.Value) ? _pwrTctl : NumTctlW.Value);
            tctl = Math.Clamp(tctl, 60, 100);
            string terr = Ryzen.SetTctl(tctl);
            if (terr != null)
            {
                TxtPwrNote.Text = "温度墙写入失败：" + terr;
                TxtPwrNote.Foreground = (Brush)Application.Current.Resources["WarnMain"];
                return;
            }
            _pwrTctl = tctl;
            _tctlCustom = true;
            _keepOn = true;
            TxtPwrNote.Text = $"温度墙已设为 {tctl} °C（会持续保持）。";
            TxtPwrNote.Foreground = (Brush)Application.Current.Resources["TextTitle"];
            SaveSettings();
            _pwr = Ryzen.Read();
            UpdatePower();
        }

        private void OnPowerCustom(object sender, RoutedEventArgs e)
        {
            int slow = (int)Math.Round(double.IsNaN(NumSlowW.Value) ? _pwrSlow : NumSlowW.Value);
            int fast = (int)Math.Round(double.IsNaN(NumFastW.Value) ? _pwrFast : NumFastW.Value);
            slow = Math.Clamp(slow, 15, 80);
            fast = Math.Clamp(fast, slow, 96);
            _syncingPwr = true;
            NumSlowW.Value = slow;
            NumFastW.Value = fast;
            _syncingPwr = false;
            RefreshPwrSliderText();

            string err = Ryzen.SetLimits(slow, fast);
            if (err != null)
            {
                TxtPwrNote.Text = "写入失败：" + err;
                TxtPwrNote.Foreground = (Brush)Application.Current.Resources["WarnMain"];
                return;
            }

            _pwrSlow = slow;
            _pwrFast = fast;
            _pwrTouched = false;
            _keepOn = true;
            _pwrPreset = 4;
            TxtPwrNote.Text = $"功耗上限已应用：持续 {slow} W · 加速 {fast} W。";
            TxtPwrNote.Foreground = (Brush)Application.Current.Resources["TextTitle"];
            SaveSettings();
            _pwr = Ryzen.Read();
            UpdatePower();
            HighlightPill(4);
        }

        // =========================================================================================
        //  内存
        // =========================================================================================
        private double _memPct;

        private Brush MemBarGradientBrush()
        {
            try
            {
                if (RootGrid.Resources["BarGradient"] is LinearGradientBrush shared) return shared;
            }
            catch { }
            var g = new LinearGradientBrush
            {
                StartPoint = new Windows.Foundation.Point(0, 0.5),
                EndPoint = new Windows.Foundation.Point(1, 0.5)
            };
            var start = ResolveBarColor(_barStartHex, DefaultBarStart);
            var end = ResolveBarColor(_barEndHex, DefaultBarEnd);
            g.GradientStops.Add(new GradientStop { Color = start, Offset = 0.0 });
            g.GradientStops.Add(new GradientStop { Color = Blend(start, end, 0.70), Offset = 0.34 });
            g.GradientStops.Add(new GradientStop { Color = Blend(start, end, 0.50), Offset = 0.62 });
            g.GradientStops.Add(new GradientStop { Color = Blend(start, end, 0.28), Offset = 0.84 });
            g.GradientStops.Add(new GradientStop { Color = end, Offset = 1.0 });
            return g;
        }

        private void RefreshMemBar()
        {
            try
            {
                double w = MemBarHost.ActualWidth;
                if (w <= 0) w = 340;
                MemBarFill.Width = w;
                MemBarClip.Width = Math.Max(0, Math.Min(1.0, _memPct / 100.0)) * w;
            }
            catch { }
        }

        private void UpdateMemory()
        {
            int pct = FanCtrl.MemClean.GetUsagePercent();
            if (pct < 0) { TxtMemUsage.Text = "内存：读取失败"; return; }

            ulong used = FanCtrl.MemClean.GetUsedBytes();
            ulong total = FanCtrl.MemClean.GetTotalBytes();

            TxtMemUsage.Text = $"内存占用 {pct}%   ·   {FanCtrl.MemClean.FormatBytes(used)} / {FanCtrl.MemClean.FormatBytes(total)}";
            _tMem = pct;
            if (_sMem < 0) { _sMem = pct; _memPct = pct; RefreshMemBar(); }
            EnsureAnim();

            if (_lastClean != DateTime.MinValue)
                TxtMemLast.Text = "上次清理：" + _lastClean.ToString("HH:mm:ss") + "，释放 " + _released;
            else
                TxtMemLast.Text = "上次清理：尚未执行";

            bool over = pct >= _memThreshold;
            // 进度条始终保持渐变强调色，不随内存占用升高而变色（阈值只用于 AutoMemGate 判定）。
            MemBarFill.Background = MemBarGradientBrush();

            AutoMemGate(over);
        }

        /// <summary>自动清理判定：高占用连续 5 次（约 10 秒）、打开界面 60 秒缓冲、两次清理间隔 180 秒。</summary>
        private void AutoMemGate(bool over)
        {
            _memOverStreak = over ? _memOverStreak + 1 : 0;

            // 打开界面后的 60 秒内不自动清（_memArmAt），而且要高占用连续 5 次（约 10 秒）才动手。
            // 手动点按钮不受这些限制。
            if (_memAuto && _memOverStreak >= 5 && DateTime.Now >= _memArmAt
                && (DateTime.Now - _lastClean).TotalSeconds > 180)
                DoClean(silent: true);
        }

        private string _released = "0 MB";

        // =========================================================================================
        //  数值平滑：环和内存条不直接跳变，按 25 帧/秒向目标值收敛，收敛完自动停表
        // =========================================================================================
        private double _sCpu = -1, _tCpu = -1;
        private double _sGpu = -1, _tGpu = -1;
        private double _sMem = -1, _tMem = -1;
        private double _sFan1 = -1, _tFan1 = -1, _sFan2 = -1, _tFan2 = -1;
        private double _sCpuW = -1, _tCpuW = -1, _sGpuW = -1, _tGpuW = -1;
        private DispatcherTimer _anim;

        private void EnsureAnim()
        {
            if (_anim == null)
            {
                _anim = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
                _anim.Tick += (s2, e2) => AnimTick();
            }
            if (!_anim.IsEnabled) _anim.Start();
        }

        // =========================================================================================
        //  System Usage 面板：温度 / 风扇 / 封装功耗 的数字与渐变条
        // =========================================================================================
        private int _fan1Goal, _fan2Goal;
        private double _gpuLimitW = -1;   // 显卡整板功耗上限（NVML）

        private static void SetBar(ColumnDefinition fill, ColumnDefinition rest, double pct)
        {
            if (fill == null || rest == null) return;
            if (double.IsNaN(pct) || pct < 0) pct = 0;
            if (pct > 1) pct = 1;
            fill.Width = new GridLength(pct, GridUnitType.Star);
            rest.Width = new GridLength(Math.Max(0.0001, 1 - pct), GridUnitType.Star);
        }

        private void UpdateMeters()
        {
            try
            {
                SetText(TxtCpuTemp, _sCpu < 0 ? "-- °C" : Math.Round(_sCpu).ToString("0") + " °C");
                SetText(TxtGpuTemp, _sGpu < 0 ? "-- °C" : Math.Round(_sGpu).ToString("0") + " °C");
                SetBar(CpuTempCol0, CpuTempCol1, _sCpu / 100.0);
                SetBar(GpuTempCol0, GpuTempCol1, _sGpu / 100.0);

                SetText(TxtFan1, _sFan1 < 0 ? "--" : Math.Round(_sFan1).ToString("0") + " / " + _fan1Goal + " RPM");
                SetText(TxtFan2, _sFan2 < 0 ? "--" : Math.Round(_sFan2).ToString("0") + " / " + _fan2Goal + " RPM");
                SetBar(CpuFanCol0, CpuFanCol1, _sFan1 / 6000.0);
                SetBar(GpuFanCol0, GpuFanCol1, _sFan2 / 6000.0);

                // 平滑值也可能停在垃圾读数上（_sCpuW 初值直接取过一次目标值），显示前再挡一层。
                double cw = (_sCpuW > 0.4 && _sCpuW <= 400.0) ? _sCpuW : -1;
                SetText(TxtPower, cw < 0 ? "--" : cw.ToString("0.0") + " W");
                double w = cw < 0 ? 0 : cw;
                double lim = PwrLimitsOk ? _pwr.FastLimit : 96.0;
                SetBar(CpuPwrCol0, CpuPwrCol1, w / lim);

                double gw = (_sGpuW > 0.4 && _sGpuW <= 400.0) ? _sGpuW : -1;
                SetText(TxtGpuPower, gw < 0 ? "--" : gw.ToString("0.0") + " W");
                double glim = _gpuLimitW > 0 ? _gpuLimitW : 140.0;
                SetBar(GpuPwrCol0, GpuPwrCol1, gw / glim);
            }
            catch { }
        }

        private void AnimTick()
        {
            bool busy = false;

            double Step(double cur, double tgt)
            {
                if (cur < 0 || tgt < 0) return tgt;
                double d = tgt - cur;
                if (Math.Abs(d) < 0.4) return tgt;
                busy = true;
                return cur + d * 0.3;
            }

            _sCpu = Step(_sCpu, _tCpu);
            _sGpu = Step(_sGpu, _tGpu);
            _sMem = Step(_sMem, _tMem);
            _sFan1 = Step(_sFan1, _tFan1);
            _sFan2 = Step(_sFan2, _tFan2);
            _sCpuW = Step(_sCpuW, _tCpuW);
            _sGpuW = Step(_sGpuW, _tGpuW);

            UpdateMeters();

            if (_sMem >= 0)
            {
                _memPct = _sMem;
                RefreshMemBar();
            }

            if (!busy) _anim.Stop();
        }
        private DispatcherTimer _cleanToast;
        private const string CleanCaption = "立即清理内存";

        // 清理完成后就地反馈：按钮文案顶 3 秒，不弹窗、不打断操作
        private void FlashCleanResult(long freed)
        {
            try
            {
                BtnMemClean.Content = freed > 0 ? ("已释放 " + _released) : "已清理";
                if (_cleanToast == null)
                {
                    _cleanToast = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
                    _cleanToast.Tick += (s2, e2) =>
                    {
                        _cleanToast.Stop();
                        BtnMemClean.Content = CleanCaption;
                    };
                }
                _cleanToast.Stop();
                _cleanToast.Start();
            }
            catch { }
        }

        private void OnMemClean(object sender, RoutedEventArgs e) => DoClean(silent: false);

        // 清理本身是阻塞的 Win32 调用（清空全系统工作集 + 压文件缓存 + 清备用列表，几秒到十几秒）。
        // 放到线程池里跑：按钮立刻变成「正在清理…」，界面照常刷新，完成后回 UI 线程更新结果。
        private bool _cleaning;

        private void DoClean(bool silent, bool notifyTray = false)
        {
            if (_cleaning) return;
            _cleaning = true;

            // 勾选状态必须在 UI 线程读，后台线程碰控件会抛 cross-thread
            bool ws = ChkWs.IsChecked == true;
            bool fc = ChkCache.IsChecked == true;
            bool sb = ChkStandby.IsChecked == true;
            bool ml = ChkModified.IsChecked == true;

            if (!silent) { try { BtnMemClean.Content = "正在清理…"; } catch { } }

            var sw = System.Diagnostics.Stopwatch.StartNew();
            Task.Run(() =>
            {
                string detail = "";
                long freed = -1;
                string err = null;
                try
                {
                    // MemoryEmptyWorkingSets（全局）+ 文件缓存 + 备用列表 + 修改页列表。
                    freed = FanCtrl.MemClean.Run(ws, fc, sb, ml, ref detail);
                }
                catch (Exception ex)
                {
                    err = ex.Message;
                }

                long ms = sw.ElapsedMilliseconds;

                // 清理完立刻抓一次剩余内存（总量 - 已用），气泡里要用。
                // GetUsedBytes 统计口径和主界面内存条一致，两边数字不会打架。
                string freeAfter = "—";
                try
                {
                    ulong tot = FanCtrl.MemClean.GetTotalBytes();
                    ulong usedNow = FanCtrl.MemClean.GetUsedBytes();
                    if (tot > usedNow) freeAfter = FanCtrl.MemClean.FormatBytes(tot - usedNow);
                }
                catch { }
                try
                {
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        _cleaning = false;
                        if (err != null)
                        {
                            if (notifyTray) { try { if (_tray != null) _tray.Notify("内存清理失败", err); } catch { } }
                            TxtMemLast.Text = "清理异常：" + err;
                            if (!silent) { try { BtnMemClean.Content = CleanCaption; } catch { } }
                            return;
                        }

                        _lastClean = DateTime.Now;
                        _released = FanCtrl.MemClean.FormatBytes((ulong)Math.Max(0, freed));
                        TxtMemLast.Text = "上次清理：" + _lastClean.ToString("HH:mm:ss")
                                          + "（用时 " + (ms / 1000.0).ToString("0.0") + " 秒），释放 " + _released;
                        try
                        {
                            if (notifyTray && _tray != null)
                                _tray.Notify("内存清理完成",
                                             "剩余内存 " + freeAfter + " · 释放 " + _released
                                             + " · 用时 " + (ms / 1000.0).ToString("0.0") + " 秒");
                        }
                        catch { }
                        if (!silent)
                        {
                            UpdateMemory();
                            FlashCleanResult(freed);
                        }
                    });
                }
                catch { _cleaning = false; }
            });
        }

        // =========================================================================================
        //  风扇曲线
        // =========================================================================================
        private int[] LoadCurve() => LoadCurve(0);

        /// <summary>fan 0 = 风扇 1，fan 1 = 风扇 2：先读各自的 ui-curve*.txt，读不到再退回内核当前档位表。</summary>
        private int[] LoadCurve(int fan)
        {
            // 两条曲线现在都存进 ui.ini（curve1= / curve2=），不再单独放 txt。
            var saved = fan == 1 ? _customValues2 : _customValues;
            if (saved != null && saved.Length == 14) return (int[])saved.Clone();
            return LoadKernelCurve(fan);
        }

        private int[] LoadKernelCurve() => LoadKernelCurve(0);

        private int[] LoadKernelCurve(int fan)
        {
            var vals = new int[14];
            var ed = fan == 0 ? Curve : Curve2;
            try
            {
                var cfg = FanCtrl.Core.ReadConfig();
                for (int i = 0; i < 14; i++)
                    vals[i] = cfg.GetFanRpm(fan, 13 - i);
            }
            catch { ed.SetDefault(); return ed.GetValues(); }
            return vals;
        }

        private void OnApplyCurve(object sender, RoutedEventArgs e)
        {
            if (!_coreOk) { SetStatus("内核未就绪，无法写曲线", warn: true); return; }

            // 同控模式：界面上的那条曲线就是两个风扇共用的曲线；分控模式：两条各自独立。
            var vals = Curve.GetValues();
            var vals2 = _curveSplit ? Curve2.GetValues() : vals;
            bool wrote = false;
            try
            {
                var cfg = FanCtrl.Core.ReadConfig();
                for (int i = 0; i < 14; i++)
                {
                    cfg.SetFanRpm(0, 13 - i, vals[i]);
                    cfg.SetFanRpm(1, 13 - i, vals2[i]);
                }
                cfg.WriteToCoreGlobals();
                FanCtrl.Core.ForceRefreshSpeeds();

                string err = "";
                wrote = FanCtrl.Core.WriteCurveToSettingCfg(ref err);
                try { _cfgStamp = File.GetLastWriteTimeUtc(Path.Combine(AppContext.BaseDirectory, "FanSetting.cfg")); } catch { }
            }
            catch (Exception ex)
            {
                SetStatus("应用曲线失败：" + ex.Message, warn: true);
                return;
            }

            _curveDirty = false;
            _presetMode = 2;
            _autoRun = true;   // apply custom curve must resume fan control even if previous preset was Quiet (EC mode)
            if (_curveSplit)
            {
                _customValues = vals;
                _customValues2 = vals2;
            }
            else
            {
                // 同控只更新统一曲线；独立控制保存的 curve1 / curve2 原样保留，切回去时两条还在。
                _unifiedValues = vals;
            }
            RefreshApplyButton();
            UpdateFanPresetUi();
            SaveSettings();
            SetStatus(_curveSplit
                ? (wrote ? "两条曲线已应用到内核并写回 cfg" : "两条曲线已应用到内核")
                : (wrote ? "曲线已应用到内核并写回 cfg" : "曲线已应用到内核"), warn: false);
        }

        // ---------- 自定义风扇曲线配置：导入 / 导出（JSON） ----------
        private static string BuildCurveConfigJson(int[] fan1, int[] fan2, bool split)
        {
            var sb = new StringBuilder();
            sb.Append("{\n");
            sb.Append("  \"app\": \"REDMI G PRO 2022 FanController\",\n");
            sb.Append("  \"type\": \"fan-curve\",\n");
            sb.Append("  \"version\": 1,\n");
            sb.Append("  \"split\": " + (split ? "true" : "false") + ",\n");
            sb.Append("  \"fan1\": [" + string.Join(", ", fan1) + "],\n");
            sb.Append("  \"fan2\": [" + string.Join(", ", fan2) + "]\n");
            sb.Append("}\n");
            return sb.ToString();
        }

        private static int[] ParseCurveArray(System.Text.Json.JsonElement el, out string why)
        {
            why = "";
            if (el.ValueKind != System.Text.Json.JsonValueKind.Array) { why = "曲线不是数组"; return null; }
            int n = el.GetArrayLength();
            if (n != 14) { why = "曲线应有 14 个档位，实际 " + n + " 个"; return null; }
            var vals = new int[14];
            for (int i = 0; i < 14; i++)
            {
                int v;
                if (!el[i].TryGetInt32(out v)) { why = "第 " + (i + 1) + " 个值不是整数"; return null; }
                if (v < 0 || v > 60) { why = "第 " + (i + 1) + " 个值 " + v + " 超出范围（0–60）"; return null; }
                vals[i] = v;
            }
            return vals;
        }

        private static bool TryParseCurveConfig(string text, out int[] fan1, out int[] fan2, out bool split, out string why)
        {
            fan1 = null; fan2 = null; split = false; why = "";
            try
            {
                using (var doc = System.Text.Json.JsonDocument.Parse(text))
                {
                    var root = doc.RootElement;
                    if (root.ValueKind != System.Text.Json.JsonValueKind.Object) { why = "不是 JSON 对象"; return false; }
                    System.Text.Json.JsonElement e1;
                    if (!root.TryGetProperty("fan1", out e1)) { why = "缺少 fan1 曲线"; return false; }
                    fan1 = ParseCurveArray(e1, out why);
                    if (fan1 == null) return false;
                    System.Text.Json.JsonElement e2;
                    if (root.TryGetProperty("fan2", out e2))
                    {
                        fan2 = ParseCurveArray(e2, out why);
                        if (fan2 == null) return false;
                    }
                    System.Text.Json.JsonElement es;
                    bool hasSplit = root.TryGetProperty("split", out es);
                    if (hasSplit)
                        split = es.ValueKind == System.Text.Json.JsonValueKind.True;
                    if (fan2 == null)
                    {
                        if (split) { why = "独立控制配置缺少 fan2 曲线"; return false; }
                        fan2 = (int[])fan1.Clone();
                    }
                    if (!hasSplit)
                    {
                        // 没写 split 的旧配置：两条曲线不一样就按独立控制处理
                        for (int i = 0; i < 14; i++)
                            if (fan1[i] != fan2[i]) { split = true; break; }
                    }
                    return true;
                }
            }
            catch (Exception ex) { why = "文件不是有效的 JSON：" + ex.Message; return false; }
        }

        // ---------- 原生文件选择弹窗（Win32 IFileOpenDialog / IFileSaveDialog，和系统「打开 / 另存为」弹窗一致） ----------
        // WinRT 的 FileOpenPicker/FileSavePicker 在本程序（管理员权限、非打包）里弹不出来，改用 Win32 原生对话框。
        private const string CurveConfigFileName = "风扇曲线.json";

        [ComImport, Guid("DC1C5A9C-E88A-4dde-A5A1-60F82A20AEF7")]
        private class FileOpenDialogRcw { }

        [ComImport, Guid("C0B4E2F3-BA21-4773-8DBA-335EC946EB8B")]
        private class FileSaveDialogRcw { }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct FilterSpec
        {
            [MarshalAs(UnmanagedType.LPWStr)] public string pszName;
            [MarshalAs(UnmanagedType.LPWStr)] public string pszSpec;
        }

        // IFileDialog 基接口：FileOpenDialog 与 FileSaveDialog 都实现了它，方法表完全一致。
        [ComImport, Guid("42f85136-db7e-439c-85f1-e4075d135fc8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IFileDialogPick
        {
            [PreserveSig] int Show(IntPtr parent);
            void SetFileTypes(uint cFileTypes, IntPtr rgFilterSpec);
            void SetFileTypeIndex(uint iFileType);
            void GetFileTypeIndex(out uint piFileType);
            void Advise(IntPtr pfde, out uint pdwCookie);
            void Unadvise(uint dwCookie);
            void SetOptions(uint fos);
            void GetOptions(out uint pfos);
            void SetDefaultFolder(IShellItemPick psi);
            void SetFolder(IShellItemPick psi);
            void GetFolder(out IShellItemPick ppsi);
            void GetCurrentSelection(out IShellItemPick ppsi);
            void SetFileName([MarshalAs(UnmanagedType.LPWStr)] string pszName);
            void GetFileName([MarshalAs(UnmanagedType.LPWStr)] out string pszName);
            void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string pszTitle);
            void SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string pszText);
            void SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string pszLabel);
            void GetResult(out IShellItemPick ppsi);
            void AddPlace(IShellItemPick psi, int fdap);
            void SetDefaultExtension([MarshalAs(UnmanagedType.LPWStr)] string pszDefaultExtension);
            void Close(int hr);
            void SetClientGuid(ref Guid guid);
            void ClearClientData();
            void SetFilter(IntPtr pFilter);
            void GetResults(out IntPtr ppenum);
            void GetSelectedItems(out IntPtr ppsai);
        }

        [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellItemPick
        {
            void BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppv);
            void GetParent(out IShellItemPick ppsi);
            void GetDisplayName(uint sigdnName, out IntPtr ppszName);
            void GetAttributes(uint sfgaoMask, out uint psfgaoAttribs);
            void Compare(IShellItemPick psi, uint hint, out int piOrder);
        }

        // save = true：另存为弹窗（默认文件名「风扇曲线.json」，可改名字/目录）；save = false：打开文件弹窗（选单个 .json）。
        private static string PickFileDialog(IntPtr owner, string title, bool save)
        {
            object com = save ? (object)new FileSaveDialogRcw() : new FileOpenDialogRcw();
            var dlg = (IFileDialogPick)com;
            try
            {
                uint opts;
                dlg.GetOptions(out opts);
                if (save)
                    dlg.SetOptions(opts | 0x40u | 0x800u | 0x2u | 0x8u);    // FOS_FORCEFILESYSTEM | FOS_PATHMUSTEXIST | FOS_OVERWRITEPROMPT | FOS_NOCHANGEDIR
                else
                    dlg.SetOptions(opts | 0x40u | 0x800u | 0x1000u | 0x8u); // FOS_FORCEFILESYSTEM | FOS_PATHMUSTEXIST | FOS_FILEMUSTEXIST | FOS_NOCHANGEDIR
                if (!string.IsNullOrEmpty(title)) dlg.SetTitle(title);
                dlg.SetOkButtonLabel(save ? "保存" : "打开");
                // 文件类型过滤：风扇曲线配置 (*.json) / 所有文件 (*.*)
                var specs = new FilterSpec[2];
                specs[0].pszName = "风扇曲线配置 (*.json)";
                specs[0].pszSpec = "*.json";
                specs[1].pszName = "所有文件 (*.*)";
                specs[1].pszSpec = "*.*";
                int sz = Marshal.SizeOf(typeof(FilterSpec));
                IntPtr pSpec = Marshal.AllocCoTaskMem(sz * specs.Length);
                try
                {
                    for (int i = 0; i < specs.Length; i++)
                        Marshal.StructureToPtr(specs[i], new IntPtr(pSpec.ToInt64() + i * sz), false);
                    dlg.SetFileTypes((uint)specs.Length, pSpec);
                }
                finally { Marshal.FreeCoTaskMem(pSpec); }
                if (save)
                {
                    dlg.SetFileName(CurveConfigFileName);
                    dlg.SetDefaultExtension("json");
                }
                int hr = dlg.Show(owner);
                if (hr != 0) return null;
                IShellItemPick item;
                dlg.GetResult(out item);
                try
                {
                    IntPtr p;
                    item.GetDisplayName(0x80058000u, out p);   // SIGDN_FILESYSPATH
                    try { return p == IntPtr.Zero ? null : Marshal.PtrToStringUni(p); }
                    finally { if (p != IntPtr.Zero) Marshal.FreeCoTaskMem(p); }
                }
                finally { Marshal.ReleaseComObject(item); }
            }
            finally { Marshal.ReleaseComObject(dlg); }
        }

        private void OnExportCurve(object sender, RoutedEventArgs e)
        {
            try
            {
                string path = PickFileDialog(WindowNative.GetWindowHandle(this), "导出风扇曲线配置", true);
                if (string.IsNullOrEmpty(path)) return;
                var vals = Curve.GetValues();
                var vals2 = _curveSplit ? Curve2.GetValues() : vals;
                File.WriteAllText(path, BuildCurveConfigJson(vals, vals2, _curveSplit), new UTF8Encoding(false));
                SetStatus("已导出风扇曲线配置：" + path, false);
            }
            catch (Exception ex) { SetStatus("导出失败：" + ex.Message, warn: true); }
        }

        private void OnImportCurve(object sender, RoutedEventArgs e)
        {
            try
            {
                string path = PickFileDialog(WindowNative.GetWindowHandle(this), "导入风扇曲线配置", false);
                if (string.IsNullOrEmpty(path)) return;
                string text = File.ReadAllText(path, Encoding.UTF8);
                int[] f1, f2; bool split; string why;
                if (!TryParseCurveConfig(text, out f1, out f2, out split, out why))
                {
                    SetStatus("导入失败：" + why, warn: true);
                    return;
                }
                _curveSplit = split;
                if (split)
                {
                    _customValues = f1;
                    _customValues2 = f2;
                }
                else _unifiedValues = f1;
                _presetMode = 2;
                ApplyCurveModeToCore();
                ShowCurveForMode();
                UpdateFanPresetUi();
                OnApplyCurve(null, null);
                SetStatus("已导入风扇曲线配置：" + Path.GetFileName(path)
                    + (split ? "（独立控制：两个风扇各用一条曲线）" : "（同时控制：一条曲线管两个）"), false);
            }
            catch (Exception ex) { SetStatus("导入失败：" + ex.Message, warn: true); }
        }

#if !DIRECT
        // ---------- Service：安装 / 卸载后台服务 ----------
        // 平时不申请管理员权限；只有点这两个按钮时才用 Verb=runas 弹 UAC，
        // 由 svc-manage.ps1 以管理员身份注册 / 删除 Windows 服务 RedmiFanService。
        private bool _svcBusy;

        private void OnInstallService(object sender, RoutedEventArgs e) => RunServiceAction("install");

        private void OnUninstallService(object sender, RoutedEventArgs e) => RunServiceAction("uninstall");

        private void SetSvcBusy(bool busy)
        {
            _svcBusy = busy;
            try { if (BtnSvcInstall != null) BtnSvcInstall.IsEnabled = !busy; } catch { }
            try { if (BtnSvcUninstall != null) BtnSvcUninstall.IsEnabled = !busy; } catch { }
        }

        private void SvcMsg(string text, bool warn)
        {
            try
            {
                if (TxtSvcMsg == null) return;
                TxtSvcMsg.Text = text;
                TxtSvcMsg.Foreground = (Brush)Application.Current.Resources[warn ? "WarnMain" : "TextTitle"];
                TxtSvcMsg.Visibility = Visibility.Visible;
            }
            catch { }
        }

        private void RunServiceAction(string action)
        {
            if (_svcBusy) return;
            string script = Path.Combine(AppContext.BaseDirectory, "svc-manage.ps1");
            if (!File.Exists(script))
            {
                SetStatus("找不到 svc-manage.ps1：请重新解压完整发布包（别只拷 exe）", true);
                return;
            }
            SetSvcBusy(true);
            bool handedOff = false;
            SvcMsg(action == "install" ? "正在请求管理员权限…在 UAC 窗口点「是」后，会安装后台服务并启动热键助手（FanHotkey）。"
                                       : "正在请求管理员权限…在 UAC 窗口点「是」后，会卸载后台服务并移除热键助手。", false);
            try
            {
                SetStatus(action == "install" ? "正在请求管理员权限：安装服务…" : "正在请求管理员权限：卸载服务…", false);
                var psi = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"" + script + "\" -Action " + action,
                    UseShellExecute = true,
                    Verb = "runas",
                    WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden,
                    WorkingDirectory = AppContext.BaseDirectory,
                };
                System.Diagnostics.Process p;
                try { p = System.Diagnostics.Process.Start(psi); }
                catch (System.ComponentModel.Win32Exception ex)
                {
                    // 1223 = 用户在 UAC 框点了「否」
                    SetStatus(ex.NativeErrorCode == 1223 ? "已取消管理员授权，服务没有改动" : "启动管理员进程失败：" + ex.Message, true);
                    SvcMsg(ex.NativeErrorCode == 1223 ? "已取消管理员授权，服务没有改动。" : "启动管理员进程失败：" + ex.Message, true);
                    return;
                }
                if (p == null) { SetStatus("启动管理员进程失败", true); return; }
                p.EnableRaisingEvents = true;
                p.Exited += (s, a) =>
                {
                    int rc = -1;
                    try { rc = p.ExitCode; } catch { }
                    try { DispatcherQueue.TryEnqueue(() => OnServiceActionDone(action, rc)); } catch { }
                };
                handedOff = true; // 交给 Exited 回调收尾
            }
            catch (Exception ex) { SetStatus("服务操作失败：" + ex.Message, true); }
            finally { if (!handedOff) SetSvcBusy(false); }
        }

        private void OnServiceActionDone(string action, int rc)
        {
            SetSvcBusy(false);
            try
            {
                if (action == "install")
                {
                    if (rc == 0)
                    {
                        // 服务重启后内核是「未初始化」：用新的连接重新初始化，否则界面会一直显示 --
                        _coreOk = InitCore();
                        if (_coreOk) ApplyFanPreset(_presetMode);
                        if (_coreOk) { SetStatus("服务已安装并启动", false); SvcMsg("已安装并启动：后台服务 + 热键助手（FanHotkey）。", false); }
                        else { SetStatus("服务已安装，但内核还没连上：等一两秒再点「开始诊断」", true); SvcMsg("服务已安装，但内核还没连上：等一两秒再点「开始诊断」。", true); }
                    }
                    else { SetStatus("安装服务失败（退出码 " + rc + "）", true); SvcMsg("安装服务失败（退出码 " + rc + "），详情见同目录的 svc-manage.log。", true); }
                }
                else
                {
                    if (rc == 0)
                    {
                        _coreOk = false;
                        SetStatusPersistent("后台服务已卸载。再点「安装服务」可重新装回；也可以直接退出程序", warn: true);
                        SvcMsg("已卸载后台服务和热键助手（FanHotkey）。再点「安装服务」可以装回。", false);
                    }
                    else { SetStatus("卸载服务失败（退出码 " + rc + "）", true); SvcMsg("卸载服务失败（退出码 " + rc + "），详情见同目录的 svc-manage.log。", true); }
                }
            }
            catch (Exception ex) { SetStatus("服务操作结束后的处理出错：" + ex.Message, true); }
            UpdateSvcUi();
        }

        /// <summary>设置页「其他」里的后台服务状态小字。</summary>
        private void UpdateSvcUi()
        {
            try
            {
                bool installed = false;
                try { using (var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\RedmiFanService")) installed = k != null; } catch { }
                bool proc = false;
                try { proc = System.Diagnostics.Process.GetProcessesByName("FanService").Length > 0; } catch { }
                bool hk = false;
                try { hk = System.Diagnostics.Process.GetProcessesByName("FanHotkey").Length > 0; } catch { }
                if (TxtSvcState != null)
                    TxtSvcState.Text = (installed
                        ? (proc ? "后台服务：已安装 · 运行中" : "后台服务：已安装 · 未运行")
                        : "后台服务：未安装")
                        + "　·　" + (hk ? "热键助手：运行中" : "热键助手：未运行");
            }
            catch { }
        }
#endif
        // XAML 里的服务按钮只给Service用（DIRECT 下 SvcPanel 始终 Collapsed）；这里给两个空处理函数，
        // 让 XAML 的 Click 引用在 DIRECT 编译时也有对应方法。
#if DIRECT
        private void OnInstallService(object sender, RoutedEventArgs e) { }

        private void OnUninstallService(object sender, RoutedEventArgs e) { }
#endif

        private void OnReloadCfg(object sender, RoutedEventArgs e)
        {
            int n = FanCtrl.Core.ReloadSettingCfgFromDisk();
            if (n < 0) { SetStatus("读不到 FanSetting.cfg", warn: true); return; }
            try { _cfgStamp = File.GetLastWriteTimeUtc(Path.Combine(AppContext.BaseDirectory, "FanSetting.cfg")); } catch { }
            // 重新载入后按当前档位再套一次：重载的是 cfg 里的曲线，别让界面上选着的档位名不副实
            ApplyFanPreset(_presetMode);
            _curveDirty = false;
            RefreshApplyButton();
            SetStatus($"已从 cfg 重新载入 {n} 档", warn: false);
        }

        private void OnFanPreset(object sender, RoutedEventArgs e)
        {
            if (!(sender is Button b) || !(b.Tag is string tag)) return;
            ApplyFanPreset(int.Parse(tag));
        }

        private void ApplyFanPreset(int mode)
        {

            if (mode == 0)
            {
                FanCtrl.Core.StopAndReleaseFans();
                _autoRun = false;
                SetStatus("风扇已交还 EC（安静档：停止自动调速）", warn: false);
            }
            else
            {
                int[] perf = { 25, 30, 35, 40, 45, 50, 55, 58, 60, 60, 60, 60, 60, 60 };
                int[] vals, vals2;
                if (mode == 1) { vals = perf; vals2 = perf; }
                else
                {
                    // 自定义档：同控时两路用同一条统一曲线；分控时风扇 1 用 curve1、风扇 2 用 curve2。
                    // 两条独立曲线和统一曲线分开存（_unifiedValues），互不覆盖。
                    if (_curveSplit)
                    {
                        vals = LoadCurve(0);
                        vals2 = LoadCurve(1);
                    }
                    else
                    {
                        vals = _unifiedValues ?? LoadCurve(0);
                        vals2 = vals;
                    }
                }

                var cfg = FanCtrl.Core.ReadConfig();
                for (int i = 0; i < 14; i++)
                {
                    cfg.SetFanRpm(0, 13 - i, vals[i]);
                    cfg.SetFanRpm(1, 13 - i, vals2[i]);
                }
                cfg.WriteToCoreGlobals();
                FanCtrl.Core.ForceRefreshSpeeds();
                // 同时把这条曲线写回 FanSetting.cfg：否则下次启动内核读到的还是上一次「应用曲线」留下的旧档位，
                // 而界面仍然显示「性能」——就是 49°C 却 6000 RPM 的那种对不上。
                try
                {
                    string werr = "";
                    FanCtrl.Core.WriteCurveToSettingCfg(ref werr);
                    _cfgStamp = File.GetLastWriteTimeUtc(Path.Combine(AppContext.BaseDirectory, "FanSetting.cfg"));
                }
                catch { }
                // 性能档两路一样；自定义档按同控/分控分别填两条，且不再覆盖已保存的 fan2 曲线。
                Curve.SetValues(vals);
                Curve2.SetValues(vals2);
                if (mode == 2)
                {
                    if (_curveSplit) { _customValues = vals; _customValues2 = vals2; }
                    else _unifiedValues = vals;
                }
                _autoRun = true;
                SetStatus(mode == 1 ? "已切到性能曲线" : "已切回自定义曲线", warn: false);
            }

            _presetMode = mode;
            ShowCurveForMode();
            UpdateFanPresetUi();
            SaveSettings();
        }

        private void UpdateFanPresetUi()
        {
            // 下标 = 档位编号：0 安静 1 性能 2 自定义
            var map = new[] { BtnQuiet, BtnPerf, BtnCustom };
            for (int i = 0; i < map.Length; i++)
            {
                bool on = i == _presetMode;
                PaintButton(map[i], on ? _cAccentTint : _cOutline,
                            on ? _hovAccentTint : HovOutline,
                            on ? _prsAccentTint : PrsOutline);
                map[i].Foreground = on
                    ? new SolidColorBrush(_accentTintText)
                    : (Brush)Application.Current.Resources["TextDim"];
                map[i].BorderBrush = on
                    ? (Brush)Application.Current.Resources["AccentMain"]
                    : (Brush)Application.Current.Resources["CardBorder"];
            }
        }

        /// <summary>曲线区显示「当前档位」的曲线：安静/性能/默认只读展示，自定义可编辑。</summary>
        private void ShowCurveForMode()
        {
            _loadingCurve = true;
            try
            {
                if (_presetMode == 0)
                {
                    Curve.ReadOnly = true;
                    Curve2.ReadOnly = true;
                    Curve.SetValues(QuietCurveArr);
                    Curve2.SetValues(QuietCurveArr);
                    TxtCurveHint.Text = "安静档的风扇交还 EC，上图只是该档的参考曲线，不可编辑。" + "\n" + "想改转速请点「自定义」，改完点【应用曲线】。";
                }
                else if (_presetMode == 1)
                {
                    Curve.ReadOnly = true;
                    Curve2.ReadOnly = true;
                    Curve.SetValues(PerfCurveArr);
                    Curve2.SetValues(PerfCurveArr);
                    TxtCurveHint.Text = "性能档的曲线只读，不可编辑。" + "\n" + "想用自己调的曲线，点「自定义」修改，改完点【应用曲线】。";
                }
                else
                {
                    Curve.ReadOnly = false;
                    Curve2.ReadOnly = false;
                    if (_customValues == null) _customValues = LoadCurve(0);
                    if (_customValues2 == null) _customValues2 = LoadCurve(1);
                    if (_unifiedValues == null) _unifiedValues = (int[])_customValues.Clone();
                    if (_curveSplit)
                    {
                        Curve.SetValues(_customValues);
                        Curve2.SetValues(_customValues2);
                    }
                    else
                    {
                        // 同控：编辑的是统一曲线（Curve2 此时隐藏）
                        Curve.SetValues(_unifiedValues);
                        Curve2.SetValues(_unifiedValues);
                    }
                    UpdateCurveHint();
                }
            }
            finally { _loadingCurve = false; }

            UpdateCurveModeUi();
            BtnApply.IsEnabled = _presetMode == 2;
            _curveDirty = false;
            RefreshApplyButton();
        }

        // ---------- 曲线模式：一条管两个 / 每个风扇一条 ----------
        private void OnCurveModeToggled(object sender, RoutedEventArgs e)
        {
            if (SwCurveMode == null) return;
            bool wantSplit = SwCurveMode.IsOn;
            if (wantSplit == _curveSplit) return;   // UpdateCurveModeUi 同步状态时也会触发 Toggled
            _curveSplit = wantSplit;
            if (!wantSplit)
            {
                // 独立控制 → 同时控制：统一曲线沿用刚才 GPU 风扇那条（原有行为），
                // 但独立控制的两条曲线（_customValues/_customValues2）原样保留，不再被统一曲线覆盖。
                int[] gpu = _customValues2 ?? LoadCurve(1);
                if (gpu != null && gpu.Length == 14) _unifiedValues = (int[])gpu.Clone();
            }
            // 切到分控：编辑器换回之前保存的 curve1 / curve2；切到同控：显示统一曲线。
            ApplyCurveModeToCore();
            ShowCurveForMode();
            UpdateCurveModeUi();
            SaveSettings();
            if (_presetMode == 2 && _coreOk)
            {
                // 立刻把当前模式的曲线写进内核：同控 → 统一曲线；分控 → 两条各自的曲线
                OnApplyCurve(null, null);
            }
            else
            {
                SetStatus(_curveSplit
                    ? "曲线模式：每个风扇一条（CPU 风扇跟 CPU、GPU 风扇跟 GPU）"
                    : "曲线模式：一条曲线管两个（两路取同一个温度、同一个转速）", false);
            }
        }

        /// <summary>把「一条 / 每条」告诉内核：统一模式下两路用同一温度，转速才会一致。</summary>
        private void ApplyCurveModeToCore()
        {
            if (!_coreOk) return;
            try { FanCtrl.Core.SetUnified(!_curveSplit); } catch { }
        }

        private void OnPickFan(object sender, RoutedEventArgs e)
        {
            if (!(sender is Button b) || !(b.Tag is string tag)) return;
            int f = 0;
            int.TryParse(tag, out f);
            _curveFanSel = f == 1 ? 1 : 0;
            UpdateCurveModeUi();
        }

        /// <summary>按钮选中态：和风扇档位的安静/性能/自定义一致（红底红字）。</summary>
        private void PaintCurveTab(Button b, bool on)
        {
            if (b == null) return;
            PaintButton(b, on ? _cAccentTint : _cOutline,
                        on ? _hovAccentTint : HovOutline,
                        on ? _prsAccentTint : PrsOutline);
            b.Foreground = on
                ? new SolidColorBrush(_accentTintText)
                : (Brush)Application.Current.Resources["TextDim"];
            b.BorderBrush = on
                ? (Brush)Application.Current.Resources["AccentMain"]
                : (Brush)Application.Current.Resources["CardBorder"];
        }

        private void UpdateCurveModeUi()
        {
            try
            {
                bool each = _curveSplit;
                if (FanPick != null) FanPick.Visibility = each ? Visibility.Visible : Visibility.Collapsed;
                if (Curve != null) Curve.Visibility = (!each || _curveFanSel == 0) ? Visibility.Visible : Visibility.Collapsed;
                if (Curve2 != null) Curve2.Visibility = (each && _curveFanSel == 1) ? Visibility.Visible : Visibility.Collapsed;

                // 原生 ToggleSwitch：On（白点靠右）= 独立控制；Off（白点靠左）= 同时控制
                if (SwCurveMode != null && SwCurveMode.IsOn != each) SwCurveMode.IsOn = each;
                PaintCurveTab(BtnFan1, _curveFanSel == 0);
                PaintCurveTab(BtnFan2, _curveFanSel == 1);
                UpdateCurveHint();
            }
            catch { }
        }

        private void UpdateCurveHint()
        {
            if (_presetMode != 2) return;
            TxtCurveHint.Text = "纵轴数值 ×100 = 转速（60 即 6000 RPM）；填 0 = 交还 EC 控制。\n"
                + (_curveSplit
                    ? "现在编辑的是「" + (_curveFanSel == 0 ? "CPU 风扇" : "GPU 风扇") + "」，两个风扇各用各的曲线。\n"
                    : "这一条曲线同时给两个风扇用；想让两个风扇不一样，把上面的开关拨到「独立控制」。\n")
                + "鼠标拖动圆点，或点一下曲线区后用 ←/→ 换档位、↑/↓ 调速（按住 Shift 一次 500 RPM）。\n"
                + "改完点【应用曲线】才生效。";
        }

        private void RefreshApplyButton()
        {
            BtnApply.Content = _presetMode != 2
                ? (_presetMode == 0 ? "安静档无需应用" : "性能档无需应用")
                : (_curveDirty ? "应用曲线  ✱" : "应用曲线");
            ApplyApplyHover();
        }

        // =========================================================================================
        //  主题
        // =========================================================================================
        private void ApplyTheme()
        {
            AppTheme.Apply(_dark, _accentHex);
            if (Content is FrameworkElement rootFe)
                rootFe.RequestedTheme = _dark ? ElementTheme.Dark : ElementTheme.Light;
            _chipOver.Clear();
            ApplyTitleBar();
            RootGrid.Background = (Brush)Application.Current.Resources["WindowBg"];
            Curve.ApplyTheme();
            Curve2.ApplyTheme();
            if (BtnThemeToggle?.Content is FontIcon themeGlyph) themeGlyph.Glyph = _dark ? "\uE706" : "\uE708";
            ToolTipService.SetToolTip(BtnThemeToggle, _dark ? "切换到浅色主题" : "切换到深色主题");
            ApplyButtonHovers();
            SetNavActive(_navPage);
            // 整机开关卡里的性能模式 / 显卡模式 / 键锁也是代码上色，
            // 换主题后必须重画，否则会留着上一套配色的底色
            UpdatePerfUi();
            UpdateGpuUi();
            SetChip(ChkTouchpad, ChkTouchpad.IsChecked == true ? 1 : 0);
            SetChip(ChkWinKey, ChkWinKey.IsChecked == true ? 1 : 0);
            UpdateFanPresetUi();
            UpdateCurveModeUi();
            ApplySliderAccent();
            HighlightPill(_pwrPreset);
            UpdateAccentUi();
            UpdateBarGradientUi();
            // 更换强调色后清掉正在进行的chip颜色动画，并在当前指针状态下立即重绘。
            foreach (var chip in _chips)
            {
                if (_chipBrush.TryGetValue(chip, out var brush) && brush != null)
                    for (int i = _fades.Count - 1; i >= 0; i--)
                        if (ReferenceEquals(_fades[i].Brush, brush)) _fades.RemoveAt(i);
                ApplyChipPaint(chip);
            }
        }

        private static readonly string[] AccentPresetNames =
            { "玫红", "橙色", "金色", "绿色", "青色", "蓝色", "紫色" };
        private static readonly string[] AccentPresetHex =
            { "FF1F4F", "FF7A00", "FFC300", "00C466", "00B4D8", "1F7BFF", "8B4DFF" };
        // 旧版预设色：读取时迁移到新的鲜艳预设，避免升级后已选预设变成未高亮的"自定义"。
        private static readonly string[] AccentLegacyHex =
            { "FF2D3D", "F07828", "D6A514", "25A96A", "159EB5", "3978D4", "8B5CC7" };
        private Button[] AccentPresetButtons => new Button[]
            { BtnAccentRose, BtnAccentOrange, BtnAccentGold, BtnAccentGreen, BtnAccentCyan, BtnAccentBlue, BtnAccentPurple };

        private static string ColorHex(Windows.UI.Color color)
            => color.R.ToString("X2") + color.G.ToString("X2") + color.B.ToString("X2");

        private void UpdateAccentUi()
        {
            if (AccentPreview == null || TxtAccentHex == null) return;
            // 色块呈现用户选的原始色；实际界面色由 AppTheme 按背景对比度微调。
            var picked = AppTheme.TryParseHex(_accentHex, out var saved)
                ? saved : Windows.UI.Color.FromArgb(255, 255, 31, 79);
            AccentPreview.Background = new SolidColorBrush(picked);
            TxtAccentHex.Text = "#" + ColorHex(picked);
            var buttons = AccentPresetButtons;
            for (int i = 0; i < buttons.Length; i++)
            {
                if (buttons[i] == null) continue;
                bool selected = _accentHex == null ? i == 0
                    : string.Equals(_accentHex, AccentPresetHex[i], StringComparison.OrdinalIgnoreCase);
                buttons[i].BorderBrush = new SolidColorBrush(selected ? _cAccent : ResColor("CardBorder", HovOutline));
                buttons[i].BorderThickness = new Thickness(selected ? 2 : 1);
            }
        }

        private void OnAccentPreset(object sender, RoutedEventArgs e)
        {
            if (!(sender is Button button) || !(button.Tag is string hex) || !AppTheme.TryParseHex(hex, out _)) return;
            _accentHex = hex.ToUpperInvariant();
            ApplyTheme();
            SaveSettings();
            int index = Array.IndexOf(AccentPresetHex, _accentHex);
            SetStatus("强调色已切换为「" + (index >= 0 ? AccentPresetNames[index] : "自定义") + "」", false);
        }

        private async void OnAccentPick(object sender, RoutedEventArgs e)
        {
            try
            {
                var initial = AppTheme.TryParseHex(_accentHex, out var savedAccent)
                    ? savedAccent
                    : ResColor("AccentMain", Windows.UI.Color.FromArgb(255, 255, 31, 79));
                var picker = new ColorPicker
                {
                    Color = initial,
                    IsAlphaEnabled = false,
                    IsColorChannelTextInputVisible = true,
                    IsColorPreviewVisible = true,
                    IsMoreButtonVisible = true,
                    MinWidth = 320,
                    MaxWidth = 420
                };
                var hexPreview = new TextBlock
                {
                    Text = "#" + ColorHex(initial),
                    FontFamily = new FontFamily("Consolas"),
                    FontSize = 13,
                    VerticalAlignment = VerticalAlignment.Center
                };
                var previewSwatch = new Border
                {
                    Width = 24,
                    Height = 24,
                    CornerRadius = new CornerRadius(12),
                    BorderThickness = new Thickness(1),
                    BorderBrush = (Brush)Application.Current.Resources["CardBorder"],
                    Background = new SolidColorBrush(initial),
                    Margin = new Thickness(0, 0, 8, 0)
                };
                var content = new StackPanel { Spacing = 8 };
                content.Children.Add(picker);
                var previewRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                previewRow.Children.Add(previewSwatch);
                previewRow.Children.Add(hexPreview);
                content.Children.Add(previewRow);
                picker.ColorChanged += (s, args) =>
                {
                    previewSwatch.Background = new SolidColorBrush(args.NewColor);
                    hexPreview.Text = "#" + ColorHex(args.NewColor);
                };

                var dialog = new ContentDialog
                {
                    XamlRoot = RootGrid.XamlRoot,
                    Title = "自定义强调色",
                    Content = content,
                    PrimaryButtonText = "应用",
                    CloseButtonText = "取消",
                    DefaultButton = ContentDialogButton.Primary
                };
                if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

                _accentHex = ColorHex(picker.Color);
                ApplyTheme();
                SaveSettings();
                SetStatus("自定义强调色已应用：#" + _accentHex, false);
            }
            catch (Exception ex)
            {
                Program.Error("打开自定义颜色选择器失败：\r\n\r\n" + ex.Message);
            }
        }

        private void OnAccentReset(object sender, RoutedEventArgs e)
        {
            _accentHex = null;
            ApplyTheme();
            SaveSettings();
            SetStatus("强调色已恢复默认", false);
        }

        private static Windows.UI.Color ResolveBarColor(string hex, Windows.UI.Color fallback)
            => AppTheme.TryParseHex(hex, out var value) ? value : fallback;

        private void UpdateBarGradientUi()
        {
            var start = ResolveBarColor(_barStartHex, DefaultBarStart);
            var end = ResolveBarColor(_barEndHex, DefaultBarEnd);
            if (TxtBarStartHex != null) TxtBarStartHex.Text = "#" + ColorHex(start);
            if (TxtBarEndHex != null) TxtBarEndHex.Text = "#" + ColorHex(end);
            if (BarStartPreview != null) BarStartPreview.Background = new SolidColorBrush(start);
            if (BarEndPreview != null) BarEndPreview.Background = new SolidColorBrush(end);
            try
            {
                // XAML里的这些条使用StaticResource，必须修改共享画刷本体，替换资源键不会刷新已加载控件。
                if (RootGrid.Resources["BarGradient"] is LinearGradientBrush brush)
                {
                    while (brush.GradientStops.Count < 5) brush.GradientStops.Add(new GradientStop());
                    var colors = _barStartHex == null && _barEndHex == null
                        ? new[]
                        {
                            Windows.UI.Color.FromArgb(255, 0x2F, 0x5B, 0xFF),
                            Windows.UI.Color.FromArgb(255, 0x7A, 0x46, 0xFF),
                            Windows.UI.Color.FromArgb(255, 0xC6, 0x2C, 0xC4),
                            Windows.UI.Color.FromArgb(255, 0xF3, 0x20, 0x50),
                            Windows.UI.Color.FromArgb(255, 0xFF, 0x1A, 0x2E)
                        }
                        : new[] { start, Blend(start, end, 0.70), Blend(start, end, 0.50), Blend(start, end, 0.28), end };
                    var offsets = new[] { 0.00, 0.34, 0.62, 0.84, 1.00 };
                    for (int i = 0; i < 5; i++)
                    {
                        brush.GradientStops[i].Color = colors[i];
                        brush.GradientStops[i].Offset = offsets[i];
                    }
                    while (brush.GradientStops.Count > 5) brush.GradientStops.RemoveAt(brush.GradientStops.Count - 1);
                }
            }
            catch { }
            try { MemBarFill.Background = MemBarGradientBrush(); } catch { }
        }

        private async void PickBarColor(bool isStart)
        {
            try
            {
                string current = isStart ? _barStartHex : _barEndHex;
                var initial = ResolveBarColor(current, isStart ? DefaultBarStart : DefaultBarEnd);
                var picker = new ColorPicker
                {
                    Color = initial,
                    IsAlphaEnabled = false,
                    IsColorChannelTextInputVisible = true,
                    IsColorPreviewVisible = true,
                    IsMoreButtonVisible = true,
                    MinWidth = 320,
                    MaxWidth = 420
                };
                var dialog = new ContentDialog
                {
                    XamlRoot = RootGrid.XamlRoot,
                    Title = isStart ? "选择进度条起始色" : "选择进度条结束色",
                    Content = picker,
                    PrimaryButtonText = "应用",
                    CloseButtonText = "取消",
                    DefaultButton = ContentDialogButton.Primary
                };
                if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
                if (isStart) _barStartHex = ColorHex(picker.Color);
                else _barEndHex = ColorHex(picker.Color);
                UpdateBarGradientUi();
                SaveSettings();
                SetStatus("进度条颜色已保存", false);
            }
            catch (Exception ex) { Program.Error("打开进度条颜色选择器失败：\\r\\n\\r\\n" + ex.Message); }
        }

        private void OnBarStartPick(object sender, RoutedEventArgs e) => PickBarColor(true);
        private void OnBarEndPick(object sender, RoutedEventArgs e) => PickBarColor(false);
        private void OnBarReset(object sender, RoutedEventArgs e)
        {
            _barStartHex = null;
            _barEndHex = null;
            UpdateBarGradientUi();
            SaveSettings();
            SetStatus("进度条渐变已恢复默认", false);
        }

        // --- 最小窗口尺寸：WinUI 3 没有公开接口，只能用 WM_GETMINMAXINFO ---
        private const uint WM_GETMINMAXINFO_W = 0x0024;
        private const uint WM_WINDOWPOSCHANGING_W = 0x0046;
        private const uint WM_SHOWWINDOW_W = 0x0018;
        private const int SW_HIDE_W = 0;
        private const uint SWP_SHOWWINDOW_BIT = 0x0040;
        private const double MinWinW = 980, MinWinH = 690;

        /// <summary>--tray 启动时为 false：拦截一切「显示窗口」的请求，直到用户真正来点托盘。</summary>
        private volatile bool _allowShow = true;

        [StructLayout(LayoutKind.Sequential)]
        private struct WINDOWPOS
        {
            public IntPtr hwnd;
            public IntPtr hwndInsertAfter;
            public int x, y, cx, cy;
            public uint flags;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct POINTW { public int X; public int Y; }

        [StructLayout(LayoutKind.Sequential)]
        private struct MINMAXINFO
        {
            public POINTW ptReserved, ptMaxSize, ptMaxPosition, ptMinTrackSize, ptMaxTrackSize;
        }

        private delegate IntPtr SubclassProc(IntPtr h, uint msg, IntPtr w, IntPtr l, UIntPtr id, IntPtr data);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("comctl32.dll", SetLastError = true)]
        private static extern bool SetWindowSubclass(IntPtr hWnd, SubclassProc proc, UIntPtr id, IntPtr data);

        [DllImport("comctl32.dll", SetLastError = true)]
        private static extern IntPtr DefSubclassProc(IntPtr hWnd, uint msg, IntPtr w, IntPtr l);

        private SubclassProc _minSizeProc;

        private void HookMinSize()
        {
            try
            {
                var hwnd = WindowNative.GetWindowHandle(this);
                _minSizeProc = (h, msg, w, l, id, data) =>
                {
                    if (msg == WM_SHOWWINDOW_W && !_allowShow)
                    {
                        // WinUI 内部是用 ShowWindow 把窗口亮出来的，这里直接吞掉，
                        // 窗口就一帧都不会画到屏幕上（也就没有黑框一闪）。
                        ShowWindow(h, SW_HIDE_W);
                        return IntPtr.Zero;
                    }
                    if (msg == WM_WINDOWPOSCHANGING_W && !_allowShow)
                    {
                        // 窗口在 --tray 启动时不该出现：把「显示」标志抹掉，
                        // 这样 WinUI 内部的 ShowWindow 也不会真的把窗口画出来（不会闪）。
                        var wp = Marshal.PtrToStructure<WINDOWPOS>(l);
                        wp.flags &= ~SWP_SHOWWINDOW_BIT;
                        Marshal.StructureToPtr(wp, l, false);
                    }
                    if (msg == WM_GETMINMAXINFO_W)
                    {
                        double s = GetDpiForWindow(h) / 96.0;
                        if (s <= 0) s = 1.0;
                        var mmi = Marshal.PtrToStructure<MINMAXINFO>(l);
                        mmi.ptMinTrackSize.X = (int)(MinWinW * s);
                        mmi.ptMinTrackSize.Y = (int)(MinWinH * s);
                        Marshal.StructureToPtr(mmi, l, false);
                    }
                    return DefSubclassProc(h, msg, w, l);
                };
                SetWindowSubclass(hwnd, _minSizeProc, (UIntPtr)1, IntPtr.Zero);
            }
            catch { }
        }

        [DllImport("dwmapi.dll", SetLastError = true)]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

        private void ApplyTitleBar()
        {
            try
            {
                var hwnd = WindowNative.GetWindowHandle(this);
                if (!AppWindowTitleBar.IsCustomizationSupported()) return;
                var aw = AppWindow.GetFromWindowId(Win32Interop.GetWindowIdFromWindow(hwnd));
                if (aw == null) return;

                // 系统标题栏的底色由 DWM 决定（DWMWA_USE_IMMERSIVE_DARK_MODE = 20），
                // 不改它的话深色主题下依然是白底，白色图标就"消失"了。
                int immersive = _dark ? 1 : 0;
                DwmSetWindowAttribute(hwnd, 20, ref immersive, sizeof(int));

                // 把内容延伸进标题栏：这样标题栏就是自己画的（跟随主题），窗口按钮也才吃配色。
                ExtendsContentIntoTitleBar = true;
                SetTitleBar(TopBar);

                var tb = aw.TitleBar;
                tb.ExtendsContentIntoTitleBar = true;

                // 右上角那三个窗口按钮是系统盖在我们内容上的，留出它们占的宽度，别压住"浅色/设置"。
                double scale = GetDpiForWindow(hwnd) / 96.0;
                if (scale <= 0) scale = 1.0;
                double right = tb.RightInset / scale + 6;
                TopBar.Padding = new Thickness(24, 0, right, 0);

                var fg = ((SolidColorBrush)Application.Current.Resources["TextMain"]).Color;
                var dim = ((SolidColorBrush)Application.Current.Resources["TextDim"]).Color;
                var clear = Microsoft.UI.Colors.Transparent;

                tb.ButtonBackgroundColor = clear;
                tb.ButtonInactiveBackgroundColor = clear;
                tb.ButtonForegroundColor = fg;
                tb.ButtonInactiveForegroundColor = dim;
                tb.ButtonHoverBackgroundColor = ((SolidColorBrush)Application.Current.Resources["AccentSoft"]).Color;
                tb.ButtonHoverForegroundColor = fg;
                tb.ButtonPressedBackgroundColor = ((SolidColorBrush)Application.Current.Resources["AccentSoftPress"]).Color;
                tb.ButtonPressedForegroundColor = fg;

                UpdateTitleBarPassthrough();
            }
            catch { }
        }

        // 自定义标题栏里，标题栏那一条是「非客户区」，按下会被系统的拖拽逻辑吃掉：
        // 悬停有反馈、点击也生效，但 PointerPressed 收不到，按压缩放自然没有。
        // 把两个按钮的矩形声明成 Passthrough（客户区），事件就正常了。
        private void UpdateTitleBarPassthrough()
        {
            try
            {
                var hwnd = WindowNative.GetWindowHandle(this);
                var area = InputNonClientPointerSource.GetForWindowId(Win32Interop.GetWindowIdFromWindow(hwnd));
                double s = GetDpiForWindow(hwnd) / 96.0;
                if (s <= 0) s = 1.0;

                var list = new System.Collections.Generic.List<RectInt32>();
                foreach (var el in new FrameworkElement[] { })
                {
                    if (el == null || el.ActualWidth <= 0 || el.ActualHeight <= 0) continue;
                    var p = el.TransformToVisual(null).TransformPoint(new Windows.Foundation.Point(0, 0));
                    list.Add(new RectInt32(
                        (int)Math.Round(p.X * s), (int)Math.Round(p.Y * s),
                        (int)Math.Round(el.ActualWidth * s), (int)Math.Round(el.ActualHeight * s)));
                }
                if (list.Count > 0)
                    area.SetRegionRects(NonClientRegionKind.Passthrough, list.ToArray());
            }
            catch { }
        }

        private bool _theming;

        private async void OnToggleTheme(object sender, RoutedEventArgs e)
        {
            if (_theming) return;
            _theming = true;
            FrameworkElement overlayHost = null;
            Grid overlay = null;
            try
            {
                var root = Content as FrameworkElement;

                // 先把当前画面拍成一张位图盖在最上层，换完配色再把这张图淡掉。
                // 比「整窗口淡出 -> 换色 -> 淡入」稳：换色的那次全量重绘被藏在快照下面，
                // 中间不会出现半透明的空档，也就不顿。
                try
                {
                    var rtb = new RenderTargetBitmap();
                    await rtb.RenderAsync(root);
                    if (rtb.PixelWidth > 0 && rtb.PixelHeight > 0)
                    {
                        overlay = new Grid { IsHitTestVisible = false };
                        overlay.Children.Add(new Image { Source = rtb, Stretch = Stretch.Fill });
                        Grid.SetRowSpan(overlay, 3);
                        Grid.SetColumnSpan(overlay, 3);
                        RootGrid.Children.Add(overlay);
                        overlayHost = overlay;
                    }
                }
                catch { }

                _dark = !_dark;
                if (Content is FrameworkElement fe)
                    fe.RequestedTheme = _dark ? ElementTheme.Dark : ElementTheme.Light;
                ApplyTheme();
                SaveSettings();

                if (overlay != null)
                {
                    await Task.Delay(16);
                    Motion.FadeTo(overlay, 0, 260, () => { try { RootGrid.Children.Remove(overlay); } catch { } _theming = false; });
                    var guard = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
                    guard.Tick += (s2, e2) =>
                    {
                        guard.Stop();
                        if (RootGrid.Children.Contains(overlay)) { try { RootGrid.Children.Remove(overlay); } catch { } }
                        _theming = false;
                    };
                    guard.Start();
                }
                else
                {
                    _theming = false;
                }
            }
            catch
            {
                if (overlayHost != null) { try { RootGrid.Children.Remove(overlayHost); } catch { } }
                _theming = false;
            }
        }

        // =========================================================================================
        //  设置 / 状态
        // =========================================================================================
        // 常驻状态（自动调速状态、内核异常）与一次性提示分开：
        // 一次性提示显示 4 秒后自动回到常驻状态，不会一直挂在那里
        private string _statusBase = "";
        private bool _statusBaseWarn;
        private DispatcherTimer _statusTimer;

        private void PaintStatus(string text, bool warn)
        {
            TxtStatus.Text = text;
            TxtStatus.Foreground = (Brush)Application.Current.Resources[warn ? "WarnMain" : "AccentMain"];
        }

        private void SetStatusPersistent(string text, bool warn)
        {
            _statusBase = text;
            _statusBaseWarn = warn;
            PaintStatus(text, warn);
            _statusTimer?.Stop();
        }

        private void RestoreStatus()
        {
            if (string.IsNullOrEmpty(_statusBase)) return;
            PaintStatus(_statusBase, _statusBaseWarn);
        }

        private void SetStatus(string text, bool warn)
        {
            PaintStatus(text, warn);
            if (string.IsNullOrEmpty(_statusBase)) return;
            if (_statusTimer == null)
            {
                _statusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
                _statusTimer.Tick += (s2, e2) => { _statusTimer.Stop(); RestoreStatus(); };
            }
            _statusTimer.Stop();
            _statusTimer.Start();
        }

        // =========================================================================================
        //  设置页（主窗口内换页，和曲线设定同一套）
        // =========================================================================================
        private bool _loadingSet;
        private int _recordingSlot = -1;     // -1 = 没在录制；0 触控板锁，1 Win 键锁
        private bool _keyBusy;
        private Microsoft.UI.Xaml.DispatcherTimer _hotkeyTimer;
        private Services.TpHotkey[] _hotkeyHooks;
        private readonly int[] _hkVk = new int[2];
        private readonly int[] _hkMod = new int[2];
        private static readonly string[] HotkeyNames = { "触控板锁", "Win 键锁" };

        private void LoadSettingsIntoPage()
        {
            _loadingSet = true;
            try
            {
                TxtSetAuto.Text = _autoRun ? "运行中" : "已停止（风扇已交还 EC）";
                SwSetBoot.IsOn = AutoStartEnabled();
#if DIRECT
                if (BootModePanel != null) BootModePanel.Visibility = Visibility.Visible;
                if (RbBootNoUac != null) RbBootNoUac.IsChecked = _bootNoUac;
                if (RbBootUac != null) RbBootUac.IsChecked = !_bootNoUac;
#endif
                UpdateBootHint();
                SwSetReload.IsOn = _autoReloadCfg;
                if (BoxSetPoll != null) BoxSetPoll.Text = _pollSec.ToString();
                CancelHotkeyCapture();
                UpdateHotkeyUi();
            }
            catch { }
            finally { _loadingSet = false; }
        }

        private void OnSetBootToggled(object sender, RoutedEventArgs e)
        {
            if (_loadingSet) return;
            _autoStartWanted = SwSetBoot.IsOn;
            ApplyAutoStart(_autoStartWanted);
        }

        // ---------- Direct：启动方式（弹 UAC / 不弹 UAC） + 运行诊断 ----------
        private void OnBootModeChecked(object sender, RoutedEventArgs e)
        {
            if (_loadingSet) return;
            if (RbBootNoUac == null || RbBootUac == null) return;
            _bootNoUac = RbBootNoUac.IsChecked == true;
            SaveSettings();
            UpdateBootHint();
            // 已经勾了「开机自启动」时，换方式要立刻把旧的登记撤掉、按新方式重新登记
            if (_autoStartWanted) ApplyAutoStart(true);
        }

        /// <summary>刷新「开机自启动」下面的小字和启动方式面板的可见性。</summary>
        private void UpdateBootHint()
        {
            try
            {
#if DIRECT
                if (BootModePanel != null) BootModePanel.Visibility = Visibility.Visible;
                if (TxtBootSub != null)
                    TxtBootSub.Text = _bootNoUac
                        ? "计划任务 · 登录后静默提权启动，不弹 UAC"
                        : "登录后会弹一次 UAC，点「是」才启动";
                if (TxtDiagDesc != null)
                    TxtDiagDesc.Text = "检查管理员权限、PawnIO 驱动、风扇内核和实时读数，并给出解决办法";
#else
                if (BootModePanel != null) BootModePanel.Visibility = Visibility.Collapsed;
                if (TxtBootSub != null) TxtBootSub.Text = "登录后以普通权限自动启动";
                if (TxtDiagDesc != null)
                    TxtDiagDesc.Text = "检查驱动、风扇内核、后台服务，并给出解决办法";
                if (SvcPanel != null) SvcPanel.Visibility = Visibility.Visible;
                UpdateSvcUi();
#endif
            }
            catch { }
        }

        private bool _diagRunning;

        private async void OnRunDiag(object sender, RoutedEventArgs e)
        {
            if (_diagRunning) return;
            _diagRunning = true;
            try
            {
                TxtDiag.Visibility = Visibility.Visible;
                DiagRow.Visibility = Visibility.Visible;
                BtnDiag.Content = "重新诊断";
                TxtDiag.Text = "正在诊断…";
                // 诊断会查询服务/内核：服务没装时每次连接都要等超时。放到后台线程执行，界面不卡死。
                string report = await System.Threading.Tasks.Task.Run(() => Services.Diagnostics.Run());
                TxtDiag.Text = report;
                _diagCleared = false;
                UpdateEcMapLine();
                SetStatus("诊断完成（结果见下方）", report.Contains("发现 "));
            }
            catch (Exception ex)
            {
                TxtDiag.Text = "诊断本身出错了：" + ex.Message;
            }
            finally { _diagRunning = false; }
        }

        private bool _ecCalibrating;

        // 「清空诊断」之后先别把 EC 映射那行又刷回来；回读另加 5 秒节流
        private bool _diagCleared;
        private int _ecMapTick;

        private async void OnEcCalibrate(object sender, RoutedEventArgs e)
        {
            if (_ecCalibrating || _diagRunning) return;
            _ecCalibrating = true;
            if (BtnEcCal != null) BtnEcCal.IsEnabled = false;
            try
            {
                TxtDiag.Visibility = Visibility.Visible;
                DiagRow.Visibility = Visibility.Visible;
                TxtDiag.Text = "正在做风扇控制校准（多轮扫描 + 回读验证，约 20–60 秒）…";
                string report = await System.Threading.Tasks.Task.Run(() => Services.Diagnostics.CalibrateEc());
                TxtDiag.Text = report;
                _diagCleared = false;
                UpdateEcMapLine();
                SetStatus("风扇控制校准完成（结果见下方）", false);
                try { FanCtrl.Core.PollTemperatureOnly(); FanCtrl.Core.PollDisplayOnly(); FanTelemetry(); } catch { }
            }
            catch (Exception ex)
            {
                TxtDiag.Text = "风扇控制校准出错：" + ex.Message;
            }
            finally
            {
                _ecCalibrating = false;
                if (BtnEcCal != null) BtnEcCal.IsEnabled = true;
            }
        }

        private void OnCopyDiag(object sender, RoutedEventArgs e)
        {
            try
            {
                var dp = new Windows.ApplicationModel.DataTransfer.DataPackage();
                dp.SetText(TxtDiag.Text ?? "");
                Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dp);
                SetStatus("已复制诊断结果", false);
            }
            catch (Exception ex) { SetStatus("复制失败：" + ex.Message, true); }
        }

        /// <summary>撞到异常就落一份快照（同类事件 10 分钟内只记一次）。</summary>
        private void FireEvent(string kind, string detail)
        {
            if (_events.Trigger(kind, detail)) SetStatus("已记录异常事件：" + kind, true);
        }

        private void OnOpenEvents(object sender, RoutedEventArgs e)
        {
            try
            {
                System.IO.Directory.CreateDirectory(_events.Dir);
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", "\"" + _events.Dir + "\"") { UseShellExecute = true });
            }
            catch (Exception ex) { SetStatus("打不开事件目录：" + ex.Message, true); }
        }

        /// <summary>开机查一次、之后 6 小时一次；只在「关于」区提示一句，不弹窗。</summary>
        private async void CheckUpdate(bool force = false)
        {
            if (_updateBusy) return;
            if (!force && DateTime.Now - _updateChecked < TimeSpan.FromHours(6)) return;
            _updateBusy = true;
            _updateChecked = DateTime.Now;
            try
            {
                string tag = await Services.UpdateCheck.LatestTagAsync();
                if (tag == null || TxtUpdateHint == null) return;
                string cur = typeof(MainWindow).Assembly.GetName().Version.ToString(2);
                if (!Services.UpdateCheck.IsNewer(tag, cur)) return;
                TxtUpdateHint.Text = "发现新版本 " + tag + "，点右边「更新链接」下载";
                TxtUpdateHint.Visibility = Visibility.Visible;
            }
            catch { }
            finally { _updateBusy = false; }
        }

        private void OnClearDiag(object sender, RoutedEventArgs e)
        {
            if (_diagRunning || _ecCalibrating) return;
            TxtDiag.Text = "";
            TxtDiag.Visibility = Visibility.Collapsed;
            DiagRow.Visibility = Visibility.Collapsed;
            BtnDiag.Content = "开始诊断";
            TxtEcMap.Text = "";                // 常驻的 EC 映射行一起清掉
            _diagCleared = true;
            SetStatus("已清空诊断结果", false);
        }

        /// <summary>设置页诊断卡常驻的那行 EC 映射（含"上次修复"备注），不用点「开始诊断」也能看。</summary>
        private void UpdateEcMapLine()
        {
            try { TxtEcMap.Text = "EC 映射：" + FanCtrl.Core.EcMapSummary; }
            catch (Exception ex) { TxtEcMap.Text = "EC 映射：读取失败（" + ex.Message + "）"; }
        }

        private void OnSetReloadToggled(object sender, RoutedEventArgs e)
        {
            if (_loadingSet) return;
            _autoReloadCfg = SwSetReload.IsOn;
            SaveSettings();
        }

        // ---------- 数据刷新间隔：直接输入数字（1–10 秒） ----------
        private void OnPollBoxBeforeTextChanging(TextBox sender, TextBoxBeforeTextChangingEventArgs args)
        {
            // 只允许数字，最多两位
            string t = args.NewText ?? "";
            if (t.Length > 2) { args.Cancel = true; return; }
            for (int i = 0; i < t.Length; i++)
                if (t[i] < '0' || t[i] > '9') { args.Cancel = true; return; }
        }

        private void OnPollBoxKeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key == Windows.System.VirtualKey.Enter)
            {
                e.Handled = true;
                CommitPollBox();
                try { if (_presetMode == 2) Curve.Focus(FocusState.Programmatic); } catch { }
            }
            else if (e.Key == Windows.System.VirtualKey.Escape)
            {
                e.Handled = true;
                CancelPollBox();
            }
        }

        private void OnPollBoxLostFocus(object sender, RoutedEventArgs e)
        {
            CommitPollBox();
        }

        private bool IsPollBoxFocused()
        {
            try { return ReferenceEquals(Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(RootGrid.XamlRoot), BoxSetPoll); }
            catch { return false; }
        }

        private void CancelPollBox()
        {
            try { BoxSetPoll.Text = _pollSec.ToString(); } catch { }
            try { if (_presetMode == 2) Curve.Focus(FocusState.Programmatic); } catch { }
        }

        /// <summary>把输入框里的数字落成刷新间隔（1–10 秒）；非法输入还原为当前值。</summary>
        private void CommitPollBox()
        {
            if (_loadingSet) return;
            try
            {
                int v;
                if (!int.TryParse((BoxSetPoll.Text ?? "").Trim(), out v)) { BoxSetPoll.Text = _pollSec.ToString(); return; }
                ApplyPoll(v);
            }
            catch { }
        }

        /// <summary>把刷新间隔夹到 1–10 秒并立即生效、写回 ui.ini。</summary>
        private void ApplyPoll(int v)
        {
            if (v < 1) v = 1;
            if (v > 10) v = 10;
            try { if (BoxSetPoll != null) BoxSetPoll.Text = v.ToString(); } catch { }
            if (v == _pollSec) return;
            _pollSec = v;
            try { _sampleTimer.Interval = TimeSpan.FromSeconds(v); } catch { }
            SaveSettings();
            SetStatus("数据刷新间隔已改为 " + v + " 秒", false);
        }

        // 右侧「− / +」按钮：先把框里没提交的数字收下来，再在它的基础上 ±1 秒。
        private void OnPollMinus(object sender, RoutedEventArgs e)
        {
            CommitPollBox();
            ApplyPoll(_pollSec - 1);
        }

        private void OnPollPlus(object sender, RoutedEventArgs e)
        {
            CommitPollBox();
            ApplyPoll(_pollSec + 1);
        }

        private void OnReadKernelCurve(object sender, RoutedEventArgs e)
        {
            try
            {
                _loadingCurve = true;
                try
                {
                    Curve.SetValues(LoadKernelCurve(0));
                    Curve2.SetValues(LoadKernelCurve(1));
                }
                finally { _loadingCurve = false; }
                _curveDirty = false;
                RefreshApplyButton();
                SetStatus("已从内核读取曲线", false);
            }
            catch (Exception ex) { SetStatus("读取失败：" + ex.Message, true); }
        }

        // ---------- 两个开关的快捷键（触控板锁 / Win 键锁） ----------
        private void HookTpHotkey()
        {
            try
            {
                _hotkeyHooks = new Services.TpHotkey[2];
                for (int i = 0; i < 2; i++)
                {
                    int slot = i;
                    var hk = new Services.TpHotkey();
                    if (!hk.Install()) continue;
                    hk.SetKey(_hkVk[slot], _hkMod[slot]);
                    hk.Captured += vk => DispatcherQueue.TryEnqueue(() =>
                    {
                        _recordingSlot = -1;
                        for (int j = 0; j < 2; j++)
                            if (j != slot && _hkVk[j] == vk && _hkMod[j] == hk.ModMask)
                            {
                                UpdateHotkeyUi();
                                TxtHotkeyHint.Text = "这个组合已经给「" + HotkeyNames[j] + "」用了，换一个。";
                                hk.SetKey(_hkVk[slot], _hkMod[slot]);
                                return;
                            }
                        _hkVk[slot] = vk;
                        _hkMod[slot] = hk.ModMask;
                        UpdateHotkeyUi();
                        SaveSettings();
                        SetStatus(HotkeyNames[slot] + "快捷键已设为 " + Services.TpHotkey.Name(vk, hk.ModMask), false);
                    });
                    hk.BareKey += vk => DispatcherQueue.TryEnqueue(() =>
                    {
                        TxtHotkeyHint.Text = "单按 " + Services.TpHotkey.KeyNameOf(vk)
                            + " 不行——平时打字就会误触发。请按住 Ctrl / Alt / Shift / Win 其中一个再按它。";
                    });
                    hk.Triggered += () => DispatcherQueue.TryEnqueue(() =>
                    {
#if DIRECT
                        // Direct：本程序自己就是管理员，自己的键盘钩子直接生效，不需要 FanHotkey 助手。
                        ToggleKeyFromHotkey(slot);
#else
                        // FanHotkey.exe（提权监听器）在跑时热键归它管——管理员窗口在前台时 GUI 的钩子收不到按键；
                        // 只有它不在的时候，才由 GUI 自己的钩子来触发。
                        if (!HotkeyHelperRunning()) ToggleKeyFromHotkey(slot);
#endif
                    });
                    _hotkeyHooks[slot] = hk;
                }
            }
            catch { }
        }

        /// <summary>提权热键监听器 FanHotkey.exe 是否在运行。</summary>
        private static bool HotkeyHelperRunning()
        {
            try { return System.Diagnostics.Process.GetProcessesByName("FanHotkey").Length > 0; }
            catch { return false; }
        }

        private TextBlock HotkeyTextAt(int slot) => slot == 0 ? TxtHotkey : TxtHotkeyWin;
        private Button HotkeyRecordAt(int slot) => slot == 0 ? BtnHotkeyRecord : BtnHotkeyRecordWin;
        private Button HotkeyClearAt(int slot) => slot == 0 ? BtnHotkeyClear : BtnHotkeyClearWin;

        private void CancelHotkeyCapture()
        {
            if (_recordingSlot >= 0 && _hotkeyHooks != null && _recordingSlot < 2)
            {
                try { _hotkeyHooks[_recordingSlot]?.CancelCapture(); } catch { }
            }
            _recordingSlot = -1;
            _hotkeyTimer?.Stop();
        }

        private void OnHotkeyRecord(object sender, RoutedEventArgs e)
        {
            int slot = 0;
            if (sender is FrameworkElement fe && fe.Tag != null) int.TryParse(fe.Tag.ToString(), out slot);
            if (slot < 0 || slot > 1) return;
            if (_hotkeyHooks == null || _hotkeyHooks[slot] == null || !_hotkeyHooks[slot].Installed)
            {
                TxtHotkeyHint.Text = "键盘钩子没挂上（可能被杀软拦住了），这个功能暂时用不了。";
                return;
            }
            if (_recordingSlot == slot)
            {
                CancelHotkeyCapture();
                UpdateHotkeyUi();
                return;
            }
            if (_recordingSlot >= 0) CancelHotkeyCapture();

            _recordingSlot = slot;
            HotkeyRecordAt(slot).Content = "按组合键…（点这里取消）";
            HotkeyTextAt(slot).Text = "等待按键…";
            TxtHotkeyHint.Text = "现在按住 Ctrl、Alt、Shift 或 Win 中任意一个（可多个）不放，再按一下想用的键。8 秒内没按会自动取消；Fn 键系统收不到，用不了。";
            _hotkeyHooks[slot].BeginCapture();

            // 兜底：一直没按键就把录制关掉，不能一直吃键盘输入
            if (_hotkeyTimer == null)
            {
                _hotkeyTimer = new Microsoft.UI.Xaml.DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
                _hotkeyTimer.Tick += (s2, e2) =>
                {
                    _hotkeyTimer.Stop();
                    if (_recordingSlot < 0) return;
                    CancelHotkeyCapture();
                    UpdateHotkeyUi();
                    TxtHotkeyHint.Text = "没等到有效组合（8 秒）。要按住 Ctrl、Alt、Shift 或 Win 不放，再按另一个键。";
                };
            }
            _hotkeyTimer.Stop();
            _hotkeyTimer.Start();
        }

        private void OnHotkeyClear(object sender, RoutedEventArgs e)
        {
            int slot = 0;
            if (sender is FrameworkElement fe && fe.Tag != null) int.TryParse(fe.Tag.ToString(), out slot);
            if (slot < 0 || slot > 1) return;
            _hkVk[slot] = 0;
            _hkMod[slot] = 0;
            try { _hotkeyHooks?[slot]?.SetKey(0, 0); } catch { }
            if (_recordingSlot == slot) CancelHotkeyCapture();
            UpdateHotkeyUi();
            SaveSettings();
        }

        private void UpdateHotkeyUi()
        {
            if (TxtHotkey == null) return;
            for (int i = 0; i < 2; i++)
            {
                if (_recordingSlot == i) continue;
                var txt = HotkeyTextAt(i);
                var rec = HotkeyRecordAt(i);
                var clr = HotkeyClearAt(i);
                if (txt == null || rec == null || clr == null) continue;
                rec.Content = _hkVk[i] > 0 ? "重新录入" : "录入";
                txt.Text = _hkVk[i] > 0 ? Services.TpHotkey.Name(_hkVk[i], _hkMod[i]) : "未设置";
                clr.IsEnabled = _hkVk[i] > 0;
            }
            if (_recordingSlot < 0)
                TxtHotkeyHint.Text = "怎么设：点这一行右边的「录入」，然后按住 Ctrl、Alt、Shift 或 Win 中任意一个（也可以同时按住几个）不放，再按一下你想用的键。\n例：按住 Ctrl 和 Alt 不放，再按 L，就记作 Ctrl + Alt + L。\n设好后按同一组合键，就能开关这一项。";
        }

        private async void ToggleKeyFromHotkey(int slot)
        {
            if (_keyBusy) return;
            _keyBusy = true;
            try
            {
                ToggleButton which = slot == 0 ? ChkTouchpad : ChkWinKey;
                bool want = !(which.IsChecked == true);
                bool ok = await Task.Run(() => MiWmi.SetKey((byte)(slot == 0 ? 0 : 2), want));
                if (ok)
                {
                    SetChip(which, want ? 1 : 0);
                    SetStatus(HotkeyNames[slot] + (want ? " 已开启" : " 已关闭") + "（快捷键）", false);
                }
                else SetStatus(HotkeyNames[slot] + "没写进去（需要管理员权限）", true);
            }
            catch { }
            finally { _keyBusy = false; }
        }

        private void OnExit(object sender, RoutedEventArgs e) => ExitApp();

        private void ExitApp()
        {
            _exiting = true;
            try { _controlTimer?.Stop(); _sampleTimer?.Stop(); _slowTimer?.Stop(); } catch { }
            try { FanCtrl.Core.StopAndReleaseFans(); } catch { }
            try { FanCtrl.Core.Shutdown(); } catch { }
            try { Ryzen.Shutdown(); } catch { }
            try { if (_hotkeyHooks != null) foreach (var hk in _hotkeyHooks) hk?.Dispose(); } catch { }
            try { _tray?.Dispose(); } catch { }
            Close();
        }

        // =========================================================================================
        //  键盘：整个主界面不接受键盘操作（Tab 不落焦点、空格/回车不触发按钮）
        // =========================================================================================
        private void KillKeyboard()
        {
            try
            {
                RootGrid.AddHandler(UIElement.PreviewKeyDownEvent,
                    new KeyEventHandler(OnRootPreviewKey), true);
                // 根本不让焦点落到可点控件上：没有焦点就不可能有焦点框
                RootGrid.AddHandler(UIElement.GettingFocusEvent,
                    new Windows.Foundation.TypedEventHandler<UIElement, Microsoft.UI.Xaml.Input.GettingFocusEventArgs>(OnRootGettingFocus), true);
                DisableTabStops(RootGrid);
                // 构造函数里部分控件还没进可视树，布局完再扫一遍
                RootGrid.Loaded += (sL, eL) => { try { DisableTabStops(RootGrid); } catch { } };
            }
            catch { }
        }

        private void OnRootPreviewKey(object sender, KeyRoutedEventArgs e)
        {
            // 数据刷新间隔输入框：正在输入时按键让给 TextBox（回车提交、Esc 还原），方向键等照常编辑
            if (IsPollBoxFocused())
            {
                if (e.Key == Windows.System.VirtualKey.Enter) { e.Handled = true; CommitPollBox(); try { if (_presetMode == 2) Curve.Focus(FocusState.Programmatic); } catch { } }
                else if (e.Key == Windows.System.VirtualKey.Escape) { e.Handled = true; CancelPollBox(); }
                return;
            }
            // 曲线编辑器是界面上唯一允许键盘操作的地方：焦点在它身上时方向键放行（由它自己处理并标记 Handled）
            if (IsCurveEditorFocused())
            {
                switch (e.Key)
                {
                    case Windows.System.VirtualKey.Left:
                    case Windows.System.VirtualKey.Right:
                    case Windows.System.VirtualKey.Up:
                    case Windows.System.VirtualKey.Down:
                        return;
                }
            }
            // 自定义档：不用先点一下曲线，方向键直接调当前曲线（焦点不在编辑器时由这里直通）
            if (_presetMode == 2)
            {
                var ed = (Curve2 != null && Curve2.Visibility == Visibility.Visible) ? Curve2 : Curve;
                if (ed != null && ed.HandleKey(e.Key)) { e.Handled = true; return; }
            }
            switch (e.Key)
            {
                case Windows.System.VirtualKey.Space:
                case Windows.System.VirtualKey.Enter:
                case Windows.System.VirtualKey.Up:
                case Windows.System.VirtualKey.Down:
                case Windows.System.VirtualKey.Left:
                case Windows.System.VirtualKey.Right:
                case Windows.System.VirtualKey.Home:
                case Windows.System.VirtualKey.End:
                case Windows.System.VirtualKey.PageUp:
                case Windows.System.VirtualKey.PageDown:
                    e.Handled = true;
                    break;
            }
        }

        private void OnRootGettingFocus(UIElement sender, Microsoft.UI.Xaml.Input.GettingFocusEventArgs e)
        {
            try
            {
                // 曲线编辑器要收键盘方向键，是唯一例外；其它 Control 仍然不收焦点（没有焦点就没有焦点框）
                if (e.NewFocusedElement is Microsoft.UI.Xaml.Controls.Control c && !(c is FanUi.Controls.CurveEditor) && !ReferenceEquals(c, BoxSetPoll))
                    e.Cancel = true;   // 任何 Control 都不收焦点：没有焦点就没有焦点框
            }
            catch { }
        }

        private bool IsCurveEditorFocused()
        {
            try
            {
                var f = Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(RootGrid.XamlRoot);
                return f is FanUi.Controls.CurveEditor;
            }
            catch { return false; }
        }

        private static void DisableTabStops(DependencyObject root)
        {
            if (root == null) return;
            int n;
            try { n = VisualTreeHelper.GetChildrenCount(root); } catch { return; }
            for (int i = 0; i < n; i++)
            {
                var c = VisualTreeHelper.GetChild(root, i);
                if (c is ButtonBase bb)
                {
                    bb.IsTabStop = false;
                    bb.UseSystemFocusVisuals = false;      // 去掉点击后那圈白色焦点框
                    bb.FocusVisualPrimaryThickness = new Thickness(0);
                    bb.FocusVisualSecondaryThickness = new Thickness(0);
                    bb.FocusVisualMargin = new Thickness(0);
                    bb.FocusVisualPrimaryBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0));
                    bb.FocusVisualSecondaryBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0));
                    bb.AllowFocusOnInteraction = false;    // 鼠标点击也不给它焦点
                }
                else if (c is ToggleSwitch ts)
                {
                    ts.IsTabStop = false;
                    ts.UseSystemFocusVisuals = false;
                }
                else if (c is FlatSlider fs)
                {
                    fs.IsTabStop = false;
                }
                else if (c is ScrollViewer sv)
                {
                    sv.IsTabStop = false;
                }
                DisableTabStops(c);
            }
        }

        // =========================================================================================
        //  托盘
        // =========================================================================================

        //  按钮悬停/按下：自己接管（模板里不放状态机，避免选中态被默认灰覆盖）
        private sealed class BtnPaint
        {
            public Windows.UI.Color Base, Hover, Press;
            public bool Down, Over;
            public SolidColorBrush Brush;
        }

        // ---- 背景色过渡：同一个 SolidColorBrush 上插值，避免换 Brush 导致闪 ----------------
        private sealed class FadeEntry
        {
            public SolidColorBrush Brush;
            public Windows.UI.Color From, To;
            public long Start;
            public int Ms;
        }

        private readonly System.Collections.Generic.List<FadeEntry> _fades
            = new System.Collections.Generic.List<FadeEntry>();
        private Microsoft.UI.Xaml.DispatcherTimer _fadeTimer;

        /// <summary>颜色是否等价：alpha 为 0 时 RGB 无意义（视觉上都是全透明）。</summary>
        private static bool SameColor(Windows.UI.Color a, Windows.UI.Color b)
        {
            if (a.A == 0 && b.A == 0) return true;
            return a.A == b.A && a.R == b.R && a.G == b.G && a.B == b.B;
        }

        private void FadeTo(SolidColorBrush br, Windows.UI.Color to, int ms = 150)
        {
            if (br == null) return;
            if (SameColor(br.Color, to)) return;

            // 透明色插值必须带上对方 RGB，否则中途会经过“半透明灰黑”闪一下
            var from = br.Color;
            var dst = to;
            if (from.A == 0) from = Windows.UI.Color.FromArgb(0, dst.R, dst.G, dst.B);
            if (dst.A == 0) dst = Windows.UI.Color.FromArgb(0, from.R, from.G, from.B);

            for (int i = _fades.Count - 1; i >= 0; i--)
                if (ReferenceEquals(_fades[i].Brush, br)) _fades.RemoveAt(i);

            _fades.Add(new FadeEntry
            {
                Brush = br, From = from, To = dst,
                Start = Environment.TickCount64, Ms = ms
            });

            if (_fadeTimer == null)
            {
                _fadeTimer = new Microsoft.UI.Xaml.DispatcherTimer
                {
                    Interval = TimeSpan.FromMilliseconds(15)
                };
                _fadeTimer.Tick += OnFadeTick;
            }
            if (!_fadeTimer.IsEnabled) _fadeTimer.Start();
        }

        private void OnFadeTick(object s, object e)
        {
            long now = Environment.TickCount64;
            for (int i = _fades.Count - 1; i >= 0; i--)
            {
                var f = _fades[i];
                double t = f.Ms <= 0 ? 1.0 : Math.Min(1.0, (now - f.Start) / (double)f.Ms);
                double k = 1.0 - Math.Pow(1.0 - t, 3.0);
                f.Brush.Color = Windows.UI.Color.FromArgb(
                    (byte)Math.Round(f.From.A + (f.To.A - f.From.A) * k),
                    (byte)Math.Round(f.From.R + (f.To.R - f.From.R) * k),
                    (byte)Math.Round(f.From.G + (f.To.G - f.From.G) * k),
                    (byte)Math.Round(f.From.B + (f.To.B - f.From.B) * k));
                if (t >= 1.0) _fades.RemoveAt(i);
            }
            if (_fades.Count == 0 && _fadeTimer != null) _fadeTimer.Stop();
        }

        private readonly System.Collections.Generic.Dictionary<Button, BtnPaint> _paint
            = new System.Collections.Generic.Dictionary<Button, BtnPaint>();

        private static readonly Windows.UI.Color _cOutline = Windows.UI.Color.FromArgb(0, 0, 0, 0);
        // 描边按钮的悬停/按下：深色下点亮一档，浅色下压暗一档，跟随主题
        private Windows.UI.Color HovOutline => _dark
            ? Windows.UI.Color.FromArgb(255, 0x2E, 0x2E, 0x37)
            : Windows.UI.Color.FromArgb(255, 0xE2, 0xE2, 0xE9);
        private Windows.UI.Color PrsOutline => _dark
            ? Windows.UI.Color.FromArgb(255, 0x3A, 0x3A, 0x45)
            : Windows.UI.Color.FromArgb(255, 0xD0, 0xD0, 0xDA);
        // 强调色也要跟题色：浅色下用深一点的 #D9143F，否则实心按钮比 chip 亮一截
        private Windows.UI.Color _cAccent => ResColor("AccentMain", _dark
            ? Windows.UI.Color.FromArgb(255, 0xFF, 0x2D, 0x3D)
            : Windows.UI.Color.FromArgb(255, 0xD9, 0x1F, 0x33));
        // 默认强调色下的悬停/按下必须和上一版完全一致（悬停提亮、按下压暗）。
        private Windows.UI.Color _hovAccent => _accentHex == null
            ? (_dark ? Windows.UI.Color.FromArgb(255, 0xFF, 0x55, 0x63) : Windows.UI.Color.FromArgb(255, 0xE8, 0x3A, 0x4C))
            : Blend(_cAccent, Windows.UI.Color.FromArgb(255, 255, 255, 255), _dark ? 0.86 : 0.94);
        private Windows.UI.Color _prsAccent => _accentHex == null
            ? (_dark ? Windows.UI.Color.FromArgb(255, 0xD8, 0x20, 0x2F) : Windows.UI.Color.FromArgb(255, 0xB8, 0x18, 0x2A))
            : Blend(_cAccent, Windows.UI.Color.FromArgb(255, 0, 0, 0), 0.82);
        // 选中态用「深色底 + 亮字/亮边」，不做整块实心高亮：默认配色沿用上一版的三个底色；
        // 只有选了其它强调色时才按同样的淡色比例从强调色混出来。
        private Windows.UI.Color _cAccentTint => _accentHex == null
            ? (_dark ? Windows.UI.Color.FromArgb(255, 0x33, 0x13, 0x18) : Windows.UI.Color.FromArgb(255, 0xFD, 0xE3, 0xE6))
            : AccentTint(_dark ? 0.128 : 0.125);
        private Windows.UI.Color _hovAccentTint => _accentHex == null
            ? (_dark ? Windows.UI.Color.FromArgb(255, 0x43, 0x1B, 0x22) : Windows.UI.Color.FromArgb(255, 0xF8, 0xD0, 0xD6))
            : AccentTint(_dark ? 0.197 : 0.21);
        private Windows.UI.Color _prsAccentTint => _accentHex == null
            ? (_dark ? Windows.UI.Color.FromArgb(255, 0x28, 0x10, 0x14) : Windows.UI.Color.FromArgb(255, 0xEF, 0xBD, 0xC5))
            : AccentTint(_dark ? 0.081 : 0.28);
        // 选中按钮上的字仍用强调色本身（不再改成黑/白实心字）。
        private Windows.UI.Color _accentTintText => _cAccent;

        private Windows.UI.Color AccentTint(double accentAmount)
        {
            var surface = _dark
                ? ResColor("CardBg", Windows.UI.Color.FromArgb(255, 0x15, 0x15, 0x1A))
                : Windows.UI.Color.FromArgb(255, 255, 255, 255);
            return Blend(_cAccent, surface, accentAmount);
        }

        private static Windows.UI.Color BestTextOn(params Windows.UI.Color[] backgrounds)
        {
            var black = Windows.UI.Color.FromArgb(255, 0, 0, 0);
            var white = Windows.UI.Color.FromArgb(255, 255, 255, 255);
            double blackMin = double.MaxValue, whiteMin = double.MaxValue;
            foreach (var background in backgrounds)
            {
                blackMin = Math.Min(blackMin, ContrastRatio(black, background));
                whiteMin = Math.Min(whiteMin, ContrastRatio(white, background));
            }
            return blackMin >= whiteMin ? black : white;
        }

        private static double ContrastRatio(Windows.UI.Color a, Windows.UI.Color b)
        {
            double la = RelativeLuminance(a), lb = RelativeLuminance(b);
            return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
        }

        private static double RelativeLuminance(Windows.UI.Color color)
        {
            static double Linear(double value)
                => value <= 0.04045 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);
            return 0.2126 * Linear(color.R / 255.0)
                 + 0.7152 * Linear(color.G / 255.0)
                 + 0.0722 * Linear(color.B / 255.0);
        }

        private static Windows.UI.Color Blend(Windows.UI.Color foreground, Windows.UI.Color background, double foregroundAmount)
        {
            foregroundAmount = Math.Max(0, Math.Min(1, foregroundAmount));
            double backAmount = 1.0 - foregroundAmount;
            return Windows.UI.Color.FromArgb(255,
                (byte)Math.Round(foreground.R * foregroundAmount + background.R * backAmount),
                (byte)Math.Round(foreground.G * foregroundAmount + background.G * backAmount),
                (byte)Math.Round(foreground.B * foregroundAmount + background.B * backAmount));
        }

        // 功耗域 = 与主强调色同一套红（Operating Mode / 功耗上限 / 整机开关都用它）
        private Windows.UI.Color _cVioletA => _cAccent;
        private Windows.UI.Color _cVioletTint => _cAccentTint;
        private Windows.UI.Color _hovVioletTint => _hovAccentTint;
        private Windows.UI.Color _prsVioletTint => _prsAccentTint;
        private Windows.UI.Color _hovVioletA => _hovAccent;
        private Windows.UI.Color _prsVioletA => _prsAccent;
        // 内存域：和全界面同一套强调色
        private Windows.UI.Color _cGreen => _cAccent;
        private Windows.UI.Color _hovGreen => _hovAccent;
        private Windows.UI.Color _prsGreen => _prsAccent;
        private static readonly Windows.UI.Color _cViolet = Windows.UI.Color.FromArgb(255, 0xA7, 0x8B, 0xFA);
        private static readonly Windows.UI.Color _hovViolet = Windows.UI.Color.FromArgb(255, 0x96, 0x7A, 0xE8);
        private static readonly Windows.UI.Color _prsViolet = Windows.UI.Color.FromArgb(255, 0x7E, 0x63, 0xD2);
        private static readonly Windows.UI.Color _cWarn = Windows.UI.Color.FromArgb(255, 0xF5, 0xA5, 0x24);
        private static readonly Windows.UI.Color _hovWarn = Windows.UI.Color.FromArgb(255, 0xD9, 0x8F, 0x1A);
        private static readonly Windows.UI.Color _prsWarn = Windows.UI.Color.FromArgb(255, 0xBC, 0x7A, 0x12);

        private void PaintButton(Button b, Windows.UI.Color baseC, Windows.UI.Color hover, Windows.UI.Color press)
        {
            if (b == null) return;
            if (!_paint.ContainsKey(b))
            {
                b.PointerEntered += (s, e) => Repaint(b, true, null);
                b.PointerExited += (s, e) => Repaint(b, false, null);
                b.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((s, e) => Repaint(b, true, true)), true);
                b.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((s, e) =>
                {
                    bool inside = InsideElement(b, e.GetCurrentPoint(RootGrid).Position, RootGrid, 4);
                    Repaint(b, inside, false);
                }), true);
                // 捕获丢失时指针位置不可靠：只清「按下」，悬停交给 PointerExited / SweepHover 判定
                b.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler((s, e) => Repaint(b, null, false)), true);
            }
            var p = new BtnPaint { Base = baseC, Hover = hover, Press = press };
            if (_paint.TryGetValue(b, out var old))
            {
                p.Down = old.Down;
                p.Over = old.Over;
                p.Brush = old.Brush;
            }
            if (p.Brush == null)
                p.Brush = new SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0));
            // Button 样式换主题时可能换掉 Background，这里确认一次引用。
            if (!ReferenceEquals(b.Background, p.Brush))
                b.Background = p.Brush;
            _paint[b] = p;
            // 主题切换时取消该按钮旧主题的淡入动画，否则旧颜色会在后续帧里覆盖新色。
            for (int i = _fades.Count - 1; i >= 0; i--)
                if (ReferenceEquals(_fades[i].Brush, p.Brush)) _fades.RemoveAt(i);
            // 主题色切换后必须在本帧同步重绘，不能等待指针下一次移动或淡入计时器。
            p.Brush.Color = p.Over ? (p.Down ? p.Press : p.Hover) : p.Base;
        }

        private bool _sweeping;
        private Microsoft.UI.Xaml.DispatcherTimer _hoverTimer;
        private Windows.Foundation.Point _lastPtr = new Windows.Foundation.Point(-99999, -99999);
        private long _lastSweepMs;

        /// <summary>按「状态」把每个按钮重新对齐到该有的样子（和下面四个 chip 同一套思路）：
        /// 状态记在字典里，颜色只由状态推导，150ms 兜底重算一次。
        /// 这样任何一次动画被别的操作打断，最多 150ms 就会自愈，不会停在「放大了但没颜色」。</summary>
        private void ReassertPaints()
        {
            if (_reasserting) return;
            _reasserting = true;
            try
            {
                var keys = new System.Collections.Generic.List<Button>(_paint.Keys);
                foreach (var b in keys)
                {
                    if (!_paint.TryGetValue(b, out var p)) continue;
                    var target = p.Down ? p.Press : (p.Over ? p.Hover : p.Base);
                    if (!SameColor(p.Brush.Color, target)) p.Brush.Color = target;
                }
                foreach (var t in _chips) ApplyChipPaint(t);
            }
            catch { }
            finally { _reasserting = false; }
        }

        private bool _reasserting;

        /// <summary>点是否真的落在元素边界内（用实际布局框，不受 1.03 缩放影响）。</summary>
        private static bool InsideElement(FrameworkElement fe, Windows.Foundation.Point rootPt, FrameworkElement root, double pad)
        {
            try
            {
                if (fe == null || fe.ActualWidth <= 0 || fe.ActualHeight <= 0) return false;
                // TransformToVisual(fe) 直接给出「root 坐标 → fe 坐标」。
                var p = root.TransformToVisual(fe).TransformPoint(rootPt);
                return p.X >= -pad && p.Y >= -pad && p.X <= fe.ActualWidth + pad && p.Y <= fe.ActualHeight + pad;
            }
            catch { return false; }   // 取不到坐标（布局还没就绪/已脱离视觉树）不能算悬停
        }

        /// <summary>鼠标移动时纠正所有「以为自己在悬停」的控件：指针实际不在框里就撤掉，
        /// 防止 Exited 丢失 / 缩放导致边界抖动后留下灰块。</summary>
        private bool AnyButtonOver()
        {
            foreach (var kv in _paint) if (kv.Value.Over) return true;
            foreach (var t in _chips) if (_chipOver.TryGetValue(t, out bool ov) && ov) return true;
            for (int i = 0; i < _sliders.Count; i++) if (_sliders[i].IsHovered) return true;
            return false;
        }

        private readonly System.Collections.Generic.List<Controls.FlatSlider> _sliders
            = new System.Collections.Generic.List<Controls.FlatSlider>();

        /// <summary>几何扫描：这批控件的悬停全部由指针坐标算，不依赖各自的 PointerEntered。</summary>
        private readonly System.Collections.Generic.Dictionary<FrameworkElement, Windows.Foundation.Rect> _rectCache
            = new System.Collections.Generic.Dictionary<FrameworkElement, Windows.Foundation.Rect>();
        private bool _rectDirty = true;

        /// <summary>控件在 RootGrid 坐标系里的矩形（缓存，布局变了才重算）。</summary>
        private Windows.Foundation.Rect? RectOf(FrameworkElement fe)
        {
            try
            {
                // 整个界面外面套了 RootScale（等比缩放）。只变换原点再配上未缩放的 ActualWidth/Height，
                // 得到的框会比实际窄一截（缩放比 1.046 时 300 DIP 的滑块短 13 px，正好是拇指那一格，
                // 于是「指针停在圆上没有反馈，往左挪一点才有」）。两个角都变换，宽高才是 RootGrid 坐标。
                var t = fe.TransformToVisual(RootGrid);
                var a = t.TransformPoint(new Windows.Foundation.Point(0, 0));
                var b = t.TransformPoint(new Windows.Foundation.Point(fe.ActualWidth, fe.ActualHeight));
                return new Windows.Foundation.Rect(
                    Math.Min(a.X, b.X), Math.Min(a.Y, b.Y),
                    Math.Abs(b.X - a.X), Math.Abs(b.Y - a.Y));
            }
            catch { return null; }
        }

        private bool HitIn(FrameworkElement fe, Windows.Foundation.Point pt, double pad)
        {
            if (!_rectCache.TryGetValue(fe, out var r))
            {
                var got = RectOf(fe);
                if (got == null) return false;
                r = got.Value;
                _rectCache[fe] = r;
            }
            return pt.X >= r.X - pad && pt.Y >= r.Y - pad
                && pt.X <= r.X + r.Width + pad && pt.Y <= r.Y + r.Height + pad;
        }

        private void SweepHover(Windows.Foundation.Point rootPt)
        {
            if (_sweeping) return;
            _sweeping = true;
            if (_rectDirty) { _rectCache.Clear(); _rectDirty = false; }
            try
            {
                var fixes = new System.Collections.Generic.List<Button>();
                foreach (var kv in _paint)
                {
                    bool inside = HitIn(kv.Key, rootPt, 4);
                    if (kv.Value.Over != inside) fixes.Add(kv.Key);
                }
                foreach (var b in fixes) Repaint(b, HitIn(b, rootPt, 4), null);

                var chipFix = new System.Collections.Generic.List<ToggleButton>();
                foreach (var t in _chips)
                    if (_chipOver.TryGetValue(t, out bool ov) && ov && !HitIn(t, rootPt, 4)) chipFix.Add(t);
                foreach (var t in chipFix) { _chipOver[t] = false; _chipDown[t] = false; ApplyChipPaint(t); }

                // 滑块的悬停只认拇指这个圆（不是整条轨道 / 整个控件框）
                for (int i = 0; i < _sliders.Count; i++)
                    _sliders[i].SetHover(_sliders[i].HitThumb(RootGrid, rootPt));
            }
            catch { }
            finally { _sweeping = false; }
        }

        /// <summary>视觉树里所有还漏掉的按钮都套上默认悬停反馈，保证「每个按钮都能触发」。</summary>
        private void EnsureAllButtonsPainted(DependencyObject root)
        {
            try
            {
                if (root == null) return;
                int n = VisualTreeHelper.GetChildrenCount(root);
                for (int i = 0; i < n; i++)
                {
                    var child = VisualTreeHelper.GetChild(root, i);
                    if (child is Button b && !_paint.ContainsKey(b))
                        PaintButton(b, _cOutline, HovOutline, PrsOutline);
                    EnsureAllButtonsPainted(child);
                }
            }
            catch { }
        }

        private void Repaint(Button b, bool? over, bool? down)
        {
            if (!_paint.TryGetValue(b, out var p)) return;
            if (over.HasValue) p.Over = over.Value;
            if (down.HasValue) p.Down = down.Value;
            if (!p.Over) p.Down = false;
            if (p.Brush == null)
                p.Brush = new SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0));
            // Button 样式换主题时可能换掉 Background，这里确认一次引用。
            if (!ReferenceEquals(b.Background, p.Brush))
                b.Background = p.Brush;
            // 直接上色，不做 110ms 渐变色：渐变的每一帧都会让按钮失效，
            // 而整窗套着等比缩放的 RenderTransform，一次失效就要重画整窗（最大化时肉眼可见卡顿）。
            p.Brush.Color = p.Down ? p.Press : (p.Over ? p.Hover : p.Base);

            // 缩放：按下 0.94 / 悬停 1.03 / 常态 1.0
            if (p.Down) Motion.PressScale(b, true);
            else if (p.Over) Motion.HoverScale(b, true);
            else Motion.HoverScale(b, false);
        }

        // ---- 内存四个 chip：完全由代码上色，避免退回系统默认外观 ----
        private readonly HashSet<ToggleButton> _chips = new HashSet<ToggleButton>();
        private readonly Dictionary<ToggleButton, bool> _chipOver = new Dictionary<ToggleButton, bool>();
        private readonly Dictionary<ToggleButton, bool> _chipDown = new Dictionary<ToggleButton, bool>();

        private void ApplyChips()
        {
            PaintChip(ChkStandby); PaintChip(ChkWs); PaintChip(ChkCache); PaintChip(ChkModified);
        }

        private void PaintChip(ToggleButton t)
        {
            if (t == null) return;
            if (!_chips.Contains(t))
            {
                _chips.Add(t);
                t.Checked += (s, e) => ApplyChipPaint(t);
                t.Unchecked += (s, e) => ApplyChipPaint(t);
                t.PointerEntered += (s, e) => { _chipOver[t] = true; ApplyChipPaint(t); };
                t.PointerExited += (s, e) => { _chipOver[t] = false; _chipDown[t] = false; ApplyChipPaint(t); };
                t.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((s, e) => { _chipDown[t] = true; ApplyChipPaint(t); }), true);
                t.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((s, e) => { _chipDown[t] = false; ApplyChipPaint(t); }), true);
                t.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler((s, e) => { _chipDown[t] = false; ApplyChipPaint(t); }), true);
            }
            ApplyChipPaint(t);
        }

        private static Windows.UI.Color ResColor(string key, Windows.UI.Color fallback)
        {
            try
            {
                if (Application.Current.Resources.TryGetValue(key, out object o) && o is SolidColorBrush b)
                    return b.Color;
            }
            catch { }
            return fallback;
        }

        private readonly Dictionary<ToggleButton, SolidColorBrush> _chipFgBrush
            = new Dictionary<ToggleButton, SolidColorBrush>();
        private readonly Dictionary<ToggleButton, SolidColorBrush> _chipBdBrush
            = new Dictionary<ToggleButton, SolidColorBrush>();
        private readonly Dictionary<ToggleButton, SolidColorBrush> _chipBrush
            = new Dictionary<ToggleButton, SolidColorBrush>();

        private void ApplyChipPaint(ToggleButton t)
        {
            try
            {
                bool on = t.IsChecked == true;
                bool over = _chipOver.TryGetValue(t, out bool o) && o;
                bool down = _chipDown.TryGetValue(t, out bool d) && d;

                // 整块统一强调色；选中态悬停/按下不再变色（只保留缩放反馈）
                var accent = _cAccent;
                var tint = _cAccentTint;
                var tintHov = _hovAccentTint;
                var tintPrs = _prsAccentTint;
                var dim = ResColor("TextDim", Windows.UI.Color.FromArgb(255, 0x9A, 0xA8, 0xB8));
                var border = ResColor("CardBorder", Windows.UI.Color.FromArgb(255, 0x26, 0x2B, 0x36));

                // 底色：与其它按钮完全同一套反馈（透明/淡色 → 悬停亮一档 → 按下再深一档），只差色域
                var bgc = on
                    ? (down ? tintPrs : (over ? tintHov : tint))
                    : (down ? PrsOutline : (over ? HovOutline : Windows.UI.Color.FromArgb(0, 0, 0, 0)));

                if (!_chipBrush.TryGetValue(t, out var br) || br == null)
                {
                    br = new SolidColorBrush(Windows.UI.Color.FromArgb(0, bgc.R, bgc.G, bgc.B));
                    _chipBrush[t] = br;
                    t.Background = br;
                }
                FadeTo(br, bgc, down ? 110 : 150);

                // 文字/描边画刷缓存，避免每次重绘都 new 画刷。
                if (!_chipFgBrush.TryGetValue(t, out var fgBr) || fgBr == null)
                {
                    fgBr = new SolidColorBrush(dim);
                    _chipFgBrush[t] = fgBr;
                    t.Foreground = fgBr;
                }
                if (!_chipBdBrush.TryGetValue(t, out var bdBr) || bdBr == null)
                {
                    bdBr = new SolidColorBrush(border);
                    _chipBdBrush[t] = bdBr;
                    t.BorderBrush = bdBr;
                }
            var wantFg = on || over ? accent : dim;
            var wantBd = on || over ? accent : border;
            if (!SameColor(fgBr.Color, wantFg)) fgBr.Color = wantFg;
            if (!SameColor(bdBr.Color, wantBd)) bdBr.Color = wantBd;

            // 切换强调色时直接落到当前目标色，取消同一画刷上尚未完成的 hover fade。
            for (int i = _fades.Count - 1; i >= 0; i--)
                if (ReferenceEquals(_fades[i].Brush, br)) _fades.RemoveAt(i);
            br.Color = bgc;

                // 和其它按钮一样：悬停 1.03、按下 0.94
                if (down) Motion.PressScale(t, true);
                else if (over) Motion.HoverScale(t, true);
                else Motion.HoverScale(t, false);
            }
            catch { }
        }

        private void OnMemThresholdChanged(object sender, EventArgs e)
        {
            int v = (int)Math.Round(NumMemThreshold.Value);
            _memThreshold = v;
            if (TxtMemThreshold != null) TxtMemThreshold.Text = v + "% 时自动清理";
            if (_uiReady) SaveSettings();
        }

        private void OnAutoCleanToggled(object sender, RoutedEventArgs e)
        {
            if (!_uiReady) return;
            _memAuto = SwAutoClean.IsOn;
            SaveSettings();
        }

        private void ApplySliderColors(Controls.FlatSlider s, Windows.UI.Color c)
        {
            if (s == null) return;
            try { s.Accent = c; s.RefreshTheme(); }
            catch { }
        }

        private void ApplySliderAccent()
        {
            ApplySliderColors(NumSlowW, _cVioletA);
            ApplySliderColors(NumFastW, _cVioletA);
            ApplySliderColors(NumTctlW, _cVioletA);
            ApplySliderColors(NumMemThreshold, _cGreen);
            try
            {
                TxtSlowW.Foreground = new SolidColorBrush(_cVioletA);
                TxtFastW.Foreground = new SolidColorBrush(_cVioletA);
                TxtTctl.Foreground = new SolidColorBrush(_cVioletA);
            }
            catch { }
        }

        // 「项目链接」「更新链接」：用系统默认浏览器打开
        private void OnOpenRepoLink(object sender, RoutedEventArgs e)
            => OpenUrl("https://github.com/YFdfs/redmi-g-pro-2022-fancontroller");

        private void OnOpenReleaseLink(object sender, RoutedEventArgs e)
            => OpenUrl("https://github.com/YFdfs/redmi-g-pro-2022-fancontroller/releases/latest");

        private static void OpenUrl(string url)
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                Program.Error("打不开浏览器：\r\n\r\n" + ex.Message + "\r\n\r\n地址：" + url);
            }
        }

        private void ApplyButtonHovers()
        {
            foreach (var b in new Button[] { BtnQuiet, BtnPerf, BtnCustom, BtnReloadCfg, BtnExit, BtnSvcInstall, BtnSvcUninstall,
                BtnBarStartPick, BtnBarEndPick, BtnBarReset, BtnNavDiagnostics, BtnAppearance,
                BtnPwrQuiet, BtnPwrBal, BtnPwrPerf, BtnThemeToggle, BtnHotkeyRecord, BtnHotkeyClear,
                BtnDiag, BtnDiagCopy, BtnEcCal, BtnDiagClear, BtnRepoLink, BtnReleaseLink, BtnEvents,
                BtnFan1, BtnFan2, BtnPollMinus, BtnPollPlus, BtnCurveImport, BtnCurveExport,
                BtnAccentRose, BtnAccentOrange, BtnAccentGold, BtnAccentGreen, BtnAccentCyan, BtnAccentBlue, BtnAccentPurple,
                BtnAccentPick, BtnAccentReset })
                PaintButton(b, _cOutline, HovOutline, PrsOutline);

            // 「立即清理内存」固定用选中档的配色：浅红底 + 红字 + 红边（与风扇模式的选中按钮一致）
            PaintButton(BtnMemClean, _cAccentTint, _hovAccentTint, _prsAccentTint);
            BtnMemClean.Foreground = new SolidColorBrush(_accentTintText);
            BtnMemClean.BorderBrush = (Brush)Application.Current.Resources["AccentMain"];

            // 左侧导航：选中的一项只放大不变色（见 ApplyNavHover）
            ApplyNavHover();
            PaintButton(BtnCurveHead, _cOutline, HovOutline, PrsOutline);
            PaintButton(BtnMemMore, _cOutline, HovOutline, PrsOutline);
            PaintButton(BtnPowerMore, _cOutline, HovOutline, PrsOutline);

            PaintButton(BtnPwrCustom, _cOutline, _hovVioletTint, _prsVioletTint);
            BtnPwrCustom.Foreground = new SolidColorBrush(_cVioletA);
            BtnPwrCustom.BorderBrush = new SolidColorBrush(_cVioletA);
            PaintButton(BtnTctlApply, _cOutline, _hovVioletTint, _prsVioletTint);
            BtnTctlApply.Foreground = new SolidColorBrush(_cVioletA);
            BtnTctlApply.BorderBrush = new SolidColorBrush(_cVioletA);
            ApplySliderAccent();
            ApplyApplyHover();
            ApplyChips();
        }

        // 递归给整棵界面树上的每一个按钮接上按压缩放，避免漏掉后来新增的按钮
        private readonly HashSet<ButtonBase> _pressHooked = new HashSet<ButtonBase>();

        // 自检：用一个看不见的按钮跑一次 PressScale，60ms 后读视觉层的 Scale，
        // 判断「动画没启动」还是「启动了但看不出来」。

        private void HookPressAll(DependencyObject root)
        {
            try
            {
                if (root == null) return;
                int n = VisualTreeHelper.GetChildrenCount(root);
                for (int i = 0; i < n; i++)
                {
                    var child = VisualTreeHelper.GetChild(root, i);
                    if (child is ButtonBase bb && _pressHooked.Add(bb))
                    {
                        bb.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((s2, e2) => Motion.PressScale(bb, true)), true);
                        bb.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((s2, e2) => Motion.PressScale(bb, false)), true);
                        bb.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler((s2, e2) => Motion.PressScale(bb, false)), true);
                        bb.PointerExited += (s2, e2) => Motion.PressScale(bb, false);
                    }
                    HookPressAll(child);
                }
            }
            catch { }
        }

        // 四个内存选项是 ToggleButton，不走 PaintButton，单独接按压缩放
        private void HookChipPress()
        {
            foreach (var tb in new ToggleButton[] { ChkStandby, ChkWs, ChkCache, ChkModified })
            {
                if (tb == null) continue;
                tb.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((s, e) => Motion.PressScale(tb, true)), true);
                tb.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((s, e) => Motion.PressScale(tb, false)), true);
                tb.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler((s, e) => Motion.PressScale(tb, false)), true);
                tb.PointerExited += (s, e) => Motion.PressScale(tb, false);
            }
        }

        private void ApplyApplyHover()
        {
            if (_presetMode != 2)
            {
                // 安静/性能档：风扇交还 EC，没什么可应用的 —— 画成禁用态，别让人以为坏了
                Windows.UI.Color dis = ResColor("TrackBg", Windows.UI.Color.FromArgb(255, 0x23, 0x28, 0x33));
                BtnApply.Foreground = (Brush)Application.Current.Resources["TextDim"];
                PaintButton(BtnApply, dis, dis, dis);
                return;
            }
            if (_curveDirty)
            {
                // 有未应用的改动：用强调色淡底 + 强调色字，和主题同一套配色
                BtnApply.Foreground = new SolidColorBrush(_accentTintText);
                PaintButton(BtnApply, _cAccentTint, _hovAccentTint, _prsAccentTint);
            }
            else
            {
                BtnApply.Foreground = (Brush)Application.Current.Resources["OnAccent"];
                PaintButton(BtnApply, _cAccent, _hovAccent, _prsAccent);
            }
        }

        private readonly bool _startHidden;

        /// <summary>是否以 --tray 启动（此时窗口不激活、不显示）。</summary>
        public bool StartHidden => _startHidden;

        private static bool HasTrayArg()
        {
            try
            {
                foreach (var a in Environment.GetCommandLineArgs())
                    if (string.Equals(a, "--tray", StringComparison.OrdinalIgnoreCase)) return true;
            }
            catch { }
            return false;
        }

        private IntPtr _trayHwnd;

        private void HookTray()
        {
            var hwnd = WindowNative.GetWindowHandle(this);
            _trayHwnd = hwnd;
            _tray = new TrayIcon();
            _tray.Create(hwnd, "REDMI G PRO 2022 FanController",
                         Path.Combine(AppContext.BaseDirectory, "app.ico"));

            _tray.DoubleClick += () => DispatcherQueue.TryEnqueue(() =>
            {
                var appWindow = AppWindow.GetFromWindowId(Win32Interop.GetWindowIdFromWindow(hwnd));
                if (appWindow.IsVisible) HideToTray(); else ShowFromTray();
            });

            _tray.RightClick += () => DispatcherQueue.TryEnqueue(ShowTrayMenu);
        }

        private void ShowTrayMenu()
        {
            try
            {
                // TrackPopupMenu 要求 owner 窗口属于调用线程，所以必须在界面线程上弹。
                // 它自带的模态循环仍会派发消息，定时器不会被卡死。
                int cmd = TrayMenu.Show(_trayHwnd, _presetMode, _perfMode, MemoryHint());
                if (cmd != 0) HandleTrayCommand(cmd);
            }
            catch { }
        }

        /// <summary>
        /// 托盘菜单里「清理内存」下面那行灰字。菜单每次弹出都现算，所以在托盘里待再久也是实时值。
        /// 统计口径和主界面内存条一致，两边数字对得上。
        /// </summary>
        private static string MemoryHint()
        {
            try
            {
                ulong total = FanCtrl.MemClean.GetTotalBytes();
                ulong used = FanCtrl.MemClean.GetUsedBytes();
                int pct = FanCtrl.MemClean.GetUsagePercent();
                if (total == 0 || used > total) return null;

                ulong free = total - used;
                // 压缩写法：21.3 GB -> 21.3G，省掉两位宽度
                string amount = FanCtrl.MemClean.FormatBytes(free).Replace(" ", "")
                                .Replace("GB", "G").Replace("MB", "M").Replace("KB", "K");
                return "剩余 " + amount + " · " + pct + "%";
            }
            catch { return null; }
        }

        private void HandleTrayCommand(int cmd)
        {
            try
            {
                if (cmd == 1) { ShowFromTray(); return; }
                if (cmd == 2) { DoClean(silent: true, notifyTray: true); return; }
                if (cmd == 99) { ExitApp(); return; }
                if (cmd >= 10 && cmd <= 12) ApplyFanPreset(cmd - 10);
                if (cmd >= 20 && cmd <= 23) ApplyPerfModeFromTray(cmd - 20);
            }
            catch { }
        }

        public void BringToFront()
        {
            ShowFromTray();
            try { Activate(); } catch { }
        }

        private void ShowFromTray()
        {
            try
            {
                _allowShow = true;
                _uiVisible = true;
                // 每次从托盘显示，都重新给 60 秒缓冲：绝不在「刚打开界面」这一下自动清内存
                _memArmAt = DateTime.Now.AddSeconds(60);
                _memOverStreak = 0;
                var aw = AppWindow;
                aw.Show();
                Activate();
                try { if (_hoverTimer != null && !_hoverTimer.IsEnabled) _hoverTimer.Start(); } catch { }
                // 托盘期间跳过了显示寄存器轮询和界面刷新，显示出来时立刻补一次，
                // 否则转速/功耗要等下一个采样周期才更新，看起来像"卡住了"。
                try
                {
                    // 服务卸载后 _coreOk=false：别再调管道（会阻塞界面线程）
                    if (_coreOk) { FanCtrl.Core.PollDisplayOnly(); FanTelemetry(); }
                    if (_pwr != null) UpdatePower();
                    UpdateMemory();
                }
                catch { }
            }
            catch { }
        }

        private void HideToTray()
        {
            try
            {
                _uiVisible = false;
                AppWindow.Hide();
                try { _hoverTimer?.Stop(); } catch { }
                _tray?.UpdateTip("REDMI G PRO 2022 FanController · 在后台运行");
                // 收进托盘后把工作集压回去，常驻内存能低几十 MB
                Services.MemTrim.TrimSelf();
            }
            catch { }
        }

        private bool _uiVisible = true;
        private bool _closeHooked;

        private void HookClose()
        {
            if (_closeHooked) return;
            _closeHooked = true;
            try
            {
                AppWindow.Closing += (s, e) =>
                {
                    if (_exiting) return;
                    // 点 × 只是收进托盘，程序继续调速
                    e.Cancel = true;
                    HideToTray();
                };
            }
            catch { }
        }

        // =========================================================================================
        //  设置持久化
        // =========================================================================================
        /// <summary>老版本把配置散在 ui-settings.ini + ui-curve.txt + ui-curve2.txt；新版第一次运行时并进 ui.ini。</summary>
        private void MigrateOldConfigFiles()
        {
            try
            {
                string dir = AppContext.BaseDirectory;
                string oldIni = Path.Combine(dir, "ui-settings.ini");
                if (File.Exists(_iniPath) || !File.Exists(oldIni)) return;
                var lines = new List<string>(File.ReadAllLines(oldIni, Encoding.UTF8));
                AppendOldCurve(lines, Path.Combine(dir, "ui-curve.txt"), "curve1");
                AppendOldCurve(lines, Path.Combine(dir, "ui-curve2.txt"), "curve2");
                File.WriteAllLines(_iniPath, lines, new UTF8Encoding(false));
                TryDelete(oldIni);
                TryDelete(Path.Combine(dir, "ui-curve.txt"));
                TryDelete(Path.Combine(dir, "ui-curve2.txt"));
            }
            catch { }
        }

        private static void AppendOldCurve(List<string> lines, string path, string key)
        {
            try
            {
                if (!File.Exists(path)) return;
                string v = File.ReadAllText(path).Trim();
                if (v.Length > 0) lines.Add(key + "=" + v);
            }
            catch { }
        }

        private static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }

        private void LoadSettings()
        {
            if (!File.Exists(_iniPath)) return;

            foreach (var raw in File.ReadAllLines(_iniPath, Encoding.UTF8))
            {
                var line = raw.Trim();
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                string k = line.Substring(0, eq).Trim();
                string v = line.Substring(eq + 1).Trim();

                switch (k)
                {
                    case "theme": _dark = v != "light"; break;
                    case "accent":
                        _accentHex = AppTheme.TryParseHex(v, out _) ? v.Trim().TrimStart('#').ToUpperInvariant() : null;
                        int legacyAccent = Array.IndexOf(AccentLegacyHex, _accentHex);
                        if (legacyAccent >= 0) _accentHex = AccentPresetHex[legacyAccent];
                        break;
                    case "barStart": _barStartHex = AppTheme.TryParseHex(v, out _) ? v.Trim().TrimStart('#').ToUpperInvariant() : null; break;
                    case "barEnd": _barEndHex = AppTheme.TryParseHex(v, out _) ? v.Trim().TrimStart('#').ToUpperInvariant() : null; break;
                    case "poll": if (int.TryParse(v, out int p)) _pollSec = Math.Clamp(p, 1, 10); break;
                    case "preset": if (int.TryParse(v, out int pm) && pm >= 0 && pm <= 2) _presetMode = pm; break;
                    case "pwrPreset": int.TryParse(v, out _pwrPreset); if (_pwrPreset == 3) _pwrPreset = 2; break;
                    case "pwrSlow": if (int.TryParse(v, out int ps)) _pwrSlow = Math.Clamp(ps, 15, 80); break;
                    case "pwrFast": if (int.TryParse(v, out int pf)) _pwrFast = Math.Clamp(pf, 15, 96); break;
                    case "pwrTctl": if (int.TryParse(v, out int pt)) _pwrTctl = Math.Clamp(pt, 60, 100); break;
                    case "tctlCustom": _tctlCustom = v == "1"; break;
                    case "keepOn": _keepOn = v == "1"; break;
                    case "memAuto": _memAuto = v == "1"; break;
                    case "memThreshold": if (int.TryParse(v, out int mt)) _memThreshold = mt; break;
                   case "autoReloadCfg": _autoReloadCfg = v == "1"; break;
                    case "curveMode": _curveSplit = v == "1"; break;
                    case "curve1": _customValues = ParseCurveText(v); break;
                    case "curve2": _customValues2 = ParseCurveText(v); break;
                    case "curveUnified": _unifiedValues = ParseCurveText(v); break;
                    case "bootMode": _bootNoUac = v == "noUac"; break;
                    case "tpHotkey": if (int.TryParse(v, out int hk0)) _hkVk[0] = (hk0 >= 0 && hk0 < 0x100) ? hk0 : 0; break;
                    case "tpHotkeyMod": if (int.TryParse(v, out int hm0)) _hkMod[0] = (hm0 > 0 && hm0 < 16) ? hm0 : 0; break;
                    case "winHotkey": if (int.TryParse(v, out int hk1)) _hkVk[1] = (hk1 >= 0 && hk1 < 0x100) ? hk1 : 0; break;
                    case "winHotkeyMod": if (int.TryParse(v, out int hm1)) _hkMod[1] = (hm1 > 0 && hm1 < 16) ? hm1 : 0; break;
                }
            }

            if (Content is FrameworkElement fe)
                fe.RequestedTheme = _dark ? ElementTheme.Dark : ElementTheme.Light;

            SwAutoClean.IsOn = _memAuto;
            NumMemThreshold.Value = _memThreshold;
        }

        private void SaveSettings()
        {
            var sb = new StringBuilder();
            sb.AppendLine("theme=" + (_dark ? "dark" : "light"));
            sb.AppendLine("accent=" + (_accentHex ?? ""));
            sb.AppendLine("barStart=" + (_barStartHex ?? ""));
            sb.AppendLine("barEnd=" + (_barEndHex ?? ""));
            sb.AppendLine("poll=" + _pollSec);
            sb.AppendLine("preset=" + _presetMode);
            sb.AppendLine("pwrPreset=" + _pwrPreset);
            sb.AppendLine("pwrSlow=" + _pwrSlow);
            sb.AppendLine("pwrFast=" + _pwrFast);
            sb.AppendLine("pwrTctl=" + _pwrTctl);
            sb.AppendLine("tctlCustom=" + (_tctlCustom ? "1" : "0"));
            sb.AppendLine("keepOn=" + (_keepOn ? "1" : "0"));
            sb.AppendLine("memAuto=" + (SwAutoClean.IsOn ? "1" : "0"));
            sb.AppendLine("memThreshold=" + (int)NumMemThreshold.Value);
            sb.AppendLine("autoReloadCfg=" + (_autoReloadCfg ? "1" : "0"));
            sb.AppendLine("curveMode=" + (_curveSplit ? "1" : "0"));
            sb.AppendLine("bootMode=" + (_bootNoUac ? "noUac" : "uac"));
            sb.AppendLine("tpHotkey=" + _hkVk[0]);
            sb.AppendLine("tpHotkeyMod=" + _hkMod[0]);
            sb.AppendLine("winHotkey=" + _hkVk[1]);
            sb.AppendLine("winHotkeyMod=" + _hkMod[1]);
            sb.AppendLine("curve1=" + CurveText(_customValues));
            sb.AppendLine("curve2=" + CurveText(_customValues2));
            sb.AppendLine("curveUnified=" + CurveText(_unifiedValues));
            try { File.WriteAllText(_iniPath, sb.ToString(), new UTF8Encoding(false)); } catch { }
        }

        private static int[] ParseCurveText(string v)
        {
            if (string.IsNullOrWhiteSpace(v)) return null;
            var parts = v.Split(',');
            if (parts.Length != 14) return null;
            var saved = new int[14];
            for (int i = 0; i < 14; i++)
                if (!int.TryParse(parts[i].Trim(), out saved[i])) return null;
            return saved;
        }

        private static string CurveText(int[] vals)
            => vals == null || vals.Length != 14 ? "" : string.Join(",", vals);

        private void SaveCurve(int[] vals)
        {
            _customValues = vals;
            SaveSettings();
        }

        private void SaveCurve2(int[] vals)
        {
            _customValues2 = vals;
            SaveSettings();
        }

        // =========================================================================================
        //  总刷新
        // =========================================================================================
        private void UpdateAll()
        {
            UpdatePower();
            UpdateMemory();
            UpdateFanPresetUi();
            RefreshApplyButton();
            HighlightPill(_pwrPreset);
            if (_coreOk) { try { FanCtrl.Core.PollTemperatureOnly(); FanCtrl.Core.PollDisplayOnly(); FanTelemetry(); } catch { } }
        }
    }
}

using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.UI;

namespace FanUi.Controls
{
    /// <summary>
    /// 自绘滑块：4px 细轨道 + 圆点拇指，悬停放大、按下变亮，无系统模板的圆环与浮层。
    /// </summary>
    public sealed class FlatSlider : Grid
    {
        private const double TrackH = 4.0;
        private const double ThumbD = 14.0;

        private readonly Border _track;
        private readonly Border _fill;
        private readonly Ellipse _thumb;
        // 拇指外面套一层容器：位移放在容器的 TranslateTransform 上，缩放只作用在椭圆自己身上。
        // 二者放在同一个元素上时，合成层的缩放会把位移一起放大（表现为拇指和进度条分头行动）。
        private readonly Grid _thumbHost;

        private double _min = 0.0;
        private double _max = 100.0;
        private double _val = 0.0;
        private Color _accent = Color.FromArgb(255, 0x22, 0xD3, 0xEE);
        private bool _dragging;
        private bool _over;
        private bool _ready;

        // 数值过渡（程序设值时滑块滑过去，而不是瞬移）
        private DispatcherTimer _anim;
        private double _animFrom, _animTo;
        private long _animStart;
        private const int AnimMs = 260;
        private const int FeelMs = 130;
        private long _animLastEmit;

        // 拇指缩放（悬停/按下）也走过渡，避免生硬
        private DispatcherTimer _feelTimer;
        private double _scale = 1.0, _scaleFrom = 1.0, _scaleTo = 1.0;
        private long _scaleStart;

        public event EventHandler ValueChanged;

        public FlatSlider()
        {
            Background = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0));
            Height = 26;
            MinWidth = 80;

            _track = new Border
            {
                Height = TrackH,
                CornerRadius = new CornerRadius(TrackH / 2),
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                IsHitTestVisible = false
            };
            _fill = new Border
            {
                Height = TrackH,
                CornerRadius = new CornerRadius(TrackH / 2),
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Left,
                IsHitTestVisible = false,
                Width = 0
            };
            _thumb = new Ellipse
            {
                Width = ThumbD,
                Height = ThumbD,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false
            };
            _thumbHost = new Grid
            {
                Width = ThumbD,
                Height = ThumbD,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false
            };
            _thumbHost.Children.Add(_thumb);

            _fill.RenderTransformOrigin = new Windows.Foundation.Point(0, 0.5);
            _fill.RenderTransform = new ScaleTransform { ScaleX = 0 };
            _thumbHost.RenderTransform = new TranslateTransform();

            Children.Add(_track);
            Children.Add(_fill);
            Children.Add(_thumbHost);

            ApplyColors();
            SizeChanged += (s, e) => UpdateVisual();
            Loaded += (s, e) => { _ready = true; UpdateVisual(); };

            // 悬停态由主窗口的几何扫描按「指针是否在圆上」驱动（SetHover），
            // 不用控件的 PointerEntered —— 那样指针一进整条轨道就放大了。
            PointerPressed += OnDown;
            PointerMoved += OnMove;
            PointerReleased += OnUp;
            PointerCaptureLost += (s, e) => { _dragging = false; UpdateFeel(); };
            PointerCanceled += (s, e) => { _dragging = false; UpdateFeel(); };

            UpdateVisual();
            UpdateFeel();
        }

        public double Minimum
        {
            get { return _min; }
            set { _min = value; if (_max < _min) _max = _min; Value = _val; }
        }

        public double Maximum
        {
            get { return _max; }
            set { _max = value; if (_max < _min) _min = _max; Value = _val; }
        }

        public double Value
        {
            get { return _val; }
            set
            {
                if (_anim != null && _anim.IsEnabled) _anim.Stop();   // 手动/程序设值打断过渡
                double v = Math.Round(value);            // 整数刻度
                if (v < _min) v = _min;
                if (v > _max) v = _max;
                if (Math.Abs(v - _val) < 0.0001)
                {
                    UpdateVisual();
                    return;
                }
                _val = v;
                UpdateVisual();
                var h = ValueChanged;
                if (h != null && _ready) h(this, EventArgs.Empty);
            }
        }

        /// <summary>正在滚动（拖动之外的过渡动画期间为 true）。</summary>
        public bool IsAnimating
        {
            get { return _anim != null && _anim.IsEnabled; }
        }

        /// <summary>平滑滑到目标值；期间照常抛 ValueChanged（文字跟着动）。</summary>
        public void AnimateTo(double target, Action done = null)
        {
            double to = Math.Round(target);
            if (to < _min) to = _min;
            if (to > _max) to = _max;

            if (_anim == null)
            {
                _anim = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(8) };
                _anim.Tick += OnAnimTick;
            }
            _anim.Stop();

            if (Math.Abs(to - _val) < 0.0001)
            {
                if (done != null) done();
                return;
            }

            _animFrom = _val;
            _animTo = to;
            _animStart = Environment.TickCount64;
            _animDone = done;
            _anim.Start();
        }

        private Action _animDone;

        private void OnAnimTick(object s, object e)
        {
            double t = Math.Min(1.0, (Environment.TickCount64 - _animStart) / (double)AnimMs);
            double k = 1.0 - Math.Pow(1.0 - t, 3.0);
            _val = _animFrom + (_animTo - _animFrom) * k;
            UpdateVisual();

            // 文字刷新节流到 ~50ms（条本身仍每帧动）
            bool emit = (Environment.TickCount64 - _animLastEmit) >= 50 || t >= 1.0;
            if (emit)
            {
                _animLastEmit = Environment.TickCount64;
                var h = ValueChanged;
                if (h != null && _ready) h(this, EventArgs.Empty);
            }

            if (t >= 1.0)
            {
                _anim.Stop();
                _val = Math.Round(_animTo);
                UpdateVisual();
                var d = _animDone;
                _animDone = null;
                if (d != null) d();
            }
        }

        public Color Accent
        {
            get { return _accent; }
            set { _accent = value; ApplyColors(); }
        }

        public void RefreshTheme()
        {
            ApplyColors();
        }

        private Brush Res(string key, Color fallback)
        {
            try
            {
                if (Application.Current.Resources.TryGetValue(key, out object o) && o is SolidColorBrush b)
                    return new SolidColorBrush(b.Color);
            }
            catch { }
            return new SolidColorBrush(fallback);
        }

        private void ApplyColors()
        {
            _track.Background = Res("TrackBg", Color.FromArgb(255, 0x23, 0x28, 0x33));
            _fill.Background = new SolidColorBrush(_accent);
            _thumb.Fill = new SolidColorBrush(_accent);
            UpdateFeel();
        }

        /// <summary>由外部（主窗口的几何扫描）驱动悬停状态。
        /// 控件自己的 PointerEntered 在这套 WinUI 里不可靠，统一走这条路径。</summary>
        public void SetHover(bool over)
        {
            if (_over == over) return;
            _over = over;
            if (!_dragging) UpdateFeel();
        }

        public bool IsHovered { get { return _over; } }

        /// <summary>指针是否落在拇指这个圆上（而不是整条轨道/整个控件框）。
        /// rootPt 是 root 坐标系里的指针位置；返回前会换算到本控件的本地坐标。
        /// 留 2 DIP 容差，圆放大本身已经让「贴着边」也还在圆里。</summary>
        public bool HitThumb(FrameworkElement root, Windows.Foundation.Point rootPt)
        {
            try
            {
                double cx = _thumb.Width / 2.0;
                if (_thumbHost.RenderTransform is TranslateTransform tt) cx += tt.X;
                double cy = ActualHeight / 2.0;
                var p = root.TransformToVisual(this).TransformPoint(rootPt);
                double r = _thumb.Width / 2.0 + 2.0;
                double dx = p.X - cx, dy = p.Y - cy;
                return dx * dx + dy * dy <= r * r;
            }
            catch { return false; }
        }

        /// <summary>悬停/按下反馈：拇指放大 + 轨道加粗 + 填充提亮。
        /// 全部走合成层（GPU），不再逐帧改 Width/Height —— 那会让整窗重新布局，最大化时卡。</summary>
        private void UpdateFeel()
        {
            _scale = _dragging ? 1.30 : (_over ? 1.16 : 1.0);
            ApplyFeelVisual();
        }

        private void ApplyFeelVisual()
        {
            Services.Motion.ScaleTo(_thumb, (float)_scale, 120);
            // 轨道跟着变粗：指针落在轨道任意位置（不一定在圆点上）也看得出反馈
            Services.Motion.ScaleTo2D(_track, 1f, (float)(1.0 + (_scale - 1.0) * 0.9), 120);

            double amt = (_scale - 1.0) * 0.6;
            if (amt < 0) amt = 0;
            var c = Lighten(_accent, amt);
            if (_fill.Background is SolidColorBrush fb) fb.Color = c;
            else _fill.Background = new SolidColorBrush(c);
            if (_thumb.Fill is SolidColorBrush tb) tb.Color = c;
            else _thumb.Fill = new SolidColorBrush(c);
        }

        private static Color Lighten(Color c, double amount)
        {
            return Color.FromArgb(c.A,
                (byte)Math.Min(255, c.R + (255 - c.R) * amount),
                (byte)Math.Min(255, c.G + (255 - c.G) * amount),
                (byte)Math.Min(255, c.B + (255 - c.B) * amount));
        }

        private void UpdateVisual()
        {
            double span = _max - _min;
            double t = span <= 0 ? 0 : (_val - _min) / span;
            if (t < 0) t = 0;
            if (t > 1) t = 1;

            double tw = _thumb.Width;
            double avail = ActualWidth - tw;
            if (avail < 0) avail = 0;

            double cx = t * avail;

            // 拇指位移 / 填充长度都走 RenderTransform，避免每帧 re-layout
            if (_thumbHost.RenderTransform is TranslateTransform tt) tt.X = cx;

            if (Math.Abs(_fill.Width - ActualWidth) > 0.5) _fill.Width = ActualWidth;
            double frac = ActualWidth > 0 ? Math.Min(1.0, (cx + tw / 2.0) / ActualWidth) : 0;
            if (_fill.RenderTransform is ScaleTransform st) st.ScaleX = frac <= 0 ? 0.0001 : frac;
        }

        private void SetFromPoint(Windows.Foundation.Point p)
        {
            double avail = ActualWidth - _thumb.Width;
            if (avail <= 0) return;
            double t = (p.X - _thumb.Width / 2) / avail;
            if (t < 0) t = 0;
            if (t > 1) t = 1;
            Value = _min + t * (_max - _min);
        }

        private void OnDown(object sender, PointerRoutedEventArgs e)
        {
            _dragging = true;
            CapturePointer(e.Pointer);
            SetFromPoint(e.GetCurrentPoint(this).Position);
            UpdateFeel();
            e.Handled = true;
        }

        private void OnMove(object sender, PointerRoutedEventArgs e)
        {
            if (!_dragging) return;
            SetFromPoint(e.GetCurrentPoint(this).Position);
            e.Handled = true;
        }

        private void OnUp(object sender, PointerRoutedEventArgs e)
        {
            if (!_dragging) return;
            _dragging = false;
            ReleasePointerCapture(e.Pointer);
            UpdateFeel();
            e.Handled = true;
        }
    }
}

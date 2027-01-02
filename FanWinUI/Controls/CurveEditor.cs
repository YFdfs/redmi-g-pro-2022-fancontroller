using System;
using System.Collections.Generic;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.UI;

namespace FanUi.Controls
{
    /// <summary>
    /// 14 档风扇曲线编辑器：拖动圆点改转速（单位百转，0~60）；也可以点一下曲线区拿到焦点后
    /// 用键盘 ←/→ 换档位、↑/↓ 调速（Shift = 一次 500 RPM）。
    /// 14 档全部可编辑（包括最右的 ≥95°C 档）。
    /// </summary>
    public sealed class CurveEditor : UserControl
    {
        // 升序温度；与 cfg 槽位（$0_0 = MAX100 … $0_D = MAX00）反向对应
        public static readonly int[] Temps = { 0, 35, 40, 45, 50, 55, 60, 65, 70, 75, 80, 85, 90, 100 };
        private static readonly int[] SlotOfTemp = { 13, 12, 11, 10, 9, 8, 7, 6, 5, 4, 3, 2, 1, 0 };

        private const int Count = 14;
        private const int MaxValue = 60;

        private readonly Canvas _canvas = new Canvas();
        private readonly List<Line> _grid = new List<Line>();
        private readonly List<TextBlock> _labels = new List<TextBlock>();
        private readonly Polygon _fill = new Polygon();
        private readonly Polyline _line = new Polyline();
        private readonly Polyline _glowWide = new Polyline();   // 外圈光晕（画在曲线下面）
        private readonly Polyline _glowNear = new Polyline();   // 内圈光晕
        private readonly Ellipse[] _dots = new Ellipse[Count];
        private readonly Line _nowLine = new Line();
        private readonly TextBlock _nowText = new TextBlock();

        private readonly int[] _values = new int[Count];
        private int _drag = -1;
        private double _nowTemp = -1;

        private Rect _plot;

        private readonly Border _tip = new Border();
        private readonly TextBlock _tipText = new TextBlock();
        private int _hover = -1;
        private int _sel = -1;                                   // 键盘选中的档位（0..Count-1），-1 = 没选
        private readonly Ellipse _selRing = new Ellipse();       // 选中档位外面的圈
        private bool _readOnly;

        public event EventHandler ValuesChanged;

        /// <summary>只读：不响应拖动、隐藏控制点（用于预设曲线的展示）。</summary>
        public bool ReadOnly
        {
            get { return _readOnly; }
            set
            {
                _readOnly = value;
                if (value)
                {
                    _sel = -1;
                    _hover = -1;
                    _tip.Visibility = Visibility.Collapsed;
                }
                IsTabStop = !value;      // 只读（安静/默认/性能档）时不用 Tab 停在它上面
                Layout(false);
            }
        }

        public CurveEditor()
        {
            Content = _canvas;
            _canvas.Background = new SolidColorBrush(Colors.Transparent);
            IsTabStop = true;
            AllowFocusOnInteraction = true;   // 鼠标点一下就要把焦点拿过来，方向键才能马上用

            _fill.Opacity = 1.0;
            _line.StrokeThickness = 2.4;
            _line.StrokeLineJoin = PenLineJoin.Round;

            _glowWide.StrokeThickness = 13;
            _glowWide.StrokeLineJoin = PenLineJoin.Round;
            _glowWide.IsHitTestVisible = false;
            _glowNear.StrokeThickness = 6;
            _glowNear.StrokeLineJoin = PenLineJoin.Round;
            _glowNear.IsHitTestVisible = false;

            _canvas.Children.Add(_fill);
            _canvas.Children.Add(_glowWide);
            _canvas.Children.Add(_glowNear);
            _canvas.Children.Add(_line);

            for (int i = 0; i < Count; i++)
            {
                var dot = new Ellipse { Width = 12, Height = 12, StrokeThickness = 2 };
                dot.Tag = i;
                _canvas.Children.Add(dot);
                _dots[i] = dot;
            }

            _selRing.Width = 22;
            _selRing.Height = 22;
            _selRing.StrokeThickness = 1.6;
            _selRing.Fill = new SolidColorBrush(Colors.Transparent);
            _selRing.IsHitTestVisible = false;
            _selRing.Visibility = Visibility.Collapsed;
            _canvas.Children.Add(_selRing);

            _nowLine.StrokeThickness = 1;
            _nowLine.StrokeDashArray = new DoubleCollection { 4, 3 };
            _nowText.FontSize = 11;
            _canvas.Children.Add(_nowLine);
            _canvas.Children.Add(_nowText);

            _tip.Visibility = Visibility.Collapsed;
            _tip.CornerRadius = new CornerRadius(7);
            _tip.Padding = new Thickness(8, 4, 8, 5);
            _tip.BorderThickness = new Thickness(1);
            _tip.IsHitTestVisible = false;
            _tipText.FontSize = 11;
            _tipText.FontFamily = new FontFamily("Consolas");
            _tip.Child = _tipText;
            _canvas.Children.Add(_tip);

            _canvas.PointerPressed += OnPressed;
            _canvas.PointerMoved += OnMoved;
            _canvas.PointerReleased += OnReleased;
            _canvas.PointerCanceled += OnReleased;
            _canvas.PointerExited += (s2, e2) => { _hover = -1; _tip.Visibility = Visibility.Collapsed; };
            _canvas.SizeChanged += (s, e) => { Layout(false); };
            GotFocus += OnEditorGotFocus;
            LostFocus += OnEditorLostFocus;

            SetDefault();
        }

        public void SetDefault()
        {
            for (int i = 0; i < Count; i++) _values[i] = 60;
            Layout(false);
        }

        /// <summary>按 cfg 槽位顺序（0 = &gt;95）取值。</summary>
        public int[] GetValues()
        {
            var r = new int[Count];
            for (int i = 0; i < Count; i++) r[i] = _values[i];
            return r;
        }

        /// <summary>按升序温度设置：vals[0] = 待机，vals[13] = &gt;95。</summary>
        public void SetValues(int[] vals)
        {
            if (vals == null) return;
            for (int i = 0; i < Count && i < vals.Length; i++)
                _values[i] = Math.Clamp(vals[i], 0, MaxValue);
            Layout(false);
        }

        public void SetNowTemp(double t)
        {
            _nowTemp = t;
            Layout(true);
        }

        public void ApplyTheme()
        {
            var accent = Res("AccentMain", Color.FromArgb(255, 0x22, 0xD3, 0xEE));
            var dim = Res("TextTitle", Color.FromArgb(255, 0x6F, 0x7D, 0x8F));
            var border = Res("CardBorder", Color.FromArgb(255, 0x26, 0x2B, 0x36));
            var card = Res("CardBg", Color.FromArgb(255, 0x17, 0x1A, 0x21));

            _line.Stroke = new SolidColorBrush(accent);
            _glowWide.Stroke = new SolidColorBrush(Color.FromArgb(0x16, accent.R, accent.G, accent.B));
            _glowNear.Stroke = new SolidColorBrush(Color.FromArgb(0x2A, accent.R, accent.G, accent.B));

            // 曲线区域：上浓下淡的竖向渐变（靠透明度，不额外引入色相）
            var grad = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(0, 1)
            };
            grad.GradientStops.Add(new GradientStop { Color = Color.FromArgb(0x5A, accent.R, accent.G, accent.B), Offset = 0.0 });
            grad.GradientStops.Add(new GradientStop { Color = Color.FromArgb(0x10, accent.R, accent.G, accent.B), Offset = 1.0 });
            _fill.Fill = grad;

            _tip.Background = new SolidColorBrush(Res("CardBg", Color.FromArgb(255, 0x17, 0x1A, 0x21)));
            _tip.BorderBrush = new SolidColorBrush(accent);
            _tipText.Foreground = new SolidColorBrush(Res("TextMain", Color.FromArgb(255, 0xE6, 0xED, 0xF5)));
            _nowLine.Stroke = new SolidColorBrush(Res("WarnMain", Color.FromArgb(255, 0xF5, 0xA5, 0x24)));
            _nowText.Foreground = new SolidColorBrush(Res("WarnMain", Color.FromArgb(255, 0xF5, 0xA5, 0x24)));

            foreach (var g in _grid) g.Stroke = new SolidColorBrush(border);
            foreach (var l in _labels) l.Foreground = new SolidColorBrush(dim);
            _selRing.Stroke = new SolidColorBrush(accent);

            for (int i = 0; i < Count; i++)
            {
                _dots[i].Fill = new SolidColorBrush(card);
                _dots[i].Stroke = new SolidColorBrush(accent);
            }
            Layout(true);
        }

        // 把折线换成单调三次插值后的密集点：视觉上是平滑曲线，
        // 同时在两档之间不会冒出多余的峰谷（Fritsch–Carlson 限幅）。
        private PointCollection Smooth(Point[] pts, int sub)
        {
            int n = pts.Length;
            var res = new PointCollection();
            if (n < 2) return res;

            var d = new double[n - 1];
            // 注意：d[] 必须是「斜率」（dy/dx），后面 Hermite 公式里再乘区间宽度 h。
            for (int i = 0; i < n - 1; i++)
                d[i] = (pts[i + 1].Y - pts[i].Y) / Math.Max(0.0001, pts[i + 1].X - pts[i].X);

            var m = new double[n];
            m[0] = d[0];
            m[n - 1] = d[n - 2];
            for (int i = 1; i < n - 1; i++) m[i] = (d[i - 1] + d[i]) / 2.0;

            for (int i = 0; i < n - 1; i++)
            {
                if (Math.Abs(d[i]) < 1e-9) { m[i] = 0; m[i + 1] = 0; continue; }
                double a = m[i] / d[i], b = m[i + 1] / d[i];
                double s2 = a * a + b * b;
                if (s2 > 9)
                {
                    double t = 3.0 / Math.Sqrt(s2);
                    m[i] = t * a * d[i];
                    m[i + 1] = t * b * d[i];
                }
            }

            for (int i = 0; i < n - 1; i++)
            {
                double x0 = pts[i].X, y0 = pts[i].Y;
                double x1 = pts[i + 1].X, y1 = pts[i + 1].Y;
                double h = x1 - x0;
                for (int k = 0; k < sub; k++)
                {
                    double t = k / (double)sub;
                    double t2 = t * t, t3 = t2 * t;
                    double y = (2 * t3 - 3 * t2 + 1) * y0
                             + (t3 - 2 * t2 + t) * h * m[i]
                             + (-2 * t3 + 3 * t2) * y1
                             + (t3 - t2) * h * m[i + 1];
                    res.Add(new Point(x0 + h * t, y));
                }
            }
            res.Add(pts[n - 1]);
            return res;
        }

        private void DrawCurve()
        {
            if (_plot.Width <= 0) return;

            var raw = new Point[Count];
            for (int i = 0; i < Count; i++) raw[i] = PointOf(i, _values[i]);

            var smooth = Smooth(raw, 1);   // 1 = 不做插值，保留直线段（插值版会在这两个点之间鼓包）
            _line.Points = smooth;
            _glowWide.Points = Clone(smooth);
            _glowNear.Points = Clone(smooth);

            var poly = new PointCollection();
            poly.Add(new Point(raw[0].X, _plot.Bottom));
            foreach (var p in smooth) poly.Add(p);
            poly.Add(new Point(raw[Count - 1].X, _plot.Bottom));
            _fill.Points = poly;

            for (int i = 0; i < Count; i++)
            {
                Canvas.SetLeft(_dots[i], raw[i].X - 6);
                Canvas.SetTop(_dots[i], raw[i].Y - 6);
            }
        }

        private static PointCollection Clone(PointCollection src)
        {
            var c = new PointCollection();
            if (src != null) foreach (var p in src) c.Add(p);
            return c;
        }

        private static Color Res(string key, Color fallback)
        {
            try
            {
                if (Application.Current.Resources.TryGetValue(key, out object o) && o is SolidColorBrush b)
                    return b.Color;
            }
            catch { }
            return fallback;
        }

        private void Layout(bool colorsOnly)
        {
            double w = ActualWidth, h = ActualHeight;
            if (w < 40 || h < 40) return;

            _plot = new Rect(46, 16, Math.Max(10, w - 46 - 18), Math.Max(10, h - 16 - 40));

            if (!colorsOnly)
            {
                BuildGrid(w, h);
            }

            var pts = new PointCollection();
            for (int i = 0; i < Count; i++)
                pts.Add(PointOf(i, _values[i]));

            _line.Points = pts;
            _glowWide.Points = Clone(pts);
            _glowNear.Points = Clone(pts);

            var poly = new PointCollection();
            poly.Add(new Point(pts[0].X, _plot.Bottom));
            foreach (var p in pts) poly.Add(p);
            poly.Add(new Point(pts[Count - 1].X, _plot.Bottom));
            _fill.Points = poly;

            for (int i = 0; i < Count; i++)
            {
                var p = pts[i];
                Canvas.SetLeft(_dots[i], p.X - 6);
                Canvas.SetTop(_dots[i], p.Y - 6);
                _dots[i].Visibility = _readOnly ? Visibility.Collapsed : Visibility.Visible;
            }

            // 键盘/拖动选中的档位：外面套一个圈，看得出现在在调哪一个
            if (!_readOnly && _sel >= 0 && _sel < Count)
            {
                var sp = pts[_sel];
                Canvas.SetLeft(_selRing, sp.X - 11);
                Canvas.SetTop(_selRing, sp.Y - 11);
                _selRing.Visibility = Visibility.Visible;
            }
            else
            {
                _selRing.Visibility = Visibility.Collapsed;
            }

            UpdateNowLine();
        }

        private void BuildGrid(double w, double h)
        {
            foreach (var g in _grid) _canvas.Children.Remove(g);
            foreach (var l in _labels) _canvas.Children.Remove(l);
            _grid.Clear();
            _labels.Clear();

            var accent = Res("AccentMain", Color.FromArgb(255, 0x22, 0xD3, 0xEE));
            var dim = Res("TextTitle", Color.FromArgb(255, 0x6F, 0x7D, 0x8F));

            for (int v = 0; v <= MaxValue; v += 5)
            {
                double y = _plot.Bottom - (_plot.Height * v / MaxValue);
                bool major = (v % 10) == 0;
                var ln = new Line { X1 = _plot.Left, X2 = _plot.Right, Y1 = y, Y2 = y, StrokeThickness = 1 };
                if (!major) ln.Opacity = 0.45;
                _canvas.Children.Insert(0, ln);
                _grid.Add(ln);

                if (v == 0 || !major) continue;   // 0 档与副刻度不画标签
                var tb = new TextBlock { Text = (v * 100).ToString(), FontSize = 11, Width = 34, TextAlignment = TextAlignment.Right };
                Canvas.SetLeft(tb, 0);
                Canvas.SetTop(tb, y - 8);
                _canvas.Children.Add(tb);
                _labels.Add(tb);
            }

            {
                var tb0 = new TextBlock { Text = "待机", FontSize = 11, Width = 44, TextAlignment = TextAlignment.Left };
                Canvas.SetLeft(tb0, _plot.Left);
                Canvas.SetTop(tb0, _plot.Bottom + 6);
                _canvas.Children.Add(tb0);
                _labels.Add(tb0);
            }
            for (int i = 2; i < Count; i += 2)
            {
                var p = PointOf(i, 0);
                var tb = new TextBlock { Text = Temps[i].ToString(), FontSize = 11, Width = 36, TextAlignment = TextAlignment.Center };
                Canvas.SetLeft(tb, p.X - 18);
                Canvas.SetTop(tb, _plot.Bottom + 6);
                _canvas.Children.Add(tb);
                _labels.Add(tb);
            }

            ApplyThemeColors(accent, dim);
        }

        private void ApplyThemeColors(Color accent, Color dim)
        {
            var border = Res("CardBorder", Color.FromArgb(255, 0x26, 0x2B, 0x36));
            foreach (var g in _grid) g.Stroke = new SolidColorBrush(border);
            foreach (var l in _labels) l.Foreground = new SolidColorBrush(dim);
        }

        private Point PointOf(int i, int value)
        {
            double x = _plot.Left + (_plot.Width * i / (Count - 1.0));
            double y = _plot.Bottom - (_plot.Height * Math.Clamp(value, 0, MaxValue) / (double)MaxValue);
            return new Point(x, y);
        }

        private void UpdateNowLine()
        {
            _nowLine.Visibility = Visibility.Collapsed;
            _nowText.Visibility = Visibility.Collapsed;
            return;

            if (_nowTemp <= 0 || _plot.Width <= 0)
            {
                _nowLine.Visibility = Visibility.Collapsed;
                _nowText.Visibility = Visibility.Collapsed;
                return;
            }

            double x = XForTemp(_nowTemp);
            _nowLine.Visibility = Visibility.Visible;
            _nowText.Visibility = Visibility.Visible;
            _nowLine.X1 = x; _nowLine.X2 = x;
            _nowLine.Y1 = _plot.Top; _nowLine.Y2 = _plot.Bottom;

            _nowText.Text = ((int)Math.Round(_nowTemp)).ToString() + " °C";
            Canvas.SetLeft(_nowText, Math.Min(x + 5, _plot.Right - 34));
            Canvas.SetTop(_nowText, _plot.Top - 2);
        }

        private double XForTemp(double temp)
        {
            if (temp <= 0) return _plot.Left;
            for (int i = 0; i < Count - 1; i++)
            {
                int t0 = Temps[i], t1 = Temps[i + 1];
                if (temp <= t1 || i == Count - 2)
                {
                    double frac = (temp - t0) / (double)Math.Max(1, t1 - t0);
                    frac = Math.Clamp(frac, 0, 1);
                    return _plot.Left + _plot.Width * (i + frac) / (Count - 1.0);
                }
            }
            return _plot.Right;
        }

        private void OnPressed(object sender, PointerRoutedEventArgs e)
        {
            if (_readOnly) return;
            var pt = e.GetCurrentPoint(_canvas).Position;
            _tip.Visibility = Visibility.Collapsed;
            _hover = -1;

            int best = -1;
            double bestDist = 26;
            for (int i = 0; i < Count; i++)
            {
                var p = PointOf(i, _values[i]);
                double d = Math.Sqrt((p.X - pt.X) * (p.X - pt.X) + (p.Y - pt.Y) * (p.Y - pt.Y));
                if (d < bestDist) { bestDist = d; best = i; }
            }

            if (best < 0)
            {
                // 没点到圆点：按横向位置吸附最近一档
                double frac = (pt.X - _plot.Left) / Math.Max(1, _plot.Width);
                best = (int)Math.Round(frac * (Count - 1));
                best = Math.Clamp(best, 0, Count - 1);
            }

            _drag = best;
            _sel = best;
            // 程序化聚焦只能用 Programmatic：Pointer 这个状态只由框架的指针聚焦产生，代码调用会失败，
            // 焦点没到编辑器 → 方向键全被主窗口吞掉，单击后没法马上用键盘调。
            try { Focus(FocusState.Programmatic); } catch { }
            // 单击正好落在圆点上时数值没变，ApplyDrag 不会重画；这里无条件重画一次，让选中环立刻出现。
            Layout(false);
            ApplyDrag(pt);
            _canvas.CapturePointer(e.Pointer);
        }

        private void OnMoved(object sender, PointerRoutedEventArgs e)
        {
            var pt = e.GetCurrentPoint(_canvas).Position;
            if (_drag >= 0) { ApplyDrag(pt); return; }
            UpdateHover(pt);
        }

        /// <summary>没在拖动时，鼠标靠近某个控制点就弹一个小气泡显示 温度 · 转速。</summary>
        private void UpdateHover(Point pt)
        {
            int best = -1;
            double bestD = 24;
            for (int i = 0; i < Count; i++)
            {
                var p = PointOf(i, _values[i]);
                double d = Math.Sqrt((p.X - pt.X) * (p.X - pt.X) + (p.Y - pt.Y) * (p.Y - pt.Y));
                if (d < bestD) { bestD = d; best = i; }
            }

            if (best < 0)
            {
                _hover = -1;
                _tip.Visibility = Visibility.Collapsed;
                return;
            }

            PlaceTip(best);
            _hover = best;
            _tip.Visibility = Visibility.Visible;
        }

        private void PlaceTip(int i)
        {
            int rpm = _values[i] * 100;
            _tipText.Text = Temps[i] <= 0 ? ("待机 · " + rpm + " RPM")
                                          : (Temps[i] + " °C · " + rpm + " RPM");
            _tip.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            double w = _tip.DesiredSize.Width, h = _tip.DesiredSize.Height;
            var p = PointOf(i, _values[i]);
            double x = Math.Clamp(p.X - w / 2, 0, Math.Max(0, _canvas.ActualWidth - w));
            double y = p.Y - h - 10;
            if (y < 0) y = p.Y + 14;
            Canvas.SetLeft(_tip, x);
            Canvas.SetTop(_tip, y);
        }

        private void OnReleased(object sender, PointerRoutedEventArgs e)
        {
            if (_drag < 0) return;
            _drag = -1;
            _canvas.ReleasePointerCapture(e.Pointer);
            ValuesChanged?.Invoke(this, EventArgs.Empty);
        }

        private void ApplyDrag(Point pt)
        {
            int i = _drag;
            if (i < 0 || i >= Count) return;

            // 自由拖动：只限制在 0~6000 RPM 之间，不做单调约束
            double frac = (_plot.Bottom - pt.Y) / Math.Max(1, _plot.Height);
            int v = (int)Math.Round(frac * MaxValue);
            v = Math.Clamp(v, 0, MaxValue);

            if (v != _values[i])
            {
                _values[i] = v;
                Layout(false);
            }
            // 拖动过程中气泡实时跟着走（以前只在悬停时显示，一按下去就没了）
            _hover = i;
            PlaceTip(i);
            _tip.Visibility = Visibility.Visible;
        }

        // =========================================================================================
        //  键盘操作：点一下曲线区（或 Tab 聚焦）后，←/→ 换档位、↑/↓ 调速（Shift = 一次 500 RPM）
        // =========================================================================================
        private void OnEditorGotFocus(object sender, RoutedEventArgs e)
        {
            if (_readOnly) return;
            if (_sel < 0) _sel = Count - 2;   // 默认落在 90 °C 这一档
            Layout(false);
            ShowTipFor(_sel);
        }

        private void OnEditorLostFocus(object sender, RoutedEventArgs e)
        {
            _hover = -1;
            if (_drag < 0) _tip.Visibility = Visibility.Collapsed;
        }

        /// <summary>供主窗口把方向键直通过来用（不依赖焦点是否在编辑器上）。返回是否已处理。</summary>
        public bool HandleKey(Windows.System.VirtualKey key)
        {
            if (_readOnly) return false;
            switch (key)
            {
                case Windows.System.VirtualKey.Left:
                    MoveSel(-1);
                    return true;
                case Windows.System.VirtualKey.Right:
                    MoveSel(1);
                    return true;
                case Windows.System.VirtualKey.Up:
                    Nudge(IsShiftDown() ? 5 : 1);
                    return true;
                case Windows.System.VirtualKey.Down:
                    Nudge(IsShiftDown() ? -5 : -1);
                    return true;
                default:
                    return false;
            }
        }

        protected override void OnKeyDown(KeyRoutedEventArgs e)
        {
            if (_readOnly) { base.OnKeyDown(e); return; }
            if (HandleKey(e.Key)) e.Handled = true;
            else base.OnKeyDown(e);
        }

        private static bool IsShiftDown()
        {
            try
            {
                var st = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Shift);
                return (st & Windows.UI.Core.CoreVirtualKeyStates.Down) == Windows.UI.Core.CoreVirtualKeyStates.Down;
            }
            catch { return false; }
        }

        private void MoveSel(int delta)
        {
            if (_sel < 0) _sel = Count - 2;
            else _sel = Math.Clamp(_sel + delta, 0, Count - 1);
            Layout(false);
            ShowTipFor(_sel);
        }

        private void Nudge(int delta)
        {
            if (_sel < 0) _sel = Count - 2;
            int v = Math.Clamp(_values[_sel] + delta, 0, MaxValue);
            if (v != _values[_sel])
            {
                _values[_sel] = v;
                Layout(false);
                ValuesChanged?.Invoke(this, EventArgs.Empty);
            }
            ShowTipFor(_sel);
        }

        private void ShowTipFor(int i)
        {
            _hover = i;
            PlaceTip(i);
            _tip.Visibility = Visibility.Visible;
        }
    }
}

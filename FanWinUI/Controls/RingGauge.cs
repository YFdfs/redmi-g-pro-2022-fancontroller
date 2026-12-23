using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.UI;

namespace FanUi.Controls
{
    /// <summary>
    /// 270° 弧形温度环：灰色轨道 + 沿弧渐变（青→绿→黄→橙→红）的进度弧，环内三行字。
    /// 渐变是按「角度位置」算的，所以温度越高，弧越往橙红那头走，不是整条一个色。
    /// </summary>
    public sealed class RingGauge : UserControl
    {
        private readonly Path _track;
        private readonly Canvas _arcLayer;
        private readonly TextBlock _caption;
        private readonly TextBlock _value;
        private readonly TextBlock _unit;
        private Canvas _canvasRef;

        private double _val = -1;
        private double _max = 100;
        private double _size = 132;

        private const double Thickness = 11;
        private double Radius => _size / 2.0 - Thickness - 6;
        private const double StartAngle = 135;
        private const double SweepFull = 270;

        // 沿弧的色带（位置 0 = 起点，1 = 终点）
        private static readonly double[] RampAt = { 0.00, 0.25, 0.45, 0.68, 0.86, 1.00 };
        private static readonly Color[] RampCol =
        {
            Color.FromArgb(255, 0x3D, 0x6B, 0xFF), // 蓝
            Color.FromArgb(255, 0x7C, 0x5C, 0xFF), // 蓝紫
            Color.FromArgb(255, 0xB4, 0x4C, 0xF0), // 紫
            Color.FromArgb(255, 0xE0, 0x3C, 0xB0), // 品红
            Color.FromArgb(255, 0xFF, 0x3D, 0x6C), // 玫红
            Color.FromArgb(255, 0xFF, 0x2D, 0x3D)  // 红
        };

        public RingGauge()
        {
            Width = _size;
            Height = _size;
            IsHitTestVisible = false;

            _track = MakeArc();
            _track.StrokeThickness = Thickness;

            _arcLayer = new Canvas { Width = _size, Height = _size };

            _caption = new TextBlock { FontSize = 12, TextAlignment = TextAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
            _value = new TextBlock
            {
                FontSize = 28,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                TextAlignment = TextAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, -2, 0, 0)
            };
            _unit = new TextBlock { FontSize = 12, TextAlignment = TextAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };

            var labels = new StackPanel
            {
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
                Spacing = 0
            };
            labels.Children.Add(_caption);
            labels.Children.Add(_value);
            labels.Children.Add(_unit);

            var canvas = new Canvas { Width = _size, Height = _size };
            canvas.Children.Add(_track);
            canvas.Children.Add(_arcLayer);
            _canvasRef = canvas;

            var root = new Grid();
            root.Children.Add(canvas);
            root.Children.Add(labels);
            Content = root;

            ApplyTheme();
            UpdateVisual();
        }

        public string Caption { get => _caption.Text; set => _caption.Text = value; }
        public string Unit { get => _unit.Text; set => _unit.Text = value; }

        public double Max
        {
            get => _max;
            set { _max = value <= 0 ? 100 : value; UpdateVisual(); }
        }

        public double Diameter
        {
            get => _size;
            set
            {
                if (value < 60) value = 60;
                if (Math.Abs(value - _size) < 0.5) return;
                _size = value;
                Width = _size;
                Height = _size;
                if (_canvasRef != null) { _canvasRef.Width = _size; _canvasRef.Height = _size; }
                if (_arcLayer != null) { _arcLayer.Width = _size; _arcLayer.Height = _size; }
                if (_value != null) _value.FontSize = Math.Round(_size * 0.26);
                if (_caption != null) _caption.FontSize = Math.Max(10, Math.Round(_size * 0.11));
                if (_unit != null) _unit.FontSize = Math.Max(10, Math.Round(_size * 0.10));
                UpdateVisual();
            }
        }

        public void SetValue(double v)
        {
            if (Math.Abs(v - _val) < 0.15) return;
            _val = v;
            UpdateVisual();
        }

        /// <summary>跟随主题重刷轨道与说明文字；数值颜色由温度决定。</summary>
        public void ApplyTheme()
        {
            var res = Application.Current.Resources;
            Color Pick(string key, Color fallback)
            {
                if (res.TryGetValue(key, out object o) && o is SolidColorBrush b) return b.Color;
                return fallback;
            }

            _track.Stroke = new SolidColorBrush(Pick("TrackBg", Color.FromArgb(255, 0x23, 0x28, 0x33)));
            _caption.Foreground = new SolidColorBrush(Pick("TextDim", Color.FromArgb(255, 0x97, 0xA5, 0xB6)));
            _unit.Foreground = new SolidColorBrush(Pick("TextDim", Color.FromArgb(255, 0x7E, 0x8B, 0x9C)));
            if (_val < 0) _value.Foreground = new SolidColorBrush(Pick("TextDim", Color.FromArgb(255, 0x97, 0xA5, 0xB6)));
            else UpdateVisual();   // 数字常态色跟 TextMain 走，换主题要重新取色
        }

        /// <summary>数字随温度变色：凉=青绿，热=黄橙，烫=红。</summary>
        // 三段状态色：正常 / 预警 / 危险
        private static Color TempColor(double t)
        {
            if (t < 70) return Color.FromArgb(255, 0x22, 0xD3, 0xEE);   // 正常
            if (t < 85) return Color.FromArgb(255, 0xF5, 0xA5, 0x24);   // 预警
            return Color.FromArgb(255, 0xF8, 0x71, 0x71);               // 危险
        }

        private static Color Ramp(double f)
        {
            if (f <= RampAt[0]) return RampCol[0];
            for (int i = 1; i < RampAt.Length; i++)
            {
                if (f <= RampAt[i])
                {
                    double t = (f - RampAt[i - 1]) / (RampAt[i] - RampAt[i - 1]);
                    Color a = RampCol[i - 1], b = RampCol[i];
                    return Color.FromArgb(255,
                        (byte)Math.Round(a.R + (b.R - a.R) * t),
                        (byte)Math.Round(a.G + (b.G - a.G) * t),
                        (byte)Math.Round(a.B + (b.B - a.B) * t));
                }
            }
            return RampCol[RampCol.Length - 1];
        }

        private static Path MakeArc()
        {
            return new Path
            {
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                StrokeLineJoin = PenLineJoin.Round
            };
        }

        private Point OnCircle(double angleDeg)
        {
            double rad = angleDeg * Math.PI / 180.0;
            double cx = _size / 2.0, cy = _size / 2.0;
            return new Point(cx + Radius * Math.Cos(rad), cy + Radius * Math.Sin(rad));
        }

        private PathGeometry ArcGeometry(double startAngle, double sweep)
        {
            if (sweep <= 0.001) return new PathGeometry();

            Point p0 = OnCircle(startAngle);
            Point p1 = OnCircle(startAngle + sweep);

            var fig = new PathFigure { StartPoint = p0, IsClosed = false, IsFilled = false };
            fig.Segments.Add(new ArcSegment
            {
                Point = p1,
                Size = new Size(Radius, Radius),
                SweepDirection = SweepDirection.Clockwise,
                IsLargeArc = sweep > 180
            });

            var geo = new PathGeometry();
            geo.Figures.Add(fig);
            return geo;
        }

        private Path Segment(double a0, double a1, Color c, double thickness, double opacity)
        {
            return new Path
            {
                Data = ArcGeometry(a0, a1 - a0),
                Stroke = new SolidColorBrush(c) { Opacity = opacity },
                StrokeThickness = thickness,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round
            };
        }

        private void UpdateVisual()
        {
            _track.Data = ArcGeometry(StartAngle, SweepFull);

            _arcLayer.Children.Clear();

            bool has = _val >= 0;
            double ratio = has ? Math.Clamp(_val / _max, 0, 1) : 0;
            double sweep = SweepFull * ratio;

            if (!has || sweep < 1.0)
            {
                _value.Text = "--";
                if (Application.Current != null && Application.Current.Resources.TryGetValue("TextDim", out object d) && d is SolidColorBrush db)
                    _value.Foreground = new SolidColorBrush(db.Color);
                return;
            }

            // 分段上色，让颜色沿弧走：低温段青绿，高温段橙红
            int n = Math.Max(4, (int)Math.Ceiling(sweep / 4.0));
            for (int i = 0; i < n; i++)
            {
                double a0 = StartAngle + sweep * i / n;
                double a1 = StartAngle + sweep * (i + 1) / n;
                double f = Math.Clamp((a0 - StartAngle) / SweepFull, 0, 1);
                Color c = Ramp(f);
                _arcLayer.Children.Add(Segment(a0 - 0.4, a1 + 0.4, c, Thickness + 8, 0.16));
                _arcLayer.Children.Add(Segment(a0 - 0.4, a1 + 0.4, c, Thickness, 1.0));
            }

            _value.Text = ((int)Math.Round(_val)).ToString();
            // 常态用主题主文字色（不用彩色），只有上 70°C 才转黄、上 85°C 才转红
            if (_val >= 85) _value.Foreground = new SolidColorBrush(Color.FromArgb(255, 0xF8, 0x71, 0x71));
            else if (_val >= 70) _value.Foreground = new SolidColorBrush(Color.FromArgb(255, 0xF5, 0xA5, 0x24));
            else if (Application.Current != null && Application.Current.Resources.TryGetValue("TextMain", out object tm) && tm is SolidColorBrush tmb)
                _value.Foreground = new SolidColorBrush(tmb.Color);
        }
    }
}

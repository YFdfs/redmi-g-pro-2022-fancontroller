using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Foundation;

namespace FanUi.Services
{
    /// <summary>
    /// 轻量动效：只做「进场淡入上浮」和「按压缩放」两件事，全部用 Storyboard，
    /// 不引入 Composition，出错就静默退化成无动画，避免影响主流程。
    /// </summary>
    public static class Motion
    {
        /// <summary>从下往上淡入。</summary>
        public static void FadeUp(FrameworkElement el, double delayMs = 0, double fromY = 12)
        {
            if (el == null) return;
            try
            {
                var tg = new TranslateTransform { Y = fromY };
                el.RenderTransform = tg;
                el.Opacity = 0;

                var sb = new Storyboard();

                var fade = new DoubleAnimation
                {
                    From = 0,
                    To = 1,
                    Duration = TimeSpan.FromMilliseconds(260),
                    BeginTime = TimeSpan.FromMilliseconds(delayMs),
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                };
                Storyboard.SetTarget(fade, el);
                Storyboard.SetTargetProperty(fade, "Opacity");

                var move = new DoubleAnimation
                {
                    From = fromY,
                    To = 0,
                    Duration = TimeSpan.FromMilliseconds(320),
                    BeginTime = TimeSpan.FromMilliseconds(delayMs),
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                };
                Storyboard.SetTarget(move, tg);
                Storyboard.SetTargetProperty(move, "Y");

                sb.Children.Add(fade);
                sb.Children.Add(move);
                // 动画放完把位移变换整套拆掉：留着一个 TranslateTransform，文字会以亚像素相位绘制而发虚。
                sb.Completed += (s, e2) =>
                {
                    try { el.Opacity = 1; el.RenderTransform = null; } catch { }
                };
                sb.Begin();
            }
            catch
            {
                try { el.Opacity = 1; } catch { }
            }
        }

        // 悬停/按压缩放一律走合成层（GPU），不碰 Width/Height、也不用定时器逐帧改 RenderTransform：
        // 父级 ScaleHost 本身带 RenderTransform，子元素每帧改变换会让整窗重新光栅化，最大化时直接卡死。
        public static void ScaleTo(FrameworkElement fe, float target, int ms)
        {
            ScaleTo2D(fe, target, target, ms);
        }

        public static void ScaleTo2D(FrameworkElement fe, float sx, float sy, int ms)
        {
            if (fe == null) return;
            try
            {
                var v = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(fe);
                if (v == null) return;
                var comp = v.Compositor;
                float w = (float)Math.Max(1.0, fe.ActualWidth);
                float h = (float)Math.Max(1.0, fe.ActualHeight);
                v.CenterPoint = new System.Numerics.Vector3(w / 2f, h / 2f, 0f);
                var a = comp.CreateVector3KeyFrameAnimation();
                a.InsertKeyFrame(1f, new System.Numerics.Vector3(sx, sy, 1f),
                    comp.CreateCubicBezierEasingFunction(new System.Numerics.Vector2(0.2f, 0f), new System.Numerics.Vector2(0.2f, 1f)));
                a.Duration = TimeSpan.FromMilliseconds(ms < 1 ? 1 : ms);
                v.StartAnimation("Scale", a);
            }
            catch { }
        }

        /// <summary>悬停放大（宽控件按「每边最多 8 DIP」自动收窄），移开回 1.0。</summary>
        public static void HoverScale(FrameworkElement fe, bool over)
        {
            if (fe == null) return;
            float target = 1f;
            if (over)
            {
                double w = fe.ActualWidth;
                const double maxGrow = 8.0;
                double cap = w > 1.0 ? 1.0 + (2.0 * maxGrow) / w : 1.045;
                target = (float)Math.Min(1.045, Math.Max(1.0, cap));
            }
            ScaleTo(fe, target, 140);
        }

        /// <summary>按下缩小、松开弹回。</summary>
        public static void PressScale(UIElement el, bool down)
        {
            if (el is FrameworkElement fe) ScaleTo(fe, down ? 0.94f : 1f, down ? 70 : 150);
        }

        private static double EaseOutBack(double k)
        {
            const double c1 = 1.70158, c3 = c1 + 1;
            double x = k - 1;
            return 1 + c3 * x * x * x + c1 * x * x;
        }


        internal static Action<string> Diag;
        /// <summary>整体淡入/淡出，结束后回调（用于主题切换的过渡）。</summary>
        public static void FadeTo(FrameworkElement el, double to, int ms, Action done)
        {
            if (el == null) { try { done?.Invoke(); } catch { } return; }
            try
            {
                var sb = new Storyboard();
                var a = new DoubleAnimation
                {
                    From = el.Opacity,
                    To = to,
                    Duration = TimeSpan.FromMilliseconds(ms),
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut }
                };
                Storyboard.SetTarget(a, el);
                Storyboard.SetTargetProperty(a, "Opacity");
                sb.Children.Add(a);
                sb.Completed += (s, e) => { try { done?.Invoke(); } catch { } };
                sb.Begin();
            }
            catch { try { el.Opacity = to; done?.Invoke(); } catch { } }
        }
    }
}

using System;
using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace FanUi.Services
{
    /// <summary>两套配色直接覆盖 Application.Resources，ThemeResource 会跟着刷新。</summary>
    public static class AppTheme
    {
        private static readonly (string Key, uint Dark, uint Light)[] Palette =
        {
            ("WindowBg",     0xFF0B0B0E, 0xFFF3F3F5),
            ("CardBg",       0xFF15151A, 0xFFFFFFFF),
            ("CardBorder",   0xFF2A2A31, 0xFFDCDCE2),
            ("TrackBg",      0xFF1B1B21, 0xFFE7E7EC),
            ("TextMain",     0xFFF2F2F5, 0xFF16161A),
            ("TextDim",      0xFF9B9BA5, 0xFF5C5C66),
            ("TextTitle",    0xFF7C7C88, 0xFF6E6E78),
            ("AccentMain",   0xFFFF1F4F, 0xFFD9143F),
            ("OnAccent",     0xFFFFFFFF, 0xFFFFFFFF),
            ("AccentHover",  0xFFFF5563, 0xFFE83A4C),
            ("AccentPress",  0xFFD8202F, 0xFFB8182A),
            ("AccentSoft",   0x33FF1F4F, 0x33D9143F),
            ("AccentSoftPress", 0x4DFF1F4F, 0x4DD9143F),
            ("AccentViolet", 0xFFFF7A59, 0xFFC94A22),
            ("WarnMain",     0xFFF5A524, 0xFFB45309),
            ("GoodMain",     0xFF34D399, 0xFF16A34A),
            ("SideBg",       0xFF101014, 0xFFEDEDF1),
            ("NavActiveBg",  0xFF281216, 0xFFF7DEE2),
        };

        public static void Apply(bool dark, string customAccentHex = null)
        {
            var res = Application.Current.Resources;
            foreach (var (key, d, l) in Palette)
            {
                uint c = dark ? d : l;
                var col = Color.FromArgb((byte)(c >> 24), (byte)(c >> 16), (byte)(c >> 8), (byte)c);
                // 就地改颜色：换画刷对象时，已经绑定上去的 ThemeResource 不会重新求值。
                if (res.TryGetValue(key, out object cur) && cur is SolidColorBrush b) b.Color = col;
                else res[key] = new SolidColorBrush(col);
            }

            // 选中态按钮会叠加浅色/深色底色，因此基础强调色按 7:1 校正，
            // 这样正常、悬停、按下三种状态仍保留至少 4.5:1；色块显示用户原色。
            if (TryParseHex(customAccentHex, out var picked))
            {
                var accent = dark ? LightenForDarkContrast(picked) : DarkenForWhiteContrast(picked);
                SetBrush(res, "AccentMain", accent);
                SetBrush(res, "AccentViolet", accent);
                SetBrush(res, "OnAccent", RelativeLuminance(accent) > 0.179
                    ? Color.FromArgb(255, 0, 0, 0)
                    : Color.FromArgb(255, 255, 255, 255));
                var hover = Mix(accent, Color.FromArgb(255, 255, 255, 255), dark ? 0.14 : 0.04);
                var press = Mix(accent, Color.FromArgb(255, 0, 0, 0), 0.16);
                SetBrush(res, "AccentHover", hover);
                SetBrush(res, "AccentPress", press);
                SetBrush(res, "AccentSoft", Color.FromArgb(0x33, accent.R, accent.G, accent.B));
                SetBrush(res, "AccentSoftPress", Color.FromArgb(0x4D, accent.R, accent.G, accent.B));
                // 左侧导航选中项的淡色底也要跟着强调色走（此前固定为玫红淡底，换色后仍是红色）。
                // 比例与选中按钮的 AccentTint 一致：浅色 12.5% 强调色混白，深色 12.8% 混卡片底。
                SetBrush(res, "NavActiveBg", Mix(accent,
                    dark ? Color.FromArgb(255, 0x15, 0x15, 0x1A) : Color.FromArgb(255, 255, 255, 255),
                    dark ? 0.128 : 0.125));
            }
        }

        public static bool TryParseHex(string value, out Color color)
        {
            color = default(Color);
            if (string.IsNullOrWhiteSpace(value)) return false;
            var text = value.Trim();
            if (text.StartsWith("#", StringComparison.Ordinal)) text = text.Substring(1);
            if (text.Length != 6 || !uint.TryParse(text, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint rgb))
                return false;
            color = Color.FromArgb(255, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
            return true;
        }

        private static void SetBrush(ResourceDictionary res, string key, Color color)
        {
            if (res.TryGetValue(key, out object cur) && cur is SolidColorBrush brush) brush.Color = color;
            else res[key] = new SolidColorBrush(color);
        }

        private static Color Mix(Color foreground, Color background, double amount)
        {
            amount = Math.Max(0, Math.Min(1, amount));
            return Color.FromArgb(255,
                (byte)Math.Round(background.R + (foreground.R - background.R) * amount),
                (byte)Math.Round(background.G + (foreground.G - background.G) * amount),
                (byte)Math.Round(background.B + (foreground.B - background.B) * amount));
        }

        private static Color DarkenForWhiteContrast(Color color)
        {
            var white = Color.FromArgb(255, 255, 255, 255);
            if (Contrast(color, white) >= 7.0) return color;
            // Mix(color, black, amount) is darkest at 0 and returns the original color at 1.
            // Find the largest amount that still meets the contrast target, so we darken only
            // as much as necessary instead of converging toward black.
            double low = 0, high = 1;
            var black = Color.FromArgb(255, 0, 0, 0);
            for (int i = 0; i < 18; i++)
            {
                double mid = (low + high) * 0.5;
                if (Contrast(Mix(color, black, mid), white) >= 7.0) low = mid;
                else high = mid;
            }
            return Mix(color, black, low);
        }

        private static Color LightenForDarkContrast(Color color)
        {
            var darkSurface = Color.FromArgb(255, 0x15, 0x15, 0x1A);
            if (Contrast(color, darkSurface) >= 7.0) return color;
            // Mix(color, white, amount) is brightest at 0 and returns the original at 1.
            // Find the largest original-color fraction that still meets the target.
            double low = 0, high = 1;
            var white = Color.FromArgb(255, 255, 255, 255);
            for (int i = 0; i < 18; i++)
            {
                double mid = (low + high) * 0.5;
                if (Contrast(Mix(color, white, mid), darkSurface) >= 7.0) low = mid;
                else high = mid;
            }
            return Mix(color, white, low);
        }

        private static double Contrast(Color a, Color b)
        {
            double la = RelativeLuminance(a), lb = RelativeLuminance(b);
            return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
        }

        private static double RelativeLuminance(Color color)
        {
            double r = Linear(color.R / 255.0), g = Linear(color.G / 255.0), b = Linear(color.B / 255.0);
            return 0.2126 * r + 0.7152 * g + 0.0722 * b;
        }

        private static double Linear(double value)
            => value <= 0.04045 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);
    }
}

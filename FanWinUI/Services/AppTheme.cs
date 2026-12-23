using System;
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
            ("AccentMain",   0xFFFF2D3D, 0xFFD91F33),
            ("OnAccent",     0xFFFFFFFF, 0xFFFFFFFF),
            ("AccentViolet", 0xFFFF7A59, 0xFFC94A22),
            ("WarnMain",     0xFFF5A524, 0xFFB45309),
            ("GoodMain",     0xFF34D399, 0xFF16A34A),
            ("SideBg",       0xFF101014, 0xFFEDEDF1),
            ("NavActiveBg",  0xFF281216, 0xFFF7DEE2),
        };

        public static void Apply(bool dark)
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
        }
    }
}

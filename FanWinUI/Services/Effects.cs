using System;
using System.Collections.Generic;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using System.Numerics;

namespace FanUi.Services
{
    /// <summary>
    /// 纯观感补强：卡片投影（ThemeShadow）。
    /// 全部 try/catch 吞掉，出问题就当没加，绝不影响控制逻辑。
    /// </summary>
    public static class Effects
    {
        // ---------------------------------------------------------------- 卡片投影
        /// <summary>给卡片加一层真实投影。Z 轴抬起一点，ThemeShadow 才有高度感。</summary>
        public static void CardShadows(params FrameworkElement[] cards)
        {
            foreach (var c in cards)
            {
                if (c == null) continue;
                try
                {
                    c.Shadow = new ThemeShadow();
                    c.Translation = new Vector3(0f, 0f, 20f);
                }
                catch { }
            }
        }

    }
}
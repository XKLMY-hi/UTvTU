using System;
using Avalonia;
using OpenUtau.Core.Ustx;
using OpenUtau.App.Controls;

namespace OpenUtau.App.Controls {
    /// <summary>
    /// **卷帘几何的单一来源**（W38 抽取第一步）。
    ///
    /// 背景：欢迎页要放"一小节真实演唱 + 音高线 + 音符块"的缩略，且要求**与卷帘同源**
    /// （同一套几何 / 同一批画笔），否则两处会各画一套、慢慢漂移。
    ///
    /// 抽取原则（**只挪公式 + 调用，不碰交互状态**）：`NotesCanvas` 是 834 行的交互控件
    /// （命中测试、hover 计时器、播放高亮/回弹、订阅），整块抽取风险与收益不匹配；
    /// 因此这里只搬**纯几何常量与纯函数**——它们没有状态、可单独断言。
    ///
    /// 画笔不在本类：直接复用 <c>ThemeManager</c> 的同一批 public static 字段
    /// （`AccentBrush1`/`AccentBrush2`/`AccentPen3`/`FinalPitchPen`/`BarNumberPen`），
    /// 由契约用例断言"两处引用的是同一对象"。
    /// </summary>
    public static class NotesGeometry {
        /// <summary>音符体的圆角（卷帘绘制音符时用的值；欢迎页缩略必须同值）。</summary>
        public const double NoteBodyCornerRadius = 2;

        /// <summary>
        /// 音符体矩形：由 <c>NotesViewModel.TickToneToPoint</c> / <c>TickToneToSize</c> 得到
        /// 左上角与尺寸后，按卷帘既有口径**内缩**（右 1 / 下 2、左上各 +1、Y 取整）。
        ///
        /// ⚠ 数值必须与抽取前逐字一致（历史行为），改动等于改卷帘观感。
        /// </summary>
        public static Rect NoteBodyRect(Point leftTop, Size size, double yOffset = 0) {
            Point lt = leftTop.WithX(leftTop.X + 1).WithY(System.Math.Round(leftTop.Y + 1));
            Size sz = size.WithWidth(size.Width - 1).WithHeight(System.Math.Floor(size.Height - 2));
            return new Rect(lt, new Point(lt.X + sz.Width, lt.Y + sz.Height));
        }

        // Share positions between pointer hit testing and painting. Two handles
        // stay individually reachable even on a note whose ramps meet.
        internal static (Point Attack, Point Release) FadeHandles(Rect body, int length, NotePerformance playing) {
            double a = Math.Min(length, playing.FadeInTicks);
            double b = Math.Min(length, playing.FadeOutTicks);
            double scale = (body.Width - 2) / Math.Max(1, Math.Max(length, a + b));
            double x1 = Math.Max(body.Left + 3, body.Left + 1 + a * scale);
            double x2 = Math.Min(body.Right - 3, body.Right - 1 - b * scale);
            if (x2 - x1 < 10) {
                x1 = Math.Clamp((x1 + x2) / 2 - 5, body.Left + 3, body.Right - 13);
                x2 = x1 + 10;
            }
            return (new Point(x1, body.Top + 2), new Point(x2, body.Top + 2));
        }

        internal static bool CanShowHandles(Size size) => size.Width >= 28 && size.Height >= 12;

        // The 1px outline lies just outside the solid note. A unison still
        // shows the reference along both edges without covering its lyric.
        public static Rect ReferenceRect(Point leftTop, Size size) =>
            new Rect(leftTop.X + .5, System.Math.Round(leftTop.Y) + .5,
                System.Math.Max(1, size.Width), System.Math.Max(1, System.Math.Floor(size.Height) - 1));

        /// <summary>
        /// 波形取样的纵坐标口径 —— 复用 <see cref="WaveformImage"/> 的同一个静态函数
        /// （0.5 为中线、峰值 ±0.5 满幅），保证欢迎页与卷帘的波形"同一把尺"。
        /// </summary>
        public static double WaveformY(float sample) => WaveformImage.NormalizePeak(sample);
    }
}

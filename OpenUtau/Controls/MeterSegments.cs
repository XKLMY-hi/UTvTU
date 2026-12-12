using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace OpenUtau.App.Controls;

// 静态遮罩独立于实时电平，仅在尺寸变化时重绘。
public sealed class MeterSegments : Control {
    private static readonly IBrush Gap = new SolidColorBrush(Color.FromArgb(128, 0, 0, 0));

    public override void Render(DrawingContext context) {
        for (double y = Bounds.Height - 9; y >= 0; y -= 9) {
            context.FillRectangle(Gap, new Rect(0, y, Bounds.Width, 3));
        }
    }
}

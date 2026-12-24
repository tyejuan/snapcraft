using System.Windows;
using System.Windows.Media;

namespace SnapCraft.Models;

public enum AnnotationTool
{
    None,
    Rectangle,
    Ellipse,
    Arrow,
    Brush,
    Highlighter,
    Mosaic,
    Blur,
    Number,
    Text
}

public abstract class AnnotationItem
{
    public System.Windows.Media.Color StrokeColor { get; set; } = Colors.Red;
    public double StrokeThickness { get; set; } = 3.0;
}

public sealed class RectAnnotation : AnnotationItem
{
    public Rect Bounds { get; set; } // In physical pixels relative to virtual screen origin
}

public sealed class EllipseAnnotation : AnnotationItem
{
    public Rect Bounds { get; set; }
}

public sealed class ArrowAnnotation : AnnotationItem
{
    public System.Windows.Point Start { get; set; }
    public System.Windows.Point End { get; set; }
}

public sealed class BrushAnnotation : AnnotationItem
{
    public List<System.Windows.Point> Points { get; } = [];
}

public sealed class HighlighterAnnotation : AnnotationItem
{
    public List<System.Windows.Point> Points { get; } = [];
}

public sealed class MosaicAnnotation : AnnotationItem
{
    public List<System.Windows.Point> Points { get; } = [];
    public int BlockSize { get; set; } = 12;
    public double Radius { get; set; } = 16;
}

public sealed class BlurAnnotation : AnnotationItem
{
    public Rect Bounds { get; set; }
    public int BlurRadius { get; set; } = 10;
}

public sealed class NumberAnnotation : AnnotationItem
{
    public System.Windows.Point Center { get; set; }
    public int Number { get; set; } = 1;
    public double Radius { get; set; } = 14;
}

public sealed class TextAnnotation : AnnotationItem
{
    public System.Windows.Point Position { get; set; }
    public string Text { get; set; } = string.Empty;
    public double FontSize { get; set; } = 20;
}

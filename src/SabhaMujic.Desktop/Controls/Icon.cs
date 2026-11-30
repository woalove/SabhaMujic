using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;

namespace SabhaMujic.Desktop.Controls;

/// <summary>
/// A vector icon from Themes/Icons.xaml: <c>&lt;c:Icon Kind="PlayNext" Size="18" /&gt;</c>. Draws the
/// <c>Icon.&lt;Kind&gt;</c> geometry as an outline (round caps and joins, <see cref="StrokeThickness"/> on the 24×24 grid)
/// and the optional <c>Icon.&lt;Kind&gt;.Fill</c> geometry solid, both in <see cref="Foreground"/>, which is inherited
/// like text colour, so an icon inside a button follows the button's hover, disabled and theme colours.
/// Icons are decorative: the button that holds one carries the accessible name (AutomationProperties.Name).
/// Rendered directly (no template, no font), so it costs little in long virtualized lists and looks the same on every
/// Windows version.
/// </summary>
public sealed class Icon : FrameworkElement
{
    public static readonly DependencyProperty KindProperty = DependencyProperty.Register(
        nameof(Kind), typeof(string), typeof(Icon),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, (d, _) => ((Icon)d).ResetGeometry()));

    public static readonly DependencyProperty SizeProperty = DependencyProperty.Register(
        nameof(Size), typeof(double), typeof(Icon),
        new FrameworkPropertyMetadata(20d, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty StrokeThicknessProperty = DependencyProperty.Register(
        nameof(StrokeThickness), typeof(double), typeof(Icon),
        new FrameworkPropertyMetadata(1.75d, FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>Same property as <c>Control.Foreground</c> / <c>TextElement.Foreground</c>, so it is inherited.</summary>
    public static readonly DependencyProperty ForegroundProperty = TextElement.ForegroundProperty.AddOwner(
        typeof(Icon),
        new FrameworkPropertyMetadata(SystemColors.ControlTextBrush, FrameworkPropertyMetadataOptions.Inherits | FrameworkPropertyMetadataOptions.AffectsRender));

    private Geometry? _stroke;
    private Geometry? _fill;
    private bool _resolved;

    static Icon()
    {
        SnapsToDevicePixelsProperty.OverrideMetadata(typeof(Icon), new FrameworkPropertyMetadata(false));
        FocusableProperty.OverrideMetadata(typeof(Icon), new FrameworkPropertyMetadata(false));
    }

    /// <summary>The icon's name in Themes/Icons.xaml (without the "Icon." prefix), e.g. "Trash".</summary>
    public string? Kind
    {
        get => (string?)GetValue(KindProperty);
        set => SetValue(KindProperty, value);
    }

    /// <summary>Width and height in device-independent pixels (the 24×24 grid is scaled to it).</summary>
    public double Size
    {
        get => (double)GetValue(SizeProperty);
        set => SetValue(SizeProperty, value);
    }

    /// <summary>Outline width on the 24×24 grid (scaled with <see cref="Size"/>). Default 1.75, like the phone.</summary>
    public double StrokeThickness
    {
        get => (double)GetValue(StrokeThicknessProperty);
        set => SetValue(StrokeThicknessProperty, value);
    }

    public Brush? Foreground
    {
        get => (Brush?)GetValue(ForegroundProperty);
        set => SetValue(ForegroundProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize) => new(Size, Size);

    protected override Size ArrangeOverride(Size finalSize) => new(Size, Size);

    protected override void OnRender(DrawingContext drawingContext)
    {
        ArgumentNullException.ThrowIfNull(drawingContext);
        if (!_resolved)
        {
            Resolve();
        }

        if ((_stroke is null && _fill is null) || Foreground is not { } brush)
        {
            return;
        }

        var scale = Size / 24d;
        drawingContext.PushTransform(new ScaleTransform(scale, scale));
        if (_stroke is not null)
        {
            var pen = new Pen(brush, StrokeThickness)
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round,
                DashCap = PenLineCap.Round,
                LineJoin = PenLineJoin.Round,
            };
            pen.Freeze();
            drawingContext.DrawGeometry(null, pen, _stroke);
        }

        if (_fill is not null)
        {
            drawingContext.DrawGeometry(brush, null, _fill);
        }

        drawingContext.Pop();
    }

    private void ResetGeometry()
    {
        _resolved = false;
        _stroke = _fill = null;
    }

    private void Resolve()
    {
        _resolved = true;
        if (string.IsNullOrEmpty(Kind))
        {
            return;
        }

        _stroke = TryFindResource("Icon." + Kind) as Geometry;
        _fill = TryFindResource("Icon." + Kind + ".Fill") as Geometry;
    }
}

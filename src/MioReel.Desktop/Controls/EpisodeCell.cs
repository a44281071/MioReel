using System.Globalization;
using Avalonia;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace MioReel.Desktop.Controls;

/// <summary>
/// 分集列表的轻量单元格。直接绘制圆角按钮和文字，
/// 避免每行虚拟化时创建 5 个完整 Button 模板造成遥控焦点移动卡顿。
/// </summary>
public sealed class EpisodeCell : TvActionControl
{
    private const double Radius = 8;

    private static readonly IBrush DefaultBackground = new SolidColorBrush(Color.Parse("#171D29"));
    private static readonly IBrush CurrentBackground = new SolidColorBrush(Color.Parse("#FB7185"));
    private static readonly IBrush DefaultBorder = new SolidColorBrush(Color.Parse("#2A3346"));
    private static readonly IBrush CurrentBorder = new SolidColorBrush(Color.Parse("#FDA4AF"));
    private static readonly IBrush FocusBorder = new SolidColorBrush(Color.Parse("#F8FAFC"));
    private static readonly IBrush DefaultText = new SolidColorBrush(Color.Parse("#F8FAFC"));
    private static readonly IBrush CurrentText = new SolidColorBrush(Color.Parse("#160A0E"));

    private FormattedText? _text;

    public EpisodeCell()
    {
        Width = 58;
        Height = 44;
        LabelProperty.Changed.AddClassHandler<EpisodeCell>((cell, _) => cell.RebuildText());
        IsCurrentProperty.Changed.AddClassHandler<EpisodeCell>((cell, _) => cell.RebuildText());
    }

    public static readonly StyledProperty<string?> LabelProperty =
        AvaloniaProperty.Register<EpisodeCell, string?>(nameof(Label));

    public static readonly StyledProperty<bool> IsCurrentProperty =
        AvaloniaProperty.Register<EpisodeCell, bool>(nameof(IsCurrent));

    public string? Label
    {
        get => GetValue(LabelProperty);
        set => SetValue(LabelProperty, value);
    }

    public bool IsCurrent
    {
        get => GetValue(IsCurrentProperty);
        set => SetValue(IsCurrentProperty, value);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        RebuildText();
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);

        var bounds = new Rect(Bounds.Size);
        if (bounds.Width <= 0 || bounds.Height <= 0)
            return;

        var current = IsCurrent;
        var focused = IsFocused;
        var border = focused ? FocusBorder : current ? CurrentBorder : DefaultBorder;
        var borderThickness = focused ? 3.0 : 1.0;
        var inset = borderThickness / 2;
        var shape = new RoundedRect(
            new Rect(inset, inset, Math.Max(0, bounds.Width - borderThickness), Math.Max(0, bounds.Height - borderThickness)),
            Radius);

        context.DrawRectangle(
            current ? CurrentBackground : DefaultBackground,
            new Pen(border, borderThickness),
            shape);

        if (_text is not null)
        {
            context.DrawText(
                _text,
                new Point(
                    (bounds.Width - _text.Width) / 2,
                    (bounds.Height - _text.Height) / 2));
        }
    }

    private void RebuildText()
    {
        var family = TextElement.GetFontFamily(this) ?? FontFamily.Default;
        _text = new FormattedText(
            Label ?? string.Empty,
            CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            new Typeface(family, FontStyle.Normal, FontWeight.Medium),
            16,
            IsCurrent ? CurrentText : DefaultText);
        InvalidateVisual();
    }
}

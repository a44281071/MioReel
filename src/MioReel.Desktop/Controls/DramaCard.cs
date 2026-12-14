using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MioReel.Desktop.ViewModels;

namespace MioReel.Desktop.Controls;

/// <summary>
/// 首页轻量卡片。封面、状态、标题和焦点框全部直接绘制，
/// 不再为每张卡片创建 Button/UserControl/多个 Border/TextBlock。
/// 电视端虚拟化列表每次滚动都可能新建一整行，减少视觉树节点能显著降低卡顿。
/// </summary>
public sealed class DramaCard : TvActionControl
{
    private const double CardWidth = 118;
    private const double CardHeight = 172;
    private const double CoverWidth = 105;
    private const double CoverHeight = 140;
    private const double CoverRadius = 8;
    private const double CardRadius = 12;
    private const double TitleGap = 4;
    private const double StatusHeight = 20;
    private const double PixelsPerSecond = 34;
    private const long StartHoldMs = 650;
    private const long EndHoldMs = 850;

    private static readonly IBrush FocusBackground = new SolidColorBrush(Color.Parse("#1E283A"));
    private static readonly IBrush StatusBackground = new SolidColorBrush(Color.Parse("#B0000000"));
    private static readonly IBrush TitleBrush = Brushes.White;
    private static readonly IBrush StatusBrush = new SolidColorBrush(Color.Parse("#E2E8F0"));
    private static readonly IPen CoverBorderPen = new Pen(new SolidColorBrush(Color.Parse("#22FFFFFF")), 1);
    private static readonly IPen FocusPen = new Pen(new SolidColorBrush(Color.Parse("#FB7185")), 3);

    private readonly DispatcherTimer _marqueeTimer;
    private IBrush _fallbackBrush = new SolidColorBrush(Color.Parse("#141622"));
    private FormattedText? _titleText;
    private FormattedText? _statusText;
    private Bitmap? _cover;
    private string? _coverUrl;
    private int _coverVersion;
    private double _titleOffset;
    private int _direction = 1;
    private long _heldUntilMs;
    private long _lastTickMs;
    private bool _marqueeRunning;

    public DramaCard()
    {
        Width = CardWidth;
        Height = CardHeight;

        _marqueeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
        _marqueeTimer.Tick += OnMarqueeTick;

        DataContextChanged += (_, _) => SyncFromDataContext();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        SyncFromDataContext();
        if (IsFocused)
            StartMarquee();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        StopMarquee();
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnFocusChanged(bool focused)
    {
        base.OnFocusChanged(focused);
        if (focused)
            StartMarquee();
        else
            StopMarquee();
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);

        var bounds = new Rect(Bounds.Size);
        if (bounds.Width <= 0 || bounds.Height <= 0)
            return;

        var cardRect = new Rect(1.5, 1.5, Math.Max(0, bounds.Width - 3), Math.Max(0, bounds.Height - 3));
        var cardShape = new RoundedRect(cardRect, CardRadius);
        if (IsFocused)
            context.DrawRectangle(FocusBackground, null, cardShape);

        var coverRect = new Rect((bounds.Width - CoverWidth) / 2, 4, CoverWidth, CoverHeight);
        var coverShape = new RoundedRect(coverRect, CoverRadius);
        context.DrawRectangle(_fallbackBrush, null, coverShape);

        if (_cover is not null)
        {
            using (context.PushClip(coverShape))
                context.DrawImage(_cover, GetCoverSourceRect(_cover, coverRect), coverRect);
        }

        var statusRect = new Rect(coverRect.X, coverRect.Bottom - StatusHeight, CoverWidth, StatusHeight);
        using (context.PushClip(coverShape))
            context.DrawRectangle(StatusBackground, null, statusRect);
        if (_statusText is not null)
        {
            context.DrawText(
                _statusText,
                new Point(coverRect.X + 5, statusRect.Y + (StatusHeight - _statusText.Height) / 2));
        }

        context.DrawRectangle(null, CoverBorderPen, coverShape);

        var titleRect = new Rect(
            coverRect.X,
            coverRect.Bottom + TitleGap,
            CoverWidth,
            Math.Max(0, bounds.Height - coverRect.Bottom - TitleGap - 2));
        if (_titleText is not null && titleRect.Height > 0)
        {
            using (context.PushClip(titleRect))
            {
                context.DrawText(
                    _titleText,
                    new Point(
                        titleRect.X - _titleOffset,
                        titleRect.Y + Math.Max(0, (titleRect.Height - _titleText.Height) / 2)));
            }
        }

        if (IsFocused)
            context.DrawRectangle(null, FocusPen, cardShape);
    }

    private static Rect GetCoverSourceRect(Bitmap bitmap, Rect destination)
    {
        var pixelWidth = (double)bitmap.PixelSize.Width;
        var pixelHeight = (double)bitmap.PixelSize.Height;
        if (pixelWidth <= 0 || pixelHeight <= 0)
            return new Rect(0, 0, 1, 1);

        var scale = Math.Max(destination.Width / pixelWidth, destination.Height / pixelHeight);
        var sourceWidth = Math.Min(pixelWidth, destination.Width / scale);
        var sourceHeight = Math.Min(pixelHeight, destination.Height / scale);
        return new Rect(
            Math.Max(0, (pixelWidth - sourceWidth) / 2),
            Math.Max(0, (pixelHeight - sourceHeight) / 2),
            sourceWidth,
            sourceHeight);
    }

    private void SyncFromDataContext()
    {
        var card = DataContext as DramaCardViewModel;
        if (card is null)
        {
            _titleText = null;
            _statusText = null;
            _coverUrl = null;
            _cover = null;
            _coverVersion++;
            _fallbackBrush = new SolidColorBrush(Color.Parse("#141622"));
            StopMarquee();
            InvalidateVisual();
            return;
        }

        RebuildTexts();
        _fallbackBrush = BuildFallbackBrush(card);
        SyncCover(card.Drama.CoverUrl);
        InvalidateVisual();
    }

    private void RebuildTexts()
    {
        var card = DataContext as DramaCardViewModel;
        if (card is null)
            return;

        var family = TextElement.GetFontFamily(this) ?? FontFamily.Default;
        var culture = CultureInfo.CurrentUICulture;
        _titleText = new FormattedText(
            card.Title,
            culture,
            FlowDirection.LeftToRight,
            new Typeface(family, FontStyle.Normal, FontWeight.SemiBold),
            15,
            TitleBrush);
        _statusText = new FormattedText(
            card.StatusLabel,
            culture,
            FlowDirection.LeftToRight,
            new Typeface(family, FontStyle.Normal, FontWeight.Normal),
            10,
            StatusBrush)
        {
            MaxTextWidth = CoverWidth - 10,
            Trimming = TextTrimming.CharacterEllipsis
        };

        if (IsFocused)
        {
            StopMarquee();
            StartMarquee();
        }
    }

    private static IBrush BuildFallbackBrush(DramaCardViewModel card)
    {
        var primary = Color.TryParse(card.Drama.AccentPrimaryHex, out var c1)
            ? c1
            : Color.Parse("#BE123C");
        var secondary = Color.TryParse(card.Drama.AccentSecondaryHex, out var c2)
            ? c2
            : Color.Parse("#F59E0B");

        return new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
            GradientStops =
            [
                new GradientStop(Color.FromArgb(230, primary.R, primary.G, primary.B), 0),
                new GradientStop(Color.Parse("#11131D"), 0.56),
                new GradientStop(Color.FromArgb(215, secondary.R, secondary.G, secondary.B), 1)
            ]
        };
    }

    private void SyncCover(string? url)
    {
        if (string.Equals(_coverUrl, url, StringComparison.Ordinal) && _cover is not null)
            return;

        _coverUrl = url;
        _cover = null;
        _coverVersion++;
        if (string.IsNullOrWhiteSpace(url))
        {
            InvalidateVisual();
            return;
        }

        if (CoverImageCache.TryGetCached(url, out var cached) && cached is not null)
        {
            _cover = cached;
            InvalidateVisual();
            return;
        }

        _ = LoadCoverAsync(url, _coverVersion);
    }

    private async Task LoadCoverAsync(string url, int version)
    {
        var bitmap = await CoverImageCache.LoadAsync(url);
        if (bitmap is null
            || version != _coverVersion
            || !string.Equals(_coverUrl, url, StringComparison.Ordinal))
            return;

        _cover = bitmap;
        InvalidateVisual();
    }

    private double TitleOverflow => _titleText is null
        ? 0
        : Math.Max(0, _titleText.Width - CoverWidth);

    private void StartMarquee()
    {
        if (!IsFocused || TitleOverflow <= 0.5)
        {
            StopMarquee();
            return;
        }

        _titleOffset = 0;
        _direction = 1;
        _lastTickMs = Environment.TickCount64;
        _heldUntilMs = _lastTickMs + StartHoldMs;
        _marqueeRunning = true;
        _marqueeTimer.Start();
        InvalidateVisual();
    }

    private void StopMarquee()
    {
        _marqueeTimer.Stop();
        _marqueeRunning = false;
        _titleOffset = 0;
        _direction = 1;
        InvalidateVisual();
    }

    private void OnMarqueeTick(object? sender, EventArgs e)
    {
        if (!_marqueeRunning || !IsFocused || !IsEffectivelyVisible)
        {
            StopMarquee();
            return;
        }

        var overflow = TitleOverflow;
        if (overflow <= 0.5)
        {
            StopMarquee();
            return;
        }

        var now = Environment.TickCount64;
        if (now < _heldUntilMs)
        {
            _lastTickMs = now;
            return;
        }

        var elapsed = Math.Clamp((now - _lastTickMs) / 1000.0, 0, 0.2);
        _lastTickMs = now;
        _titleOffset += _direction * PixelsPerSecond * elapsed;

        if (_titleOffset >= overflow)
        {
            _titleOffset = overflow;
            _direction = -1;
            _heldUntilMs = now + EndHoldMs;
        }
        else if (_titleOffset <= 0)
        {
            _titleOffset = 0;
            _direction = 1;
            _heldUntilMs = now + StartHoldMs;
        }

        InvalidateVisual();
    }
}

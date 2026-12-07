using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace MioReel.Desktop.Controls;

/// <summary>
/// 单行标题容器：子元素按完整文本宽度测量，超出宽度时在宿主按钮获得焦点后
/// 来回滚动，让电视用户能看到被截断的完整视频名。其余时间保持左对齐静止。
/// </summary>
public sealed class MarqueeText : Decorator
{
    private const double PixelsPerSecond = 34;
    private const long StartHoldMs = 650;
    private const long EndHoldMs = 850;

    private readonly DispatcherTimer _timer;
    private readonly TranslateTransform _transform = new();
    private Avalonia.Controls.Button? _host;
    private double _textWidth;
    private double _viewportWidth;
    private double _overflow;
    private double _offset;
    private int _direction = 1;
    private long _heldUntilMs;
    private long _lastTickMs;
    private bool _isRunning;

    public MarqueeText()
    {
        ClipToBounds = true;
        Focusable = false;
        IsHitTestVisible = false;

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
        _timer.Tick += OnTick;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);

        _host = this.FindAncestorOfType<Avalonia.Controls.Button>();
        if (_host is null)
            return;

        _host.GotFocus += OnHostGotFocus;
        _host.LostFocus += OnHostLostFocus;
        if (_host.IsFocused)
            StartMarquee();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (_host is not null)
        {
            _host.GotFocus -= OnHostGotFocus;
            _host.LostFocus -= OnHostLostFocus;
            _host = null;
        }

        StopMarquee();
        base.OnDetachedFromVisualTree(e);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (Child is null)
            return default;

        // 用无限宽度测量，拿到标题的完整自然宽度；控件自身仍按可用宽度裁剪。
        Child.Measure(new Size(double.PositiveInfinity, availableSize.Height));
        _textWidth = Child.DesiredSize.Width;
        var height = Child.DesiredSize.Height;
        var width = double.IsInfinity(availableSize.Width)
            ? _textWidth
            : Math.Min(_textWidth, availableSize.Width);
        return new Size(width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (Child is null)
            return finalSize;

        _viewportWidth = finalSize.Width;
        _textWidth = Child.DesiredSize.Width;
        UpdateOverflow();

        var childWidth = Math.Max(_textWidth, finalSize.Width);
        Child.Arrange(new Rect(0, 0, childWidth, finalSize.Height));
        Child.RenderTransform = _transform;
        ApplyTransform();

        if (_host?.IsFocused == true && _overflow > 0 && !_isRunning)
            StartMarquee();

        return finalSize;
    }

    private void OnHostGotFocus(object? sender, Avalonia.Input.FocusChangedEventArgs e)
        => StartMarquee();

    private void OnHostLostFocus(object? sender, Avalonia.Input.FocusChangedEventArgs e)
        => StopMarquee();

    private void StartMarquee()
    {
        UpdateOverflow();
        if (_overflow <= 0.5)
        {
            StopMarquee();
            return;
        }

        _offset = 0;
        _direction = 1;
        _lastTickMs = Environment.TickCount64;
        _heldUntilMs = _lastTickMs + StartHoldMs;
        _isRunning = true;
        ApplyTransform();
        _timer.Start();
    }

    private void StopMarquee()
    {
        _timer.Stop();
        _isRunning = false;
        _offset = 0;
        _direction = 1;
        ApplyTransform();
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (!_isRunning || Child is null || !IsEffectivelyVisible)
        {
            StopMarquee();
            return;
        }

        UpdateOverflow();
        if (_overflow <= 0.5)
        {
            StopMarquee();
            return;
        }

        var now = Environment.TickCount64;
        if (now < _heldUntilMs)
            return;

        var elapsed = Math.Clamp((now - _lastTickMs) / 1000.0, 0, 0.2);
        _lastTickMs = now;
        _offset += _direction * PixelsPerSecond * elapsed;

        if (_offset >= _overflow)
        {
            _offset = _overflow;
            _direction = -1;
            _heldUntilMs = now + EndHoldMs;
        }
        else if (_offset <= 0)
        {
            _offset = 0;
            _direction = 1;
            _heldUntilMs = now + StartHoldMs;
        }

        ApplyTransform();
    }

    private void UpdateOverflow()
    {
        _overflow = Math.Max(0, _textWidth - _viewportWidth);
        if (_overflow <= 0.5)
        {
            _offset = 0;
            _direction = 1;
        }
        else if (_offset > _overflow)
        {
            _offset = _overflow;
        }
    }

    private void ApplyTransform()
    {
        _transform.X = -_offset;
        _transform.Y = 0;
    }
}
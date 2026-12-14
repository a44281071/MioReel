using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;

namespace MioReel.Desktop.Controls;

/// <summary>
/// 轻量可聚焦动作控件。电视列表中的卡片/集数如果继续使用 Button，
/// 每次虚拟化新建一行都要实例化完整的 Button 模板和样式，低端设备上
/// 会出现一按方向键就卡顿的问题。这里只保留焦点、命令和指针/确认键处理。
/// </summary>
public abstract class TvActionControl : Control
{
    public static readonly StyledProperty<ICommand?> CommandProperty =
        AvaloniaProperty.Register<TvActionControl, ICommand?>(nameof(Command));

    public static readonly StyledProperty<object?> CommandParameterProperty =
        AvaloniaProperty.Register<TvActionControl, object?>(nameof(CommandParameter));

    protected TvActionControl()
    {
        Focusable = true;
        FocusAdorner = null;
        ClipToBounds = true;
        Cursor = new Cursor(StandardCursorType.Hand);

        GotFocus += (_, _) => OnFocusChanged(true);
        LostFocus += (_, _) => OnFocusChanged(false);
    }

    public ICommand? Command
    {
        get => GetValue(CommandProperty);
        set => SetValue(CommandProperty, value);
    }

    public object? CommandParameter
    {
        get => GetValue(CommandParameterProperty);
        set => SetValue(CommandParameterProperty, value);
    }

    protected virtual void OnFocusChanged(bool focused)
    {
        InvalidateVisual();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key is Key.Enter or Key.Space)
        {
            ExecuteCommand();
            e.Handled = true;
            return;
        }

        base.OnKeyDown(e);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            ExecuteCommand();
            e.Handled = true;
        }
    }

    protected void ExecuteCommand()
    {
        var command = Command;
        if (command?.CanExecute(CommandParameter) == true)
            command.Execute(CommandParameter);
    }
}

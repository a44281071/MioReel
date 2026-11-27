using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.OS;
using Android.Util;
using Android.Views;
using Android.Widget;
using Avalonia.Android;
using MioReel.Desktop.Views;

namespace MioReel.Desktop;

[Activity(
    Label = "妙妙短剧 TV",
    MainLauncher = true,
    Exported = true,
    Theme = "@style/MioReelTvTheme",
    ScreenOrientation = ScreenOrientation.Landscape,
    LaunchMode = LaunchMode.SingleTask,
    ConfigurationChanges = ConfigChanges.Orientation
        | ConfigChanges.ScreenSize
        | ConfigChanges.SmallestScreenSize
        | ConfigChanges.ScreenLayout
        | ConfigChanges.UiMode
        | ConfigChanges.Density
        | ConfigChanges.Keyboard
        | ConfigChanges.KeyboardHidden)]
[IntentFilter(
    new[] { Intent.ActionMain },
    Categories = new[] { Intent.CategoryLauncher, "android.intent.category.LEANBACK_LAUNCHER" })]
public class MainActivity : AvaloniaMainActivity
{
    public static MainActivity? Current { get; private set; }

    private View? _splashOverlay;

    /// <summary>Raised for hardware/remote keys before the Avalonia view sees them.</summary>
    public static event Func<KeyEvent?, bool>? KeyDispatched;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        Current = this;
        base.OnCreate(savedInstanceState);

        ShowSplashOverlay();

        Window?.AddFlags(WindowManagerFlags.Fullscreen | WindowManagerFlags.KeepScreenOn);
        ApplyImmersiveMode();

        BackRequested += (_, e) =>
        {
            if (AndroidMainView.Current?.HandleBack() == true)
                e.Handled = true;
        };
    }

    protected override void OnResume()
    {
        base.OnResume();
        ApplyImmersiveMode();
        AndroidMainView.Current?.OnHostResumed();
    }

    protected override void OnPause()
    {
        AndroidMainView.Current?.OnHostPaused();
        base.OnPause();
    }

    protected override void OnDestroy()
    {
        if (ReferenceEquals(Current, this))
            Current = null;
        base.OnDestroy();
    }

    public override bool DispatchKeyEvent(KeyEvent? e)
    {
        if (e is { Action: KeyEventActions.Down } && KeyDispatched?.Invoke(e) == true)
            return true;

        return base.DispatchKeyEvent(e);
    }

    /// <summary>
    /// 在 Avalonia 首帧渲染出来之前盖一层原生启动画面。
    /// Avalonia 的 SurfaceView 在首帧前是黑的，冷启动在低端电视上尤其明显。
    /// </summary>
    private void ShowSplashOverlay()
    {
        if (_splashOverlay is not null)
            return;

        var content = FindViewById<FrameLayout>(Android.Resource.Id.Content);
        if (content is null)
            return;

        var density = Resources?.DisplayMetrics?.Density ?? 1f;
        var overlay = new FrameLayout(this);
        overlay.SetBackgroundColor(Color.ParseColor("#0B0D12"));

        var stack = new LinearLayout(this) { Orientation = Orientation.Vertical };
        stack.SetGravity(GravityFlags.CenterHorizontal | GravityFlags.CenterVertical);

        var logo = new ImageView(this);
        logo.SetImageResource(MioReel.Desktop.Resource.Drawable.icon);
        var logoSize = (int)(112 * density);
        stack.AddView(logo, new LinearLayout.LayoutParams(logoSize, logoSize));

        var title = new TextView(this) { Text = "妙妙短剧" };
        title.SetTextColor(Color.ParseColor("#F8FAFC"));
        title.SetTextSize(ComplexUnitType.Sp, 24);
        title.SetTypeface(null, TypefaceStyle.Bold);
        title.Gravity = GravityFlags.Center;
        stack.AddView(title, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent,
            ViewGroup.LayoutParams.WrapContent)
        {
            TopMargin = (int)(16 * density)
        });

        var stackParams = new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent,
            ViewGroup.LayoutParams.MatchParent);
        overlay.AddView(stack, stackParams);

        content.AddView(overlay, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent,
            ViewGroup.LayoutParams.MatchParent));
        _splashOverlay = overlay;
    }

    public void HideSplashOverlay()
    {
        var overlay = _splashOverlay;
        if (overlay is null)
            return;
        _splashOverlay = null;

        if (overlay.Parent is ViewGroup parent)
            parent.RemoveView(overlay);
        overlay.Dispose();
    }

    private void ApplyImmersiveMode()
    {
        var window = Window;
        if (window is null)
            return;

        if (OperatingSystem.IsAndroidVersionAtLeast(30))
        {
            var controller = window.InsetsController;
            if (controller is not null)
            {
                controller.Hide(WindowInsets.Type.SystemBars());
                controller.SystemBarsBehavior =
                    (int)WindowInsetsControllerBehavior.ShowTransientBarsBySwipe;
            }

            return;
        }

        var decor = window.DecorView;
        if (decor is null)
            return;

        decor.SystemUiFlags =
            SystemUiFlags.LayoutStable
            | SystemUiFlags.LayoutHideNavigation
            | SystemUiFlags.LayoutFullscreen
            | SystemUiFlags.HideNavigation
            | SystemUiFlags.Fullscreen
            | SystemUiFlags.ImmersiveSticky;
    }
}
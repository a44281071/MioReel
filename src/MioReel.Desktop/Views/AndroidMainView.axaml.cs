using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows.Input;
using Android.Views;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.TextInput;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using MioReel.Desktop.Services;
using MioReel.Desktop.ViewModels;
using ReactiveUI.Primitives;

namespace MioReel.Desktop.Views;

/// <summary>
/// Android TV single-view shell. All interactions are D-pad friendly and the video
/// surface is the native Media3 PlayerView hosted through Avalonia's NativeControlHost.
/// </summary>
public partial class AndroidMainView : UserControl
{
    private const int StateEnded = 4;

    // ExoPlayer 切换 MediaItem 后需要一点时间才会关闭旧数据源，
    // 延迟回收旧代理会话，避免影响新剧集的加载。
    private const long RetiredProxyReleaseDelayMs = 2_000;

    private readonly MainWindowViewModel _viewModel;
    private readonly DispatcherTimer _syncTimer;
    private readonly DispatcherTimer _playerDetailsHideTimer;
    private readonly DispatcherTimer _recommendationFocusTimeout;
    private string? _loadedUrl;
    private string? _reportedErrorUrl;
    private bool _endedReported;
    private bool _hostPaused;
    private bool _retiredProxyReleasePending;
    private long _retiredProxyReleaseDueMs;
    private ScrollViewer? _exploreScrollViewer;
    private bool _isCheckingExplorePrefetch;
    private bool _isExplorePrefetchQueued;
    private bool _isCatalogObserved;
    private bool _isExploreFocusObserved;
    private bool _isEpisodeRowsObserved;
    private bool _exploreFocusRestoreQueued;
    private bool _recommendationFocusPending;
    private bool _recommendationFocusUserMoved;
    private bool _focusCurrentEpisodePending;
    private string? _focusedExploreSeriesId;

    // Avalonia's compiled XAML requires an accessible parameterless constructor.
    public AndroidMainView()
        : this(Program.Services.GetRequiredService<MainWindowViewModel>())
    {
    }

    [ActivatorUtilitiesConstructor]
    public AndroidMainView(MainWindowViewModel viewModel)
    {
        _viewModel = viewModel;
        InitializeComponent();
        DataContext = viewModel;
        _viewModel.Player.KeepPlayingAcrossVideos = true;

        _syncTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _syncTimer.Tick += (_, _) => SyncPlayback();

        _playerDetailsHideTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
        _playerDetailsHideTimer.Tick += (_, _) => HidePlayerDetails();

        _recommendationFocusTimeout = new DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
        _recommendationFocusTimeout.Tick += (_, _) =>
        {
            _recommendationFocusTimeout.Stop();
            _recommendationFocusPending = false;
        };

        _viewModel.Player.PropertyChanged += OnPlayerPropertyChanged;
        _viewModel.Player.SeekRequested += OnSeekRequested;

        // 电视遥控器：搜索框获得焦点只用于导航，不立刻弹出软键盘；
        // 按确定键后才进入编辑状态并唤起输入法。
        SearchBox.AddHandler(KeyDownEvent, OnSearchBoxKeyDown, RoutingStrategies.Tunnel);
        SearchBox.LostFocus += (_, _) => SearchBox.IsReadOnly = true;
        SearchBox.Tapped += (_, _) => BeginSearchEdit();
        AddHandler(KeyDownEvent, OnBrowseKeyDown, RoutingStrategies.Tunnel, handledEventsToo: true);

        ExploreVirtualizedList.TemplateApplied += (_, _) => AttachExploreScrollViewer();
        ExploreVirtualizedList.Loaded += (_, _) => AttachExploreScrollViewer();
        ExploreVirtualizedList.SizeChanged += (_, _) => UpdateExploreColumns();
        SizeChanged += (_, _) =>
        {
            UpdateExploreColumns();
            QueueExplorePrefetchCheck();
        };
        PropertyChanged += (_, e) =>
        {
            if (e.Property == IsVisibleProperty)
                QueueExplorePrefetchCheck();
        };

        AttachedToVisualTree += (_, _) => OnAttached();
        DetachedFromVisualTree += (_, _) => OnDetached();
    }

    public static AndroidMainView? Current { get; private set; }

    private void OnAttached()
    {
        Current = this;
        if (!_isCatalogObserved)
        {
            _viewModel.PropertyChanged += OnCatalogStateChanged;
            _isCatalogObserved = true;
        }
        AttachExploreFocusTracking();
        if (!_isEpisodeRowsObserved)
        {
            _viewModel.Player.EpisodeRows.CollectionChanged += OnEpisodeRowsChanged;
            _isEpisodeRowsObserved = true;
        }
        MainActivity.KeyDispatched += HandleKey;

        // A recreated activity may hand us a fresh native player surface.
        _loadedUrl = null;
        _reportedErrorUrl = null;
        _endedReported = false;

        _syncTimer.Start();

        Dispatcher.UIThread.Post(() =>
        {
            if (_viewModel.Player.IsOpen)
            {
                PlayerRoot.Focus();
                _focusCurrentEpisodePending = _viewModel.Player.IsDetailsVisible;
                if (_viewModel.Player.IsDetailsVisible)
                    FocusCurrentPlayerEpisode();
            }
            else
            {
                _focusCurrentEpisodePending = false;
                NavExploreButton.Focus();
            }
        });
        AttachExploreScrollViewer();
        UpdateExploreColumns();
        QueueExplorePrefetchCheck();
        DismissSplashAfterFirstFrame();
    }

    /// <summary>
    /// 等 Avalonia 真正渲染出首帧后再撤掉原生启动图，避免撤早了又露出黑色 Surface。
    /// </summary>
    private void DismissSplashAfterFirstFrame()
    {
        Dispatcher.UIThread.Post(() =>
        {
            var topLevel = TopLevel.GetTopLevel(this);
            if (topLevel is null)
                return;

            topLevel.RequestAnimationFrame(_ =>
                topLevel.RequestAnimationFrame(_ =>
                    Dispatcher.UIThread.Post(
                        () => MainActivity.Current?.HideSplashOverlay(),
                        DispatcherPriority.Loaded)));
        }, DispatcherPriority.Loaded);
    }

    private void OnDetached()
    {
        _syncTimer.Stop();
        _playerDetailsHideTimer.Stop();
        _recommendationFocusTimeout.Stop();
        if (_isCatalogObserved)
        {
            _viewModel.PropertyChanged -= OnCatalogStateChanged;
            _isCatalogObserved = false;
        }
        DetachExploreFocusTracking();
        if (_isEpisodeRowsObserved)
        {
            _viewModel.Player.EpisodeRows.CollectionChanged -= OnEpisodeRowsChanged;
            _isEpisodeRowsObserved = false;
        }
        _focusCurrentEpisodePending = false;
        _exploreScrollViewer = null;
        MainActivity.KeyDispatched -= HandleKey;
        if (ReferenceEquals(Current, this))
            Current = null;
        MediaPlayer.ReleasePlayer();
    }

    private void AttachExploreScrollViewer()
    {
        var sv = ExploreVirtualizedList.FindDescendantOfType<ScrollViewer>();
        if (sv is null || ReferenceEquals(_exploreScrollViewer, sv))
            return;

        _exploreScrollViewer = sv;
        QueueExplorePrefetchCheck();
    }

    private void UpdateExploreColumns()
    {
        var width = ExploreVirtualizedList.Bounds.Width;
        if (width <= 0)
            return;
        _viewModel.UpdateExploreColumns(width, 118, 8);
    }

    private void AttachExploreFocusTracking()
    {
        if (_isExploreFocusObserved)
            return;

        _isExploreFocusObserved = true;
        _viewModel.ExploreCards.CollectionChanged += OnExploreCollectionChanged;
        _viewModel.ExploreRows.CollectionChanged += OnExploreCollectionChanged;
        AddHandler(GotFocusEvent, OnExploreGotFocus, RoutingStrategies.Bubble, handledEventsToo: true);
    }

    private void DetachExploreFocusTracking()
    {
        if (!_isExploreFocusObserved)
            return;

        _isExploreFocusObserved = false;
        _viewModel.ExploreCards.CollectionChanged -= OnExploreCollectionChanged;
        _viewModel.ExploreRows.CollectionChanged -= OnExploreCollectionChanged;
        RemoveHandler(GotFocusEvent, OnExploreGotFocus);
        _focusedExploreSeriesId = null;
        _exploreFocusRestoreQueued = false;
    }

    private void OnExploreGotFocus(object? sender, FocusChangedEventArgs e)
    {
        if (e.NewFocusedElement is Visual focused
            && (ReferenceEquals(focused, ExploreVirtualizedList) || ExploreVirtualizedList.IsVisualAncestorOf(focused)))
        {
            // 列表内部控件（卡片或虚拟化容器）获得焦点时记住当前剧集；
            // 容器回收/重建期间焦点可能暂时落到列表本身，此时不能丢掉记录。
            if ((focused as Avalonia.Controls.Button
                 ?? focused.FindAncestorOfType<Avalonia.Controls.Button>())?.DataContext is DramaCardViewModel card)
            {
                _focusedExploreSeriesId = card.Drama.SeriesId;
                QueueExplorePrefetchCheck();
            }
            return;
        }

        // 用户把焦点移到列表以外（导航栏、搜索框、播放页等）时不再恢复。
        _focusedExploreSeriesId = null;
        _exploreFocusRestoreQueued = false;
    }

    private void OnEpisodeRowsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        // “跳到下一个推荐视频”期间只允许焦点留在该按钮上，
        // 分集行异步重建不能把焦点拉到当前集。
        if (!_focusCurrentEpisodePending || _recommendationFocusPending)
            return;

        Dispatcher.UIThread.Post(FocusCurrentPlayerEpisode, DispatcherPriority.Loaded);
    }

    private void OnExploreCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        // 加载更多只是往列表尾部追加内容；不要因为集合变化再次设置焦点。
        // 否则虚拟化容器重建时会把用户刚移到的卡片抢回旧位置。
        if (_viewModel.IsLoadingCatalog
            || _viewModel.IsLoadingMoreCatalog
            || _focusedExploreSeriesId is null
            || _exploreFocusRestoreQueued)
            return;

        _exploreFocusRestoreQueued = true;
        Dispatcher.UIThread.Post(RestoreExploreFocus, DispatcherPriority.Loaded);
    }

    private void RestoreExploreFocus()
    {
        _exploreFocusRestoreQueued = false;
        var seriesId = _focusedExploreSeriesId;
        if (seriesId is null
            || _viewModel.IsLoadingCatalog
            || _viewModel.IsLoadingMoreCatalog
            || !_viewModel.IsExploreActive
            || _viewModel.Player.IsOpen
            || !IsEffectivelyVisible)
            return;

        var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
        // 只要焦点仍在某张卡片上（包括用户已经用方向键移到下一张），
        // 就不要把焦点抢回旧卡片；恢复只针对焦点暂时落到列表容器/空的情况。
        var focusedButton = focused as Avalonia.Controls.Button
            ?? (focused as Visual)?.FindAncestorOfType<Avalonia.Controls.Button>();
        if (focusedButton?.DataContext is DramaCardViewModel
            && ExploreVirtualizedList.IsVisualAncestorOf(focusedButton))
            return;

        var target = ExploreVirtualizedList.GetVisualDescendants()
            .OfType<Avalonia.Controls.Button>()
            .FirstOrDefault(x => x.DataContext is DramaCardViewModel card
                                 && string.Equals(card.Drama.SeriesId, seriesId, StringComparison.Ordinal));
        target?.Focus();
    }

    private void QueueExplorePrefetchCheck()
    {
        if (_isExplorePrefetchQueued) return;
        _isExplorePrefetchQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _isExplorePrefetchQueued = false;
            _ = CheckExplorePrefetchAsync();
        }, DispatcherPriority.Background);
    }

    private async Task CheckExplorePrefetchAsync()
    {
        if (_isCheckingExplorePrefetch
            || !_viewModel.IsExploreActive
            || !IsEffectivelyVisible
            || !_viewModel.HasMoreCatalog
            || _viewModel.IsLoadingCatalog
            || _viewModel.IsLoadingMoreCatalog)
            return;

        // 只根据当前焦点所在行判断，不再由方向键或滚动事件直接触发加载。
        var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
        var card = focused as Avalonia.Controls.Button
                   ?? (focused as Visual)?.FindAncestorOfType<Avalonia.Controls.Button>();
        if (card?.DataContext is not DramaCardViewModel focusedCard)
            return;

        var itemIndex = _viewModel.FindExploreItemIndex(focusedCard.Drama.SeriesId);
        if (!_viewModel.ShouldPrefetchExploreForFocus(itemIndex))
            return;

        _isCheckingExplorePrefetch = true;
        try
        {
            await _viewModel.LoadMoreCatalogCommand.Execute().ToTask();
        }
        finally
        {
            _isCheckingExplorePrefetch = false;
        }
    }

    private void OnCatalogStateChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainWindowViewModel.SelectedCategory)
            or nameof(MainWindowViewModel.SelectedHomeTab)
            or nameof(MainWindowViewModel.SelectedRankingBoardId))
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (_exploreScrollViewer is not null)
                    _exploreScrollViewer.Offset = default;
            });
        }

        if (e.PropertyName is nameof(MainWindowViewModel.IsLoadingCatalog)
            or nameof(MainWindowViewModel.HasMoreCatalog))
        {
            Dispatcher.UIThread.Post(AttachExploreScrollViewer);
        }

        // 分页结束只处理“焦点确实丢了”的情况；如果焦点仍在卡片上，
        // RestoreExploreFocus 会直接返回，不会改变用户当前选中项。
        if (e.PropertyName == nameof(MainWindowViewModel.IsLoadingMoreCatalog)
            && !_viewModel.IsLoadingMoreCatalog)
        {
            Dispatcher.UIThread.Post(RestoreExploreFocus, DispatcherPriority.Loaded);
        }

        // 分页完成后不再自动再预取一页，避免一次加载触发连续加载和列表重建。
        // 下一页只由用户焦点变化触发。
        if (e.PropertyName is nameof(MainWindowViewModel.SelectedCategory)
            or nameof(MainWindowViewModel.SelectedHomeTab)
            or nameof(MainWindowViewModel.SelectedRankingBoardId))
        {
            QueueExplorePrefetchCheck();
        }
    }

    public bool HandleBack()
    {
        if (_viewModel.Player.IsOpen)
        {
            if (_viewModel.Player.IsDetailsVisible)
                HidePlayerDetails();
            else
                ClosePlayer();
            return true;
        }

        // Leave the search box (and dismiss the IME) before letting Back exit the app.
        if (TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is TextBox)
        {
            NavExploreButton.Focus();
            return true;
        }

        return false;
    }

    public void OnHostPaused()
    {
        _hostPaused = true;
        MediaPlayer.SetPlaying(false);
    }

    public void OnHostResumed()
    {
        if (!_hostPaused)
            return;

        _hostPaused = false;
        if (_viewModel.Player.IsOpen && _viewModel.Player.IsPlaying)
            MediaPlayer.SetPlaying(true);
    }

    private bool HandleKey(KeyEvent? e)
    {
        if (e is { Action: KeyEventActions.Down }
            && !_viewModel.Player.IsOpen
            && _viewModel.IsExploreActive)
        {
            var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() as Visual;
            if (focused is not null)
            {
                if (e.KeyCode == Keycode.DpadDown && TopNavBar.IsVisualAncestorOf(focused))
                {
                    FocusSelectedHomeTab();
                    return true;
                }

                if (e.KeyCode == Keycode.DpadUp
                    && (ReferenceEquals(focused, ExploreVirtualizedList)
                        || ExploreVirtualizedList.IsVisualAncestorOf(focused)))
                {
                    FocusSelectedHomeTab();
                    return true;
                }
            }
        }

        if (e is null || !_viewModel.Player.IsOpen)
            return false;

        // 推荐切换后的短暂窗口内，只有用户自己按方向/确定键才算主动移动焦点；
        // 布局和分集行重建不能改变“跳到下一个推荐视频”按钮的焦点。
        if (_recommendationFocusPending
            && e.Action == KeyEventActions.Down
            && e.KeyCode is Keycode.DpadUp or Keycode.DpadDown
                or Keycode.DpadLeft or Keycode.DpadRight
                or Keycode.DpadCenter or Keycode.Enter)
        {
            _recommendationFocusUserMoved = true;
        }

        switch (e.KeyCode)
        {
            case Keycode.MediaPlayPause:
            case Keycode.MediaPlay:
            case Keycode.MediaPause:
            case Keycode.Headsethook:
                ResetPlayerDetailsIdleTimer();
                _viewModel.Player.IsPlaying = !_viewModel.Player.IsPlaying;
                return true;

            case Keycode.MediaNext:
            case Keycode.ChannelUp:
                ResetPlayerDetailsIdleTimer();
                ((ICommand)_viewModel.Player.NextEpisodeCommand).Execute(null);
                return true;

            case Keycode.MediaPrevious:
            case Keycode.ChannelDown:
                ResetPlayerDetailsIdleTimer();
                ((ICommand)_viewModel.Player.PreviousEpisodeCommand).Execute(null);
                return true;

            case Keycode.MediaFastForward:
                ResetPlayerDetailsIdleTimer();
                MediaPlayer.SeekBy(10_000);
                return true;

            case Keycode.MediaRewind:
                ResetPlayerDetailsIdleTimer();
                MediaPlayer.SeekBy(-10_000);
                return true;

            case Keycode.MediaStop:
                ClosePlayer();
                return true;
        }

        if (_viewModel.Player.IsDetailsVisible)
        {
            // 详情面板打开时，左右键交给 Avalonia 在面板内移动焦点，
            // 不再触发快退/快进；上下键也用于面板内导航。
            if (e.KeyCode is Keycode.DpadUp or Keycode.DpadDown
                or Keycode.DpadLeft or Keycode.DpadRight
                or Keycode.DpadCenter or Keycode.Enter)
            {
                ResetPlayerDetailsIdleTimer();
            }
            return false;
        }

        switch (e.KeyCode)
        {
            case Keycode.DpadRight:
                MediaPlayer.SeekBy(10_000);
                return true;

            case Keycode.DpadLeft:
                MediaPlayer.SeekBy(-10_000);
                return true;

            case Keycode.DpadUp:
            case Keycode.DpadDown:
                // 上下按键暂时留空，避免误触。
                return true;

            case Keycode.DpadCenter:
            case Keycode.Enter:
                ShowPlayerDetails();
                return true;

            default:
                return false;
        }
    }

    private void OnPlayerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(PlayerViewModel.IsOpen):
                if (_viewModel.Player.IsOpen)
                {
                    _focusCurrentEpisodePending = _viewModel.Player.IsDetailsVisible;
                    Dispatcher.UIThread.Post(() =>
                    {
                        PlayerRoot.Focus();
                        if (_viewModel.Player.IsDetailsVisible)
                            FocusCurrentPlayerEpisode();
                    });
                }
                else
                {
                    _focusCurrentEpisodePending = false;
                    _playerDetailsHideTimer.Stop();
                    MediaPlayer.Stop();
                    _loadedUrl = null;
                    _endedReported = false;
                    _retiredProxyReleasePending = false;
                    Dispatcher.UIThread.Post(() => NavExploreButton.Focus());
                }
                break;

            case nameof(PlayerViewModel.IsDetailsVisible):
                if (_viewModel.Player.IsDetailsVisible)
                {
                    _focusCurrentEpisodePending = true;
                    ResetPlayerDetailsIdleTimer();
                    Dispatcher.UIThread.Post(FocusCurrentPlayerEpisode);
                }
                else
                {
                    _focusCurrentEpisodePending = false;
                    _playerDetailsHideTimer.Stop();
                    Dispatcher.UIThread.Post(() => PlayerRoot.Focus());
                }
                break;

            case nameof(PlayerViewModel.CurrentDrama):
                // 只有用户点击“跳到下一个推荐视频”后才把焦点放回该按钮。
                // 自动续播等普通换剧不应抢走当前焦点；等详情内容完成布局后再定位。
                if (_viewModel.Player.IsOpen
                    && _viewModel.Player.IsDetailsVisible
                    && _recommendationFocusPending)
                {
                    _focusCurrentEpisodePending = false;
                    _recommendationFocusTimeout.Stop();
                    ResetPlayerDetailsIdleTimer();
                    Dispatcher.UIThread.Post(
                        RestoreRecommendationFocusAsync,
                        DispatcherPriority.Loaded);
                }
                break;

            case nameof(PlayerViewModel.ResolvedPlayUrl):
                _loadedUrl = null;
                _reportedErrorUrl = null;
                _endedReported = false;
                TryLoadCurrentUrl();
                break;

            case nameof(PlayerViewModel.IsPlaying):
                MediaPlayer.SetPlaying(_viewModel.Player.IsPlaying);
                break;

            case nameof(PlayerViewModel.PlaybackRate):
                MediaPlayer.SetPlaybackSpeed(_viewModel.Player.PlaybackRate);
                break;

            case nameof(PlayerViewModel.Volume):
            case nameof(PlayerViewModel.IsMuted):
                MediaPlayer.SetVolume(EffectiveVolume);
                break;

            case nameof(PlayerViewModel.HasRealMediaUrl):
                if (!_viewModel.Player.HasRealMediaUrl)
                {
                    MediaPlayer.Stop();
                    _loadedUrl = null;
                }
                break;

            case nameof(PlayerViewModel.HasStreamError):
                if (_viewModel.Player.HasStreamError)
                {
                    MediaPlayer.Stop();
                    _loadedUrl = null;
                    _viewModel.Player.IsPlaying = false;
                    // 当前流已失败，退役的旧代理会话不会再被播放器读取，立即回收。
                    _retiredProxyReleasePending = false;
                    _viewModel.Player.ReleaseRetiredProxySessions();
                }
                break;
        }
    }

    private double EffectiveVolume => _viewModel.Player.IsMuted ? 0.0 : _viewModel.Player.Volume;

    private void TryLoadCurrentUrl()
    {
        if (_viewModel.Player.HasStreamError)
            return;

        var url = _viewModel.Player.ResolvedPlayUrl;
        if (string.IsNullOrWhiteSpace(url))
        {
            MediaPlayer.Stop();
            _loadedUrl = null;
            return;
        }

        if (!MediaPlayer.IsReady)
            return;

        if (string.Equals(_loadedUrl, url, StringComparison.Ordinal))
            return;

        var resumeSeconds = _viewModel.Player.ConsumePendingResumeSeconds() ?? 0;
        MediaPlayer.Load(
            url,
            (long)(resumeSeconds * 1000),
            _viewModel.Player.IsPlaying && !_hostPaused,
            _viewModel.Player.PlaybackRate,
            EffectiveVolume);

        _loadedUrl = url;
        _endedReported = false;
        _reportedErrorUrl = null;
        ScheduleRetiredProxyRelease();

        if (resumeSeconds > 0.5)
            _viewModel.Player.NotifyDanmakuSeeked(resumeSeconds);
    }

    /// <summary>
    /// 记录旧代理会话的回收时间。切换分集/画质时 <see cref="PlayerViewModel"/> 会把
    /// 上一路代理 URI 退役，如果只在关闭播放器时统一释放，连播时每一集都会残留
    /// 一份代理缓存（含 2MB 探测缓冲），内存会线性增长直到 OOM。
    /// 这里等新 MediaItem 就位、ExoPlayer 关闭旧数据源后再回收。
    /// </summary>
    private void ScheduleRetiredProxyRelease()
    {
        _retiredProxyReleasePending = _viewModel.Player.HasRetiredProxySessions;
        _retiredProxyReleaseDueMs = Environment.TickCount64 + RetiredProxyReleaseDelayMs;
    }

    private void TryReleaseRetiredProxySessions()
    {
        if (!_retiredProxyReleasePending || Environment.TickCount64 < _retiredProxyReleaseDueMs)
            return;

        _retiredProxyReleasePending = false;
        _viewModel.Player.ReleaseRetiredProxySessions();
    }

    private void SyncPlayback()
    {
        if (!_viewModel.Player.IsOpen)
            return;

        TryReleaseRetiredProxySessions();

        if (!MediaPlayer.IsReady)
            return;

        if (_loadedUrl is null)
        {
            TryLoadCurrentUrl();
            return;
        }

        var durationMs = MediaPlayer.DurationMs;
        _viewModel.Player.SyncFromPlayer(
            TimeSpan.FromMilliseconds(MediaPlayer.PositionMs),
            durationMs > 0 ? TimeSpan.FromMilliseconds(durationMs) : null);

        if (MediaPlayer.PlaybackState == StateEnded && !_endedReported)
        {
            _endedReported = true;
            _viewModel.Player.NotifyPlaybackEnded();
        }

        var error = MediaPlayer.PlayerErrorMessage;
        if (!string.IsNullOrWhiteSpace(error)
            && !string.Equals(_reportedErrorUrl, _loadedUrl, StringComparison.Ordinal))
        {
            _reportedErrorUrl = _loadedUrl;
            MediaPlayer.Stop();
            _loadedUrl = null;
            _endedReported = false;
            _ = _viewModel.Player.RecoverPlaybackAsync(error);
        }
    }

    private void OnSeekRequested(TimeSpan position)
        => MediaPlayer.SeekTo((long)(position.TotalSeconds * 1000));

    private void ShowPlayerDetails()
    {
        if (!_viewModel.Player.IsOpen) return;
        _viewModel.Player.ShowDetails();
        ResetPlayerDetailsIdleTimer();
        Dispatcher.UIThread.Post(FocusCurrentPlayerEpisode, DispatcherPriority.Background);
    }

    private void HidePlayerDetails()
    {
        _playerDetailsHideTimer.Stop();
        _viewModel.Player.HideDetails();
        PlayerRoot.Focus();
    }

    private void ResetPlayerDetailsIdleTimer()
    {
        _playerDetailsHideTimer.Stop();
        if (_viewModel.Player.IsOpen && _viewModel.Player.IsDetailsVisible)
            _playerDetailsHideTimer.Start();
    }

    private async void FocusCurrentPlayerEpisode()
    {
        if (_recommendationFocusPending)
        {
            _focusCurrentEpisodePending = false;
            return;
        }

        if (!_viewModel.Player.IsOpen || !_viewModel.Player.IsDetailsVisible)
        {
            _focusCurrentEpisodePending = false;
            return;
        }

        // 集数还没从接口返回时不要先把焦点丢到“收起”等按钮上，
        // 等 EpisodeRows 更新后再定位当前集。
        if (_viewModel.Player.Episodes.Count == 0)
            return;

        var target = FindCurrentEpisodeButton();
        if (target is not null)
        {
            _focusCurrentEpisodePending = false;
            target.Focus();
            return;
        }

        // 集数列表已虚拟化，当前集对应的按钮可能尚未实现。
        // 按行号估算滚动位置，让虚拟化面板把目标行创建出来后再聚焦。
        var current = _viewModel.Player.Episodes.FirstOrDefault(x => x.IsCurrent);
        var rowIndex = -1;
        if (current is not null)
        {
            for (var i = 0; i < _viewModel.Player.EpisodeRows.Count; i++)
            {
                if (_viewModel.Player.EpisodeRows[i].Items.Contains(current))
                {
                    rowIndex = i;
                    break;
                }
            }
        }

        if (rowIndex < 0)
        {
            _focusCurrentEpisodePending = false;
            FindFirstEpisodeButton()?.Focus();
            return;
        }

        // ItemsControl 自带 ScrollIntoView，会驱动虚拟化面板实现目标行，
        // 比按行高估算偏移更可靠（集数行高度可能随字体/缩放变化）。
        PlayerEpisodeList.ScrollIntoView(rowIndex);
        await Task.Delay(80);
        if (_recommendationFocusPending)
        {
            _focusCurrentEpisodePending = false;
            return;
        }

        if (!_viewModel.Player.IsOpen || !_viewModel.Player.IsDetailsVisible)
            return;

        target = FindCurrentEpisodeButton();
        if (target is not null)
        {
            _focusCurrentEpisodePending = false;
            target.Focus();
            return;
        }

        _focusCurrentEpisodePending = false;
        FindFirstEpisodeButton()?.Focus();
    }

    private Avalonia.Controls.Button? FindCurrentEpisodeButton() =>
        PlayerDetailsPanel.GetVisualDescendants()
            .OfType<Avalonia.Controls.Button>()
            .FirstOrDefault(x => x.DataContext is EpisodeOptionViewModel { IsCurrent: true });

    private Avalonia.Controls.Button? FindFirstEpisodeButton() =>
        PlayerEpisodeList.GetVisualDescendants()
            .OfType<Avalonia.Controls.Button>()
            .FirstOrDefault(x => x.DataContext is EpisodeOptionViewModel);

    

    private void OnHidePlayerDetailsClick(object? sender, RoutedEventArgs e) => HidePlayerDetails();

    private void OnSkipToNextRecommendationClick(object? sender, RoutedEventArgs e)
    {
        // 命令是异步的，Click 先于 CurrentDrama 更新；记录这次焦点恢复意图。
        _recommendationFocusPending = true;
        _recommendationFocusUserMoved = false;
        _focusCurrentEpisodePending = false;
        _recommendationFocusTimeout.Stop();
        _recommendationFocusTimeout.Start();
        ResetPlayerDetailsIdleTimer();
        SkipToNextRecommendationButton.Focus();
    }

    private async void RestoreRecommendationFocusAsync()
    {
        if (!_recommendationFocusPending)
            return;

        if (!_viewModel.Player.IsOpen || !_viewModel.Player.IsDetailsVisible)
        {
            _recommendationFocusPending = false;
            _recommendationFocusTimeout.Stop();
            return;
        }

        SkipToNextRecommendationButton.Focus();

        // 推荐切换会清空并异步重建分集行。等布局稳定后再确认一次：
        // 只有焦点被布局/虚拟化抢到空白、播放器根节点或分集按钮时才纠正；
        // 用户主动移动到其它操作按钮时保持用户选择。
        await Task.Delay(180);
        if (!_recommendationFocusPending)
            return;

        if (!_viewModel.Player.IsOpen || !_viewModel.Player.IsDetailsVisible)
        {
            _recommendationFocusPending = false;
            _recommendationFocusTimeout.Stop();
            return;
        }

        if (!_recommendationFocusUserMoved)
        {
            // 用户没有主动移动焦点时，布局/虚拟化不得改变按钮焦点。
            SkipToNextRecommendationButton.Focus();
        }
        else
        {
            var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
            if (focused is null || ReferenceEquals(focused, PlayerRoot))
                SkipToNextRecommendationButton.Focus();
        }

        _recommendationFocusUserMoved = false;
        _recommendationFocusPending = false;
        _recommendationFocusTimeout.Stop();
    }

    /// <summary>
    /// 电视端搜索框默认只读：焦点只表示“已选中”，不会唤起虚拟键盘。
    /// 按确定键后取消只读，并触发输入法重查询，让 Android 输入法挂载
    /// 文本输入客户端、弹出软键盘进入编辑状态。
    /// </summary>
    private void OnBrowseKeyDown(object? sender, KeyEventArgs e)
    {
        if (_viewModel.Player.IsOpen || !_viewModel.IsExploreActive)
            return;

        if (e.Key is not (Key.Up or Key.Down))
            return;

        var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() as Visual;
        if (focused is null)
            return;

        if (e.Key == Key.Down && TopNavBar.IsVisualAncestorOf(focused))
        {
            // 顶部功能行向下先进入“推荐/分类/榜单”视频分类行，
            // 不允许空间导航直接跳到筛选行或视频列表。
            FocusSelectedHomeTab();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Up
            && (ReferenceEquals(focused, ExploreVirtualizedList)
                || ExploreVirtualizedList.IsVisualAncestorOf(focused)))
        {
            // 视频列表向上同样固定回到视频分类行，而不是跳过它去功能行。
            FocusSelectedHomeTab();
            e.Handled = true;
        }
    }

    private void FocusSelectedHomeTab()
    {
        var target = _viewModel.SelectedHomeTab switch
        {
            HomeTab.Category => CategoryTabButton,
            HomeTab.Ranking => RankingTabButton,
            _ => RecommendTabButton
        };
        target.Focus();
    }

    private void OnSearchBoxKeyDown(object? sender, KeyEventArgs e)
    {
        if (!SearchBox.IsReadOnly)
            return;

        if (e.Key is Key.Space or Key.Return)
        {
            BeginSearchEdit();
            e.Handled = true;
            return;
        }

        // 只读状态只承担焦点导航：方向键移动焦点，而不是在输入框里移光标。
        if (e.Key is Key.Left or Key.Right or Key.Up or Key.Down)
        {
            var direction = e.Key switch
            {
                Key.Left => NavigationDirection.Left,
                Key.Right => NavigationDirection.Right,
                Key.Up => NavigationDirection.Up,
                _ => NavigationDirection.Down
            };
            TopLevel.GetTopLevel(this)?.FocusManager?.TryMoveFocus(direction);
            e.Handled = true;
        }
    }

    private void BeginSearchEdit()
    {
        if (!SearchBox.IsReadOnly)
            return;

        SearchBox.IsReadOnly = false;
        SearchBox.CaretIndex = SearchBox.Text?.Length ?? 0;
        SearchBox.RaiseEvent(new TextInputMethodClientRequeryRequestedEventArgs
        {
            RoutedEvent = Avalonia.Input.InputMethod.TextInputMethodClientRequeryRequestedEvent
        });
    }

    private void ClosePlayer()
    {
        MediaPlayer.Stop();
        _loadedUrl = null;
        _retiredProxyReleasePending = false;
        _viewModel.Player.Close();
        _viewModel.Player.ReleaseRetiredProxySessions();
    }

    }
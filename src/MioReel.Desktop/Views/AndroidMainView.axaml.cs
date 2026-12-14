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
using MioReel.Desktop.Controls;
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
    private bool _recommendationFocusRestoreRunning;
    private bool _focusCurrentEpisodePending;
    private string? _focusedExploreSeriesId;
    private string? _loadFocusSeriesId;
    private Vector? _loadFocusOffset;
    private bool _exploreUserMovedDuringLoad;
    private int _exploreLoadGeneration;
    private bool _backExitArmed;

    private void CancelPendingExploreFocusRestore()
    {
        if (_loadFocusSeriesId is null && !_exploreUserMovedDuringLoad)
            return;

        _loadFocusSeriesId = null;
        _loadFocusOffset = null;
        _exploreUserMovedDuringLoad = true;
    }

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

        _recommendationFocusTimeout = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
        _recommendationFocusTimeout.Tick += (_, _) =>
        {
            _recommendationFocusTimeout.Stop();
            if (_recommendationFocusPending
                && !_recommendationFocusUserMoved
                && _viewModel.Player.IsOpen
                && _viewModel.Player.IsDetailsVisible)
            {
                SkipToNextRecommendationButton.Focus();
            }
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

    private static DramaCard? GetDramaCard(object? focused) =>
        focused as DramaCard ?? (focused as Visual)?.FindAncestorOfType<DramaCard>();

    private static EpisodeCell? GetEpisodeCell(object? focused) =>
        focused as EpisodeCell ?? (focused as Visual)?.FindAncestorOfType<EpisodeCell>();

    private static bool IsActionElement(object? focused)
    {
        if (focused is Avalonia.Controls.Button or TvActionControl)
            return true;

        var visual = focused as Visual;
        return visual?.FindAncestorOfType<Avalonia.Controls.Button>() is not null
               || visual?.FindAncestorOfType<TvActionControl>() is not null;
    }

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
        // 加载分页时虚拟化容器可能被回收，焦点控件的 DataContext 会被换成别的剧集。
        // 在用户没有主动按键前，这种焦点变化一律视为布局副作用，不更新记录。
        if (_viewModel.IsLoadingMoreCatalog
            && _loadFocusSeriesId is not null
            && !_exploreUserMovedDuringLoad)
            return;

        if (e.NewFocusedElement is Visual focused
            && (ReferenceEquals(focused, ExploreVirtualizedList) || ExploreVirtualizedList.IsVisualAncestorOf(focused)))
        {
            // 列表内部控件（卡片或虚拟化容器）获得焦点时记住当前剧集；
            // 容器回收/重建期间焦点可能暂时落到列表本身，此时不能丢掉记录。
            if (GetDramaCard(focused)?.DataContext is DramaCardViewModel card)
            {
                _focusedExploreSeriesId = card.Drama.SeriesId;

                // 选中项变化（包括左右移动或从分类行进入列表）都检查一次；
                // 进入末尾约一屏时立即预取，而不是只等向下键。
                if (!_viewModel.IsLoadingCatalog
                    && !_viewModel.IsLoadingMoreCatalog
                    && !_isCheckingExplorePrefetch)
                {
                    QueueExplorePrefetchCheck();
                }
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
        var focusedCard = GetDramaCard(focused);
        if (focusedCard?.DataContext is DramaCardViewModel
            && ExploreVirtualizedList.IsVisualAncestorOf(focusedCard))
            return;

        var target = ExploreVirtualizedList.GetVisualDescendants()
            .OfType<DramaCard>()
            .FirstOrDefault(x => x.DataContext is DramaCardViewModel card
                                 && string.Equals(card.Drama.SeriesId, seriesId, StringComparison.Ordinal));
        target?.Focus();
    }

    private async Task RestoreExploreFocusAfterLoadAsync(int generation)
    {
        if (generation != _exploreLoadGeneration)
            return;

        var seriesId = _loadFocusSeriesId;
        var offset = _loadFocusOffset;
        var userMoved = _exploreUserMovedDuringLoad;
        _loadFocusSeriesId = null;
        _loadFocusOffset = null;
        _exploreUserMovedDuringLoad = false;

        if (seriesId is null
            || userMoved
            || !_viewModel.IsExploreActive
            || _viewModel.Player.IsOpen
            || !IsEffectivelyVisible)
            return;

        // 加载期间如果用户主动移动了焦点，就以用户选择为准，不再拉回旧卡片。
        if (string.Equals(GetFocusedExploreSeriesId(), seriesId, StringComparison.Ordinal))
        {
            RestoreExploreOffset(offset);
            return;
        }

        var rowIndex = _viewModel.FindExploreRowIndex(seriesId);
        if (rowIndex < 0)
            return;

        // 追加分页后虚拟化容器可能已把焦点复用到别的卡片上。
        // 先尝试直接找原卡片；找不到就滚动到原行，等容器实现后再聚焦。
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (generation != _exploreLoadGeneration
                || _viewModel.IsLoadingMoreCatalog
                || !_viewModel.IsExploreActive
                || _viewModel.Player.IsOpen
                || !IsEffectivelyVisible)
                return;

            var target = FindExploreCardButton(seriesId);
            if (target is not null)
            {
                target.Focus();
                return;
            }

            ExploreVirtualizedList.ScrollIntoView(rowIndex);
            await Task.Delay(60);
        }
    }

    private void RestoreExploreOffset(Vector? offset)
    {
        if (offset is not { } expected || _exploreScrollViewer is null)
            return;

        var current = _exploreScrollViewer.Offset;
        if (Math.Abs(current.Y - expected.Y) > 1)
            _exploreScrollViewer.Offset = new Vector(current.X, expected.Y);
    }

    private string? GetFocusedExploreSeriesId()
    {
        var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
        var card = GetDramaCard(focused);
        if (card?.DataContext is DramaCardViewModel focusedCard
            && ExploreVirtualizedList.IsVisualAncestorOf(card))
            return focusedCard.Drama.SeriesId;
        return null;
    }

    private DramaCard? FindExploreCardButton(string seriesId) =>
        ExploreVirtualizedList.GetVisualDescendants()
            .OfType<DramaCard>()
            .FirstOrDefault(x => x.DataContext is DramaCardViewModel card
                                 && string.Equals(card.Drama.SeriesId, seriesId, StringComparison.Ordinal));

    private bool HandleExploreVerticalKey(bool moveDown)
    {
        if (_viewModel.Player.IsOpen || !_viewModel.IsExploreActive)
            return false;

        var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
        var cardControl = GetDramaCard(focused);

        if (cardControl?.DataContext is DramaCardViewModel card
            && ExploreVirtualizedList.IsVisualAncestorOf(cardControl))
        {
            var index = _viewModel.FindExploreItemIndex(card.Drama.SeriesId);
            if (index < 0)
                return false;

            var columns = _viewModel.ExploreColumnCount;
            if (!moveDown && index < columns)
            {
                // 已经在第一行，再向上才离开列表进入视频分类行。
                FocusSelectedHomeTab();
                return true;
            }

            var target = index + (moveDown ? columns : -columns);
            if (target < 0)
            {
                FocusSelectedHomeTab();
                return true;
            }

            var nextRowStart = (index / columns + (moveDown ? 1 : -1)) * columns;
            if (target >= _viewModel.ExploreCards.Count)
            {
                // 下一行是最后一行且没有当前列（例如最后一行只有 1 项）。
                // 这时应落到下一行最后一个可用卡片，而不是让方向键完全失效；
                // 只有确实没有下一行时才保持焦点并预取下一页。
                if (moveDown && nextRowStart < _viewModel.ExploreCards.Count)
                {
                    FocusExploreCardAt(_viewModel.ExploreCards.Count - 1, prefetchAfterFocus: true);
                    return true;
                }

                // 到达列表末尾：保持当前卡片焦点并预取下一页，不跳出去。
                if (moveDown)
                    QueueExplorePrefetchCheck();
                return true;
            }

            // 分页检查必须等目标卡片真正拿到焦点后再做，
            // 否则最后一行可能漏触发加载。
            FocusExploreCardAt(target, prefetchAfterFocus: moveDown);
            return true;
        }

        // 首页只有按钮/卡片是真正的交互目标；如果焦点落到列表容器、滚动区或
        // 其他非交互空白位置，上下键先恢复到分类行/第一张卡片，避免方向键失效。
        if (!IsActionElement(focused))
        {
            if (!moveDown)
            {
                FocusSelectedHomeTab();
                return true;
            }

            if (_viewModel.ExploreCards.Count > 0)
                FocusExploreCardAt(0);
            else
                FocusSelectedHomeTab();
            return true;
        }

        return false;
    }

    private void FocusExploreCardAt(int index, bool prefetchAfterFocus = false)
    {
        if (index < 0 || index >= _viewModel.ExploreCards.Count)
            return;

        var seriesId = _viewModel.ExploreCards[index].Drama.SeriesId;
        _focusedExploreSeriesId = seriesId;
        if (_viewModel.IsLoadingMoreCatalog)
        {
            // 用户已经移动到新的目标卡片，加载完成后以这张卡片为准。
            _loadFocusSeriesId = seriesId;
            _loadFocusOffset = null;
            _exploreUserMovedDuringLoad = false;
        }

        var target = FindExploreCardButton(seriesId);
        if (target is null)
        {
            var rowIndex = index / _viewModel.ExploreColumnCount;
            ScrollExploreToRow(rowIndex);
            ExploreVirtualizedList.UpdateLayout();
            target = FindExploreCardButton(seriesId);
            if (target is null)
            {
                ExploreVirtualizedList.ScrollIntoView(rowIndex);
                ExploreVirtualizedList.UpdateLayout();
                target = FindExploreCardButton(seriesId);
            }
        }

        target?.Focus();
        if (prefetchAfterFocus)
            QueueExplorePrefetchCheck();
    }

    private void ScrollExploreToRow(int rowIndex)
    {
        _exploreScrollViewer ??= ExploreVirtualizedList.FindDescendantOfType<ScrollViewer>();
        var scrollViewer = _exploreScrollViewer;
        if (scrollViewer is null || _viewModel.ExploreRows.Count == 0)
        {
            ExploreVirtualizedList.ScrollIntoView(rowIndex);
            return;
        }

        // 首页每行高度一致，直接设置偏移比 ScrollIntoView 少一次内部布局循环。
        // ScrollIntoView 在行级虚拟化下会先测量/排列目标行再纠正滚动位置，
        // 遥控连续按键时这部分开销会直接表现为掉帧。
        var rowHeight = scrollViewer.Extent.Height / _viewModel.ExploreRows.Count;
        if (rowHeight <= 1)
        {
            ExploreVirtualizedList.ScrollIntoView(rowIndex);
            return;
        }

        var rowTop = rowIndex * rowHeight;
        var targetOffset = rowTop - Math.Max(0, (scrollViewer.Viewport.Height - rowHeight) / 2);
        var maxOffset = Math.Max(0, scrollViewer.Extent.Height - scrollViewer.Viewport.Height);
        scrollViewer.Offset = new Vector(
            scrollViewer.Offset.X,
            Math.Clamp(targetOffset, 0, maxOffset));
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
        var card = GetDramaCard(focused);
        if (card?.DataContext is not DramaCardViewModel focusedCard)
            return;

        var itemIndex = _viewModel.FindExploreItemIndex(focusedCard.Drama.SeriesId);
        if (!_viewModel.ShouldPrefetchExploreForFocus(itemIndex, GetExplorePrefetchLeadRows()))
            return;

        _isCheckingExplorePrefetch = true;
        _exploreLoadGeneration++;
        _loadFocusSeriesId = focusedCard.Drama.SeriesId;
        _loadFocusOffset = _exploreScrollViewer?.Offset;
        _exploreUserMovedDuringLoad = false;
        try
        {
            var loadTask = _viewModel.LoadMoreCatalogCommand.Execute().ToTask();
            if (!_viewModel.IsLoadingMoreCatalog && loadTask.IsCompleted)
            {
                // 锁竞争导致命令没有真正开始分页时，不要留下旧的焦点快照。
                _loadFocusSeriesId = null;
                _loadFocusOffset = null;
                _exploreUserMovedDuringLoad = false;
                return;
            }

            await loadTask;
        }
        finally
        {
            _isCheckingExplorePrefetch = false;
        }
    }

    /// <summary>
    /// 按电视实际可视区域计算提前量：大约一屏能显示几行，就提前几行预取。
    /// 最低两行，避免首屏只有一两行时用户一按方向键就走到末尾。
    /// </summary>
    private int GetExplorePrefetchLeadRows()
    {
        const int fallback = 2;
        if (_exploreScrollViewer is null || _viewModel.ExploreCards.Count == 0)
            return fallback;

        var card = ExploreVirtualizedList.GetVisualDescendants()
            .OfType<DramaCard>()
            .FirstOrDefault(x => x.DataContext is DramaCardViewModel
                                 && ExploreVirtualizedList.IsVisualAncestorOf(x)
                                 && x.Bounds.Height > 0);
        var rowHeight = card is { Bounds.Height: > 0 } ? card.Bounds.Height + 8 : 0;
        if (rowHeight <= 0)
            return fallback;

        var visibleRows = (int)Math.Floor(_exploreScrollViewer.Viewport.Height / rowHeight);
        return Math.Clamp(visibleRows, fallback, 6);
    }

    private void OnCatalogStateChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainWindowViewModel.SelectedCategory)
            or nameof(MainWindowViewModel.SelectedHomeTab)
            or nameof(MainWindowViewModel.SelectedRankingBoardId))
        {
            // 切换栏目/分类/榜单后旧列表已失效，不能再按旧剧集恢复焦点。
            _exploreLoadGeneration++;
            _loadFocusSeriesId = null;
            _loadFocusOffset = null;
            _exploreUserMovedDuringLoad = false;
            Dispatcher.UIThread.Post(() =>
            {
                if (_exploreScrollViewer is not null)
                    _exploreScrollViewer.Offset = default;
            });
        }

        if (e.PropertyName is nameof(MainWindowViewModel.IsLoadingCatalog)
            or nameof(MainWindowViewModel.HasMoreCatalog))
        {
            if (e.PropertyName == nameof(MainWindowViewModel.IsLoadingCatalog)
                && _viewModel.IsLoadingCatalog)
            {
                // 刷新/切换列表时旧焦点快照已失效，避免刷新完成后跳回旧剧集。
                _exploreLoadGeneration++;
                _loadFocusSeriesId = null;
                _loadFocusOffset = null;
                _exploreUserMovedDuringLoad = false;
            }
            Dispatcher.UIThread.Post(AttachExploreScrollViewer);
        }

        // 分页结束只处理“焦点确实丢了”的情况；如果焦点仍在卡片上，
        // RestoreExploreFocus 会直接返回，不会改变用户当前选中项。
        if (e.PropertyName == nameof(MainWindowViewModel.IsLoadingMoreCatalog)
            && !_viewModel.IsLoadingMoreCatalog)
        {
            var generation = _exploreLoadGeneration;
            Dispatcher.UIThread.Post(
                () => _ = RestoreExploreFocusAfterLoadAsync(generation),
                DispatcherPriority.Loaded);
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
        if (ExitConfirmOverlay.IsVisible)
        {
            HideExitConfirm();
            return true;
        }

        CancelPendingExploreFocusRestore();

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
            _backExitArmed = true;
            NavExploreButton.Focus();
            return true;
        }

        // 第一次返回键只把焦点移回默认位置，第二次才弹退出确认，
        // 避免列表/分页里连续按返回键时直接退出应用。
        if (!_backExitArmed)
        {
            _backExitArmed = true;
            NavExploreButton.Focus();
            return true;
        }

        ShowExitConfirm();
        return true;
    }

    private void ShowExitConfirm()
    {
        _backExitArmed = false;
        ExitConfirmOverlay.IsVisible = true;
        Dispatcher.UIThread.Post(() => ExitCancelButton.Focus(), DispatcherPriority.Loaded);
    }

    private void HideExitConfirm()
    {
        _backExitArmed = false;
        ExitConfirmOverlay.IsVisible = false;
        NavExploreButton.Focus();
    }

    private void OnExitCancelClick(object? sender, RoutedEventArgs e) => HideExitConfirm();

    private void OnExitConfirmClick(object? sender, RoutedEventArgs e)
        => MainActivity.Current?.Finish();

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
        if (e is { Action: KeyEventActions.Down })
        {
            // 用户再次操作后重新计算“返回键是否已经回到默认焦点”。
            if (e.KeyCode != Keycode.Back)
                _backExitArmed = false;

            // 用户按键后不再把焦点拉回分页加载前的位置。
            CancelPendingExploreFocusRestore();
        }

        if (e is { Action: KeyEventActions.Down }
            && !_viewModel.Player.IsOpen
            && _viewModel.IsExploreActive)
        {
            var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() as Visual;
            if ((e.KeyCode is Keycode.DpadUp or Keycode.DpadDown
                    or Keycode.DpadLeft or Keycode.DpadRight)
                && !IsActionElement(focused))
            {
                // 首页只有按钮/卡片是有效焦点；焦点落到根容器/滚动区/空白处时，
                // 任意方向键都先恢复到分类行或第一张卡片，避免遥控失灵。
                if (e.KeyCode == Keycode.DpadDown && _viewModel.ExploreCards.Count > 0)
                    FocusExploreCardAt(0);
                else
                    FocusSelectedHomeTab();
                return true;
            }

            if (focused is not null)
            {
                if (e.KeyCode == Keycode.DpadDown && TopNavBar.IsVisualAncestorOf(focused))
                {
                    FocusSelectedHomeTab();
                    return true;
                }

                if (e.KeyCode is Keycode.DpadUp or Keycode.DpadDown
                    && HandleExploreVerticalKey(e.KeyCode == Keycode.DpadDown))
                    return true;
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
            if (e.Action == KeyEventActions.Down)
            {
                var currentFocus = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();

                // 整页容器/滚动区一旦拿到焦点，任何方向键都先回到当前集，
                // 避免用户卡在“整个详情”上。
                if ((e.KeyCode is Keycode.DpadUp or Keycode.DpadDown
                        or Keycode.DpadLeft or Keycode.DpadRight
                        or Keycode.DpadCenter or Keycode.Enter)
                    && ShouldRecoverEpisodeFocus(currentFocus))
                {
                    return RecoverEpisodeFocus();
                }
            }

            // 详情面板打开时，左右键交给 Avalonia 在面板内移动焦点，
            // 不再触发快退/快进；上下键也用于面板内导航。
            if (e.KeyCode is Keycode.DpadUp or Keycode.DpadDown
                or Keycode.DpadLeft or Keycode.DpadRight
                or Keycode.DpadCenter or Keycode.Enter)
            {
                ResetPlayerDetailsIdleTimer();
            }

            // 分集列表使用虚拟化行，Avalonia 默认的空间导航在行未实现时
            // 容易跳空或跳到面板外；这里按 5 列网格显式上下移动。
            if ((e.KeyCode is Keycode.DpadUp or Keycode.DpadDown)
                && HandleEpisodeVerticalKey(e.KeyCode == Keycode.DpadDown))
                return true;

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
                _backExitArmed = false;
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
                    _recommendationFocusPending = false;
                    _recommendationFocusUserMoved = false;
                    _recommendationFocusTimeout.Stop();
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
                        () => _ = RestoreRecommendationFocusAsync(),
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
        _recommendationFocusPending = false;
        _recommendationFocusUserMoved = false;
        _recommendationFocusTimeout.Stop();
        _viewModel.Player.HideDetails();
        PlayerRoot.Focus();
    }

    private void ResetPlayerDetailsIdleTimer()
    {
        _playerDetailsHideTimer.Stop();
        if (_viewModel.Player.IsOpen && _viewModel.Player.IsDetailsVisible)
            _playerDetailsHideTimer.Start();
    }

    private void FocusCurrentPlayerEpisode()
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
        // 等 EpisodeRows 更新后再定位当前集；期间先停在推荐按钮上，
        // 避免焦点落到整页容器后上下键失效。
        if (_viewModel.Player.Episodes.Count == 0)
        {
            SkipToNextRecommendationButton.Focus();
            return;
        }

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
            var first = FindFirstEpisodeButton();
            if (first is not null)
                first.Focus();
            else
                SkipToNextRecommendationButton.Focus();
            return;
        }

        // 直接按行高滚动并同步完成布局，避免 ScrollIntoView/异步等待导致
        // 打开详情时先卡一下，也避免焦点在等待期间被虚拟化回收。
        ScrollEpisodeToRow(rowIndex);
        PlayerEpisodeList.UpdateLayout();
        if (_recommendationFocusPending)
        {
            _focusCurrentEpisodePending = false;
            return;
        }

        if (!_viewModel.Player.IsOpen || !_viewModel.Player.IsDetailsVisible)
            return;

        // 初次定位后把当前集所在行放到列表中间，这样打开详情后
        // 上/下键能立即切换可见的分集，而不是只能看到半格。
        CenterEpisodeRow(rowIndex);

        target = FindCurrentEpisodeButton();
        if (target is not null)
        {
            _focusCurrentEpisodePending = false;
            target.Focus();
            return;
        }

        _focusCurrentEpisodePending = false;
        var fallback = FindFirstEpisodeButton();
        if (fallback is not null)
            fallback.Focus();
        else
            SkipToNextRecommendationButton.Focus();
    }

    private void ScrollEpisodeToRow(int rowIndex)
    {
        var scrollViewer = PlayerEpisodeList.FindDescendantOfType<ScrollViewer>();
        var rows = _viewModel.Player.EpisodeRows;
        if (scrollViewer is null || rows.Count == 0)
        {
            PlayerEpisodeList.ScrollIntoView(rowIndex);
            return;
        }

        var rowHeight = scrollViewer.Extent.Height / rows.Count;
        if (rowHeight <= 1)
        {
            PlayerEpisodeList.ScrollIntoView(rowIndex);
            return;
        }

        var rowTop = rowIndex * rowHeight;
        var targetOffset = rowTop - Math.Max(0, (scrollViewer.Viewport.Height - rowHeight) / 2);
        var maxOffset = Math.Max(0, scrollViewer.Extent.Height - scrollViewer.Viewport.Height);
        scrollViewer.Offset = new Vector(
            scrollViewer.Offset.X,
            Math.Clamp(targetOffset, 0, maxOffset));
    }

    private void CenterEpisodeRow(int rowIndex)
    {
        if (rowIndex < 0 || rowIndex >= _viewModel.Player.EpisodeRows.Count)
            return;

        var scrollViewer = PlayerEpisodeList.FindDescendantOfType<ScrollViewer>();
        if (scrollViewer is null)
            return;

        var row = _viewModel.Player.EpisodeRows[rowIndex];
        var container = PlayerEpisodeList.GetVisualDescendants()
            .OfType<Avalonia.Controls.Presenters.ContentPresenter>()
            .FirstOrDefault(x => ReferenceEquals(x.DataContext, row));
        if (container is null)
            return;

        var position = container.TranslatePoint(new Point(0, 0), scrollViewer);
        if (position is null)
            return;

        var targetTop = scrollViewer.Offset.Y + position.Value.Y;
        var centered = targetTop - Math.Max(0, scrollViewer.Viewport.Height - container.Bounds.Height) / 2;
        var maxOffset = Math.Max(0, scrollViewer.Extent.Height - scrollViewer.Viewport.Height);
        scrollViewer.Offset = new Vector(
            scrollViewer.Offset.X,
            Math.Clamp(centered, 0, maxOffset));
    }

    private EpisodeCell? FindCurrentEpisodeButton() =>
        PlayerDetailsPanel.GetVisualDescendants()
            .OfType<EpisodeCell>()
            .FirstOrDefault(x => x.DataContext is EpisodeOptionViewModel { IsCurrent: true });

    private EpisodeCell? FindFirstEpisodeButton() =>
        PlayerEpisodeList.GetVisualDescendants()
            .OfType<EpisodeCell>()
            .FirstOrDefault(x => x.DataContext is EpisodeOptionViewModel);

    private EpisodeCell? FindEpisodeButton(EpisodeOptionViewModel episode) =>
        PlayerEpisodeList.GetVisualDescendants()
            .OfType<EpisodeCell>()
            .FirstOrDefault(x => ReferenceEquals(x.DataContext, episode));

    /// <summary>
    /// 分集列表按每行 5 个单元格构成网格。虚拟化只会实现屏幕附近的行，
    /// 默认空间导航在下一行尚未实现时会失败或跳出面板；这里显式计算目标行，
    /// 必要时先按行高滚动并同步布局，再聚焦目标单元格。
    /// </summary>
    private bool HandleEpisodeVerticalKey(bool moveDown)
    {
        if (!_viewModel.Player.IsDetailsVisible)
            return false;

        var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
        var cell = GetEpisodeCell(focused);
        if (cell?.DataContext is not EpisodeOptionViewModel episode
            || !PlayerEpisodeList.IsVisualAncestorOf(cell))
        {
            // 触控/鼠标点到空白处时焦点可能落到整页容器或滚动区，
            // 这时上下键必须把焦点拉回当前集，不能困在“整个详情”上。
            if (ShouldRecoverEpisodeFocus(focused))
                return RecoverEpisodeFocus();
            return false;
        }

        var position = FindEpisodePosition(episode);
        if (position is not { } current)
            return false;

        if (!moveDown && current.Row == 0)
        {
            // 第一行再向上：回到列表上方的推荐按钮，避免空间导航直接跳到“收起”。
            SkipToNextRecommendationButton.Focus();
            return true;
        }

        var targetRow = current.Row + (moveDown ? 1 : -1);
        if (targetRow < 0)
            return false;

        if (targetRow >= _viewModel.Player.EpisodeRows.Count)
        {
            // 最后一行继续向下保持焦点，不跳出面版。
            return true;
        }

        FocusEpisodeAt(targetRow, current.Column);
        return true;
    }

    private bool ShouldRecoverEpisodeFocus(IInputElement? focused)
    {
        // 焦点在普通按钮/分集单元格（上一集/下一集/收起等）时交给空间导航，
        // 不要抢走这些控件之间的上下移动。
        if (IsActionElement(focused))
            return false;

        if (focused is null || ReferenceEquals(focused, PlayerRoot))
            return true;

        if (focused is ScrollViewer)
            return true;

        var visual = focused as Visual;
        return visual is not null && PlayerDetailsPanel.IsVisualAncestorOf(visual);
    }

    private bool RecoverEpisodeFocus()
    {
        var episode = _viewModel.Player.Episodes.FirstOrDefault(x => x.IsCurrent)
            ?? _viewModel.Player.Episodes.FirstOrDefault();
        var position = episode is null ? null : FindEpisodePosition(episode);
        if (position is { } current)
        {
            FocusEpisodeAt(current.Row, current.Column);
            return true;
        }

        SkipToNextRecommendationButton.Focus();
        return true;
    }

    private (int Row, int Column)? FindEpisodePosition(EpisodeOptionViewModel episode)
    {
        var rows = _viewModel.Player.EpisodeRows;
        for (var row = 0; row < rows.Count; row++)
        {
            var items = rows[row].Items;
            for (var column = 0; column < items.Count; column++)
            {
                if (ReferenceEquals(items[column], episode))
                    return (row, column);
            }
        }

        return null;
    }

    private void FocusEpisodeAt(int rowIndex, int columnIndex)
    {
        if (!_viewModel.Player.IsOpen || !_viewModel.Player.IsDetailsVisible)
            return;

        var rows = _viewModel.Player.EpisodeRows;
        if (rowIndex < 0 || rowIndex >= rows.Count)
            return;

        var items = rows[rowIndex].Items;
        if (items.Count == 0)
            return;

        var targetEpisode = items[Math.Clamp(columnIndex, 0, items.Count - 1)];
        var target = FindEpisodeButton(targetEpisode);
        if (target is null)
        {
            // 目标行尚未被虚拟化容器实现。直接按行高设置滚动偏移，
            // 避免 ScrollIntoView 在行级虚拟化下反复测量/纠正造成掉帧。
            ScrollEpisodeToRow(rowIndex);
            PlayerEpisodeList.UpdateLayout();
            target = FindEpisodeButton(targetEpisode);
            if (target is null)
            {
                PlayerEpisodeList.ScrollIntoView(rowIndex);
                PlayerEpisodeList.UpdateLayout();
                target = FindEpisodeButton(targetEpisode);
            }
        }

        target?.Focus();
    }

    private void OnHidePlayerDetailsClick(object? sender, RoutedEventArgs e) => HidePlayerDetails();

    private void OnSkipToNextRecommendationClick(object? sender, RoutedEventArgs e)
    {
        // 先记录焦点保持意图，再执行命令；不能依赖命令执行与 Click 的先后顺序。
        _recommendationFocusPending = true;
        _recommendationFocusUserMoved = false;
        _focusCurrentEpisodePending = false;
        _recommendationFocusTimeout.Stop();
        _recommendationFocusTimeout.Start();
        ResetPlayerDetailsIdleTimer();
        SkipToNextRecommendationButton.Focus();
        ((ICommand)_viewModel.Player.SkipToNextRecommendationCommand).Execute(null);
        _ = RestoreRecommendationFocusAsync();
    }

    private async Task RestoreRecommendationFocusAsync()
    {
        if (!_recommendationFocusPending || _recommendationFocusRestoreRunning)
            return;

        _recommendationFocusRestoreRunning = true;
        try
        {
            // 推荐切换会清空并异步重建分集行，部分低端电视上布局时间超过 1 秒。
            // 在焦点保持窗口内持续检查，任何布局/虚拟化抢焦点都会被纠正回来；
            // 一旦用户主动按键，立即停止抢焦点。
            for (var attempt = 0; attempt < 45 && _recommendationFocusPending; attempt++)
            {
                if (!_viewModel.Player.IsOpen || !_viewModel.Player.IsDetailsVisible)
                {
                    _recommendationFocusPending = false;
                    _recommendationFocusTimeout.Stop();
                    return;
                }

                if (_recommendationFocusUserMoved)
                {
                    _recommendationFocusPending = false;
                    _recommendationFocusTimeout.Stop();
                    return;
                }

                var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
                if (!ReferenceEquals(focused, SkipToNextRecommendationButton))
                    SkipToNextRecommendationButton.Focus();

                await Task.Delay(attempt < 8 ? 60 : 200);
            }
        }
        finally
        {
            _recommendationFocusRestoreRunning = false;
        }
    }

    /// <summary>
    /// 电视端搜索框默认只读：焦点只表示“已选中”，不会唤起虚拟键盘。
    /// 按确定键后取消只读，并触发输入法重查询，让 Android 输入法挂载
    /// 文本输入客户端、弹出软键盘进入编辑状态。
    /// </summary>
    private void OnBrowseKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is Key.Up or Key.Down or Key.Left or Key.Right or Key.Enter or Key.Space)
        {
            _backExitArmed = false;
            CancelPendingExploreFocusRestore();
        }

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

        if (HandleExploreVerticalKey(e.Key == Key.Down))
            e.Handled = true;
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
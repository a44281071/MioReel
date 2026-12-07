using System.Reflection;
using Aviora.Presentation.Dialogs;
using Aviora.Presentation.Loadings;
using Aviora.Presentation.Toasts;
using MioReel.Core.Abstractions;
using MioReel.Core.Models;
using MioReel.Desktop.ViewModels;
using MioReel.Infrastructure.Services;
using ReactiveUI.Primitives;
using MioReel.Desktop.Services;
using MioReel.Desktop.Services.Hotkeys;
using Avalonia;

internal static class CatalogRegressionTests
{
    public static async Task RunAsync()
    {
        Avalonia.Skia.SkiaPlatform.Initialize();
        Assert(CatalogPrefetchPolicy.ShouldPrefetch(3000, 600, 800), "片库剩余两屏时提前加载");
        Assert(!CatalogPrefetchPolicy.ShouldPrefetch(6000, 600, 800), "远离阈值时不连续拉取全部片库");
        Assert(CatalogPrefetchPolicy.ShouldPrefetch(300, 0, 800), "片库不满一屏时主动补足数据");
        Assert(CatalogPrefetchPolicy.ShouldPrefetchForFocus(0, 4, 4), "焦点位于唯一一页时预加载下一页");
        Assert(!CatalogPrefetchPolicy.ShouldPrefetchForFocus(0, 8, 4), "焦点在上一页时不触发预加载");
        Assert(CatalogPrefetchPolicy.ShouldPrefetchForFocus(4, 8, 4), "焦点进入最后一页时预加载下一页");
        Assert(!CatalogPrefetchPolicy.ShouldPrefetchForFocus(3, 8, 4), "焦点在上一页末尾时仍不预加载");
        var gate = new CatalogPrefetchGate();
        Assert(gate.TryStart(4000, 3000, 800), "首次进入预加载阈值允许加载一次");
        Assert(Enumerable.Range(1, 100).All(i => !gate.TryStart(4000 + i * 100, 3000 + i * 100, 800)),
            "停在底部时列表增长和滚动锚定不会连续请求");
        gate.RequestLoad();
        Assert(gate.TryStart(5000, 4000, 800) && !gate.TryStart(6000, 5000, 800), "新的滚动操作只允许一次后续加载");
        gate.RequestLoad();
        gate.RequestLoad();
        Assert(gate.TryStart(5000, 4000, 800) && !gate.TryStart(5000, 4000, 800), "加载中的多个滚动输入合并为一个待处理请求");
        gate.RequestLoad();
        Assert(!gate.TryStart(10000, 0, 800) && gate.TryStart(10000, 8500, 800), "提前收到滚动输入仍需达到阈值才加载");
        gate.Reset();
        Assert(gate.TryStart(4000, 3000, 800), "刷新片库后恢复一次初始预加载机会");
        var settings = new InMemorySettingsService();
        settings.Update(settings.Current with
        {
            NormalWindow = new WindowPlacement(100, 120, 1260, 780),
            MiniWindow = new WindowPlacement(1500, 240, 360, 640)
        });
        var source = new CatalogSource((_, page, _) => Task.FromResult(new CatalogPageResult(
            page == 1 ? Items(1, 60).Concat(Items(1, 3)).ToList() : Items(50, 30), page == 1, true)));
        var vm = CreateCategory(source);
        await WaitUntil(() => !vm.IsLoadingCatalog);
        Assert(vm.ExploreCards.Count == 60, "片库首屏过滤同页重复剧目");
        await vm.LoadMoreCatalogCommand.Execute().ToTask();
        Assert(vm.ExploreCards.Count == 79, "分页过滤跨页重叠剧目");
        AssertRows(vm, "分页追加后显示行和剧目列表一致");
        vm.UpdateExploreColumns(600);
        AssertRows(vm, "窗口列数变化后没有重复或遗漏");

        var pendingPage = new TaskCompletionSource<CatalogPageResult>();
        source = new CatalogSource((_, page, _) => page == 1
            ? Task.FromResult(new CatalogPageResult(Items(1, 10), true, true))
            : pendingPage.Task);
        vm = CreateCategory(source);
        await WaitUntil(() => source.Requests.Count == 2);
        var more = vm.LoadMoreCatalogCommand.Execute().ToTask();
        Assert(source.Requests.Count(x => x.Page == 2) == 1, "首屏预取期间加载更多不会重复请求同页");
        pendingPage.SetResult(new CatalogPageResult(Items(15, 30), false, true));
        await more;
        await WaitUntil(() => !vm.IsLoadingMoreCatalog && !vm.IsLoadingCatalog);
        Assert(vm.ExploreCards.Count == 40, "自动预取与加载更多交错时剧目保持唯一");
        AssertRows(vm, "自动预取后显示行没有重复剧目");

        var stalePage = new TaskCompletionSource<CatalogPageResult>();
        var refreshedPage = new TaskCompletionSource<CatalogPageResult>();
        var firstPageRequests = 0;
        source = new CatalogSource((_, page, _) => page == 2 ? stalePage.Task
            : ++firstPageRequests == 1
                ? Task.FromResult(new CatalogPageResult(Items(1, 60), true, true))
                : refreshedPage.Task);
        vm = CreateCategory(source);
        more = vm.LoadMoreCatalogCommand.Execute().ToTask();
        await vm.LoadMoreCatalogCommand.Execute().ToTask();
        Assert(source.Requests.Count(x => x.Page == 2) == 1, "连续触发加载更多只发送一次分页请求");
        var refresh = vm.RefreshCatalogCommand.Execute().ToTask();
        stalePage.SetResult(new CatalogPageResult(Items(50, 30), true, true));
        await more;
        Assert(vm.IsLoadingCatalog && vm.IsLoadingMoreCatalog, "过期分页请求结束不会解除刷新中的加载锁");
        await vm.LoadMoreCatalogCommand.Execute().ToTask();
        Assert(source.Requests.Count == 3, "刷新期间不会启动额外分页请求");
        refreshedPage.SetResult(new CatalogPageResult(Items(101, 60), false, true));
        await refresh;
        Assert(vm.ExploreCards.Select(x => x.Drama.SeriesId).SequenceEqual(Items(101, 60).Select(x => x.SeriesId)), "刷新后丢弃旧分页响应");
        AssertRows(vm, "刷新后的显示行只包含新列表");

        var home = new HomeSource();
        vm = Create(home);
        await vm.SelectHomeTabCommand.Execute(HomeTab.Recommend).ToTask();
        await WaitUntil(() => !vm.IsLoadingCatalog
            && vm.SelectedHomeTab == HomeTab.Recommend
            && vm.ExploreCards.Count == 24);
        Assert(vm.ExploreCards.Count == 24, "推荐流首屏加载");
        await vm.LoadMoreCatalogCommand.Execute().ToTask();
        Assert(vm.ExploreCards.Count == 48, "推荐流滚动加载下一页");
        Assert(home.FeedRequests.Any(x => x.Page == 2 && x.Scope == "scope-1"), "推荐流翻页回传 scope 游标");

        await vm.SelectHomeTabCommand.Execute(HomeTab.Category).ToTask();
        Assert(vm.SelectedHomeTab == HomeTab.Category && vm.ExploreCards.Count == 3, "切换到分类栏目加载分类剧目");

        await vm.SelectHomeTabCommand.Execute(HomeTab.Ranking).ToTask();
        Assert(vm.SelectedHomeTab == HomeTab.Ranking
            && vm.RankingBoards.Count == 2
            && vm.SelectedRankingBoardId == "board-1"
            && vm.ExploreCards.Count == 5, "榜单栏目加载榜单并默认选中首个榜单");

        var secondBoard = vm.RankingBoards[1];
        await vm.SelectRankingBoardCommand.Execute(secondBoard).ToTask();
        Assert(secondBoard.IsSelected
            && vm.SelectedRankingBoardId == "board-2"
            && vm.ExploreCards.Count == 4, "切换榜单后加载对应榜单内容");

        // 网关的 limit 不等于实际 page size 时，首屏最多额外补三页，避免只有一两行内容。
        var small = new SmallHomeSource();
        vm = Create(small);
        await vm.SelectHomeTabCommand.Execute(HomeTab.Recommend).ToTask();
        await WaitUntil(() => !vm.IsLoadingCatalog && !vm.IsLoadingMoreCatalog);
        Assert(small.FeedRequests.Count is >= 2 and <= 4 && vm.ExploreCards.Count >= 12,
            "推荐首屏按同一接口自动补足两到三页");
        var prefetchStart = vm.ExploreCards.Count - vm.ExploreColumnCount * 2;
        Assert(prefetchStart > 0
            && !vm.ShouldPrefetchExploreForFocus(prefetchStart - 1)
            && vm.ShouldPrefetchExploreForFocus(prefetchStart)
            && !vm.ShouldPrefetchExploreForFocus(vm.ExploreCards.Count - vm.ExploreColumnCount * 3 - 1),
            "预取在焦点进入末尾约两行时触发，不会等到最后一两项或在中段反复加载");

        await vm.SelectHomeTabCommand.Execute(HomeTab.Category).ToTask();
        await WaitUntil(() => !vm.IsLoadingCatalog && !vm.IsLoadingMoreCatalog);
        Assert(small.CatalogRequests.Count is >= 2 and <= 4 && vm.ExploreCards.Count >= 12,
            "分类首屏按同一接口自动补足两到三页");

        await vm.SelectHomeTabCommand.Execute(HomeTab.Ranking).ToTask();
        await WaitUntil(() => !vm.IsLoadingCatalog && !vm.IsLoadingMoreCatalog);
        Assert(small.RankingRequests.Count is >= 2 and <= 4 && vm.ExploreCards.Count >= 12,
            "榜单首屏按同一接口自动补足两到三页");

        // 网关一页只有少量数据时，一次“加载更多”应连续补页到约三行，
        // 避免焦点每移动一两张卡片就触发一次分页请求。
        var batchSource = new CatalogSource((_, page, _) =>
            Task.FromResult(new CatalogPageResult(Items(page * 100, 4), page < 20, true)));
        vm = CreateCategory(batchSource);
        await WaitUntil(() => !vm.IsLoadingCatalog && !vm.IsLoadingMoreCatalog);
        var batchStartCount = vm.ExploreCards.Count;
        var batchStartRequests = batchSource.Requests.Count;
        await vm.LoadMoreCatalogCommand.Execute().ToTask();
        await WaitUntil(() => !vm.IsLoadingCatalog && !vm.IsLoadingMoreCatalog);
        Assert(batchSource.Requests.Count - batchStartRequests >= 3
            && vm.ExploreCards.Count - batchStartCount >= vm.ExploreColumnCount * 3,
            "加载更多一次连续补足约三行内容");

        vm = Create(source, settings);
        vm.DefaultQuality = 720;
        Assert(settings.Current.NormalWindow?.X == 100 && settings.Current.MiniWindow?.X == 1500, "修改画质设置不会覆盖大小窗各自的位置记录");
        var fitted = WindowPlacementPolicy.Fit(new WindowPlacement(4000, -900, 360, 640), new PixelRect(0, 0, 1920, 1080), 1, true);
        Assert(fitted.X == 1560 && fitted.Y == 0, "显示器变化后小窗还原到可见工作区");
        fitted = WindowPlacementPolicy.Fit(new WindowPlacement(-1800, 100, 900, 600), new PixelRect(-1920, 0, 1920, 1080), 1.5, false);
        Assert(fitted.X == -1800 && fitted.Y == 100, "窗口位置兼容负坐标及不同缩放比例");

        var workArea = new PixelRect(0, 0, 1920, 1080);
        var bounds16x9 = WindowPlacementPolicy.GetMiniSizeBounds(workArea, 1.0, 16.0 / 9.0);
        Assert(bounds16x9.MinHeight == 162 && bounds16x9.MinWidth == 288, "横屏小窗最小尺寸按16:9等比缩放");
        var bounds9x16 = WindowPlacementPolicy.GetMiniSizeBounds(workArea, 1.0, 9.0 / 16.0);
        Assert(bounds9x16.MinWidth == 288 && bounds9x16.MinHeight == 512, "竖屏小窗最小尺寸按9:16等比缩放");

        var miniLandscape = WindowPlacementPolicy.FitMiniForAspect(
            new WindowPlacement(1500, 240, 360, 640), new PixelPoint(100, 100), null, workArea, 1.0, 1920, 1080);
        Assert(miniLandscape.Width == 640 && miniLandscape.Height == 360 && miniLandscape.X == 1280, "竖屏小窗切横屏视频时按视频比例重构尺寸并贴齐工作区");

        var scaledUp = WindowPlacementPolicy.ScaleMiniPlacement(miniLandscape, 1.25, workArea, 1.0, 1920, 1080);
        Assert(scaledUp.Width == 800 && scaledUp.Height == 450, "小窗放大保持视频16:9尺寸比例");
        var scaledDown = WindowPlacementPolicy.ScaleMiniPlacement(miniLandscape, 0.2, workArea, 1.0, 1920, 1080);
        Assert(scaledDown.Width == 288 && scaledDown.Height == 162, "小窗缩小到最小边界仍保持16:9比例");

        var snappedRight = WindowPlacementPolicy.SnapMiniDimensions(
            480, 600, WindowPlacementPolicy.EdgeRight, 288, 512, 607, 1080, 9.0 / 16.0);
        Assert(snappedRight.ClientWidth == 480 && snappedRight.ClientHeight == 853, "拖动小窗右边沿按竖屏视频比例联动高度");
        var snappedTop = WindowPlacementPolicy.SnapMiniDimensions(
            400, 270, WindowPlacementPolicy.EdgeTop, 288, 162, 1920, 1080, 16.0 / 9.0);
        Assert(snappedTop.ClientHeight == 270 && snappedTop.ClientWidth == 480, "拖动小窗上边沿按横屏视频比例联动宽度");
        var corner1 = WindowPlacementPolicy.SnapMiniDimensions(
            370, 642, WindowPlacementPolicy.EdgeBottomRight, 288, 512, 607, 1080, 9.0 / 16.0);
        var corner2 = WindowPlacementPolicy.SnapMiniDimensions(
            371, 643, WindowPlacementPolicy.EdgeBottomRight, 288, 512, 607, 1080, 9.0 / 16.0);
        Assert(corner2.ClientWidth >= corner1.ClientWidth && corner2.ClientHeight >= corner1.ClientHeight, "拖动小窗角点连续放大保持单调递增不抖动");
    }

    private static MainWindowViewModel CreateCategory(IDramaCatalogService source, ISettingsService? settingsOverride = null)
    {
        var vm = Create(source, settingsOverride);
        _ = vm.SelectHomeTabCommand.Execute(HomeTab.Category).ToTask();
        return vm;
    }

    private static MainWindowViewModel Create(IDramaCatalogService source, ISettingsService? settingsOverride = null)
    {
        var history = new InMemoryHistoryService();
        var settings = settingsOverride ?? new InMemorySettingsService();
        var toast = DispatchProxy.Create<IToastService, NoopProxy>();
        var player = new PlayerViewModel(source, new ProxyStub(), history, settings, toast);
        return new MainWindowViewModel(source, history, new InMemoryDownloadService(), settings,
            DispatchProxy.Create<IDialogService, NoopProxy>(), DispatchProxy.Create<ILoadingService, NoopProxy>(), toast,
            new NullGlobalHotkeyService("test"), player);
    }

    private static List<DramaItem> Items(int first, int count) => Enumerable.Range(first, count)
        .Select(i => new DramaItem($"series-{i}", $"剧目 {i}", "", 3, "", "", [], "2026", DramaCategory.All, "#000000", "#FFFFFF")).ToList();

    private static void AssertRows(MainWindowViewModel vm, string description) => Assert(
        vm.ExploreRows.SelectMany(x => x.Items).SequenceEqual(vm.ExploreCards)
        && vm.ExploreCards.Select(x => x.Drama.SeriesId).Distinct().Count() == vm.ExploreCards.Count, description);

    private static void Assert(bool condition, string description)
    {
        if (!condition) throw new Exception("FAIL: " + description);
        Console.WriteLine("PASS: " + description);
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!condition()) await Task.Delay(10, timeout.Token);
    }

    private sealed class ProxyStub : IMediaStreamProxyService
    {
        public Task<Uri> PreparePlayableUriAsync(ResolvedStreamInfo stream, CancellationToken ct = default) => throw new NotSupportedException();
        public void ReleaseSession(Uri? uri) { }
        public void Dispose() { }
    }

    private sealed class HomeSource : IDramaCatalogService
    {
        public List<(string Scope, int Page)> FeedRequests { get; } = [];
        public List<(string Board, int Page)> RankingRequests { get; } = [];
        public bool IsLastRequestLive => true;

        public Task<FeedPageResult> GetFeedPageAsync(string scope, int page = 1, int limit = 40, CancellationToken ct = default)
        {
            FeedRequests.Add((scope, page));
            return Task.FromResult(page switch
            {
                1 => new FeedPageResult(Items(1, 24), true, "scope-1", true),
                _ => new FeedPageResult(Items(25, 24), false, "scope-1", true)
            });
        }

        public Task<CatalogPageResult> GetCatalogPageAsync(DramaCategory category, int page = 1, int limit = 40, CancellationToken ct = default)
            => Task.FromResult(new CatalogPageResult(Items(100, 3), false, true));

        public Task<IReadOnlyList<RankingBoardItem>> GetRankingBoardsAsync(CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<RankingBoardItem>>(
            [
                new("board-1", "热播榜", "全站热播", "hongguo"),
                new("board-2", "新剧榜", "最新上线", "hongguo")
            ]);

        public Task<CatalogPageResult> GetRankingPageAsync(string boardId, int page = 1, int limit = 40, CancellationToken ct = default)
        {
            RankingRequests.Add((boardId, page));
            return Task.FromResult(boardId == "board-2"
                ? new CatalogPageResult(Items(300, 4), false, true)
                : new CatalogPageResult(Items(200, 5), false, true));
        }

        public Task<IReadOnlyList<DramaItem>> GetCatalogAsync(DramaCategory category, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<DramaItem>> SearchAsync(string query, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<EpisodeItem>> GetEpisodesAsync(string seriesId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ResolvedStreamInfo> ResolveEpisodeAsync(string seriesId, int episodeNo, int quality = 1080, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<GatewayHealthResult> TestConnectionAsync(string gatewayBaseUrl, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class SmallHomeSource : IDramaCatalogService
{
    public List<(string Scope, int Page)> FeedRequests { get; } = [];
    public List<int> CatalogRequests { get; } = [];
    public List<(string Board, int Page)> RankingRequests { get; } = [];
    public bool IsLastRequestLive => true;

    public Task<FeedPageResult> GetFeedPageAsync(string scope, int page = 1, int limit = 40, CancellationToken ct = default)
    {
        FeedRequests.Add((scope, page));
        return Task.FromResult(page switch
        {
            1 => new FeedPageResult(Items(1, 2), true, "small-scope", true),
            2 => new FeedPageResult(Items(3, 5), true, "small-scope", true),
            3 => new FeedPageResult(Items(8, 6), true, "small-scope", true),
            _ => new FeedPageResult(Items(14, 6), page < 5, "small-scope", true)
        });
    }

    public Task<CatalogPageResult> GetCatalogPageAsync(DramaCategory category, int page = 1, int limit = 40, CancellationToken ct = default)
    {
        CatalogRequests.Add(page);
        return Task.FromResult(new CatalogPageResult(Items(100 + page * 10, 4), page < 4, true));
    }

    public Task<IReadOnlyList<RankingBoardItem>> GetRankingBoardsAsync(CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<RankingBoardItem>>([new("small-board", "小榜单", "", "hongguo")]);

    public Task<CatalogPageResult> GetRankingPageAsync(string boardId, int page = 1, int limit = 40, CancellationToken ct = default)
    {
        RankingRequests.Add((boardId, page));
        return Task.FromResult(new CatalogPageResult(Items(200 + page * 10, 4), page < 4, true));
    }

    public Task<IReadOnlyList<DramaItem>> GetCatalogAsync(DramaCategory category, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<IReadOnlyList<DramaItem>> SearchAsync(string query, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<IReadOnlyList<EpisodeItem>> GetEpisodesAsync(string seriesId, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<ResolvedStreamInfo> ResolveEpisodeAsync(string seriesId, int episodeNo, int quality = 1080, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<GatewayHealthResult> TestConnectionAsync(string gatewayBaseUrl, CancellationToken ct = default) => throw new NotSupportedException();
}

private sealed class CatalogSource(Func<DramaCategory, int, CancellationToken, Task<CatalogPageResult>> load) : IDramaCatalogService
    {
        public List<(DramaCategory Category, int Page)> Requests { get; } = [];
        public bool IsLastRequestLive => true;
        public Task<CatalogPageResult> GetCatalogPageAsync(DramaCategory category, int page = 1, int limit = 40, CancellationToken ct = default)
        {
            Requests.Add((category, page));
            return load(category, page, ct);
        }
        public Task<IReadOnlyList<DramaItem>> GetCatalogAsync(DramaCategory category, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<DramaItem>> SearchAsync(string query, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<EpisodeItem>> GetEpisodesAsync(string seriesId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ResolvedStreamInfo> ResolveEpisodeAsync(string seriesId, int episodeNo, int quality = 1080, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<GatewayHealthResult> TestConnectionAsync(string gatewayBaseUrl, CancellationToken ct = default) => throw new NotSupportedException();
    }
}

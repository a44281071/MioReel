namespace MioReel.Desktop.Services;

public static class CatalogPrefetchPolicy
{
    public static bool ShouldPrefetch(double extentHeight, double offsetY, double viewportHeight) =>
        viewportHeight > 0 && extentHeight - offsetY - viewportHeight <= Math.Max(1000, viewportHeight * 2);

    /// <summary>
    /// TV 列表按焦点位置预加载：焦点进入已加载数据的最后一页时才请求下一页，
    /// 避免用户按上下键移动焦点时反复触发加载。
    /// </summary>
    public static bool ShouldPrefetchForFocus(int focusedRowIndex, int loadedRowCount, int rowsPerPage) =>
        focusedRowIndex >= 0
        && loadedRowCount > 0
        && rowsPerPage > 0
        && focusedRowIndex >= Math.Max(0, loadedRowCount - rowsPerPage);
}

/// <summary>Layout changes may recheck the threshold, but only user input may grant another load.</summary>
public sealed class CatalogPrefetchGate
{
    private bool _hasRequest = true;

    public void RequestLoad() => _hasRequest = true;
    public void Reset() => _hasRequest = true;
    public void ConsumeRequest() => _hasRequest = false;

    public bool TryStart(double extentHeight, double offsetY, double viewportHeight)
    {
        if (!_hasRequest || !CatalogPrefetchPolicy.ShouldPrefetch(extentHeight, offsetY, viewportHeight)) return false;
        _hasRequest = false;
        return true;
    }
}

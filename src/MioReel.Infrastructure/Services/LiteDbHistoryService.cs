using System.Diagnostics;
using LiteDB;
using MioReel.Core.Abstractions;
using MioReel.Core.Models;
using MioReel.Core.Serialization;

namespace MioReel.Infrastructure.Services;

/// <summary>
/// 使用 LiteDB 按文档增量保存浏览历史。播放进度每 5 秒更新时只写入当前这一条记录，
/// 不再像旧的 JSON 实现那样反复序列化并覆盖整个历史文件。
/// </summary>
public sealed class LiteDbHistoryService : IHistoryService, IDisposable
{
    private const int MaxRecords = 500;
    private const string CollectionName = "history";

    private readonly object _gate = new();
    private readonly object _writeGate = new();
    private readonly LiteDatabase _db;
    private readonly ILiteCollection<BsonDocument> _collection;
    private readonly List<HistoryRecord> _records;
    private bool _disposed;

    public LiteDbHistoryService()
        : this(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MioReel", "history.db"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MioReel", "history.json"))
    {
    }

    public LiteDbHistoryService(string databasePath, string? legacyJsonPath = null)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(databasePath));
        if (!string.IsNullOrWhiteSpace(directory))
            Directory.CreateDirectory(directory);

        _db = OpenDatabase(databasePath);
        _collection = _db.GetCollection(CollectionName);

        MigrateLegacyJson(legacyJsonPath);
        _records = LoadRecords();
        TrimOverflowInDatabase();
    }

    private static LiteDatabase OpenDatabase(string databasePath)
    {
        try
        {
            return new LiteDatabase(databasePath);
        }
        catch (Exception ex) when (ex is LiteException or IOException or UnauthorizedAccessException)
        {
            // 数据库损坏时保留现场并重新建库，避免一条坏记录导致整个应用无法启动。
            Trace.TraceWarning("打开浏览历史数据库失败，尝试重建：{0}", ex.Message);
            BackupCorruptDatabase(databasePath);
            try
            {
                return new LiteDatabase(databasePath);
            }
            catch (Exception retryEx) when (retryEx is LiteException or IOException or UnauthorizedAccessException)
            {
                // 磁盘只读、空间不足或文件被占用时退化为内存库，至少保证本次使用不受影响。
                Trace.TraceWarning("无法重建浏览历史数据库，使用内存历史：{0}", retryEx.Message);
                return new LiteDatabase(":memory:");
            }
        }
    }

    private static void BackupCorruptDatabase(string databasePath)
    {
        var fullPath = Path.GetFullPath(databasePath);
        var directory = Path.GetDirectoryName(fullPath) ?? string.Empty;
        var name = Path.GetFileNameWithoutExtension(fullPath);
        var extension = Path.GetExtension(fullPath);
        var stamp = DateTime.UtcNow.ToString("yyyyMMddHHmmss");

        // LiteDB 的日志/临时文件是在主文件名后插入 -log / -tmp，例如 history-log.db。
        foreach (var file in new[]
                 {
                     fullPath,
                     Path.Combine(directory, name + "-log" + extension),
                     Path.Combine(directory, name + "-tmp" + extension)
                 })
        {
            if (!File.Exists(file))
                continue;

            try
            {
                File.Move(file, $"{file}.corrupt-{stamp}", overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Trace.TraceWarning("备份损坏的历史数据库失败：{0}", ex.Message);
            }
        }
    }

    public IReadOnlyList<HistoryRecord> GetHistory()
    {
        lock (_gate)
            return _records.OrderByDescending(x => x.WatchedAt).ToList();
    }

    public void RecordWatch(DramaItem drama, int episodeNo, int progressPercent, double positionSeconds = 0, double durationSeconds = 0)
    {
        var record = new HistoryRecord(
            drama,
            Math.Max(1, episodeNo),
            Math.Clamp(progressPercent, 0, 100),
            DateTimeOffset.Now,
            NormalizeSeconds(positionSeconds),
            NormalizeSeconds(durationSeconds));

        string[] overflow;
        lock (_writeGate)
        {
            lock (_gate)
            {
                _records.RemoveAll(x => x.Drama.SeriesId == drama.SeriesId);
                _records.Insert(0, record);
                if (_records.Count > MaxRecords)
                {
                    overflow = _records.Skip(MaxRecords).Select(x => x.Drama.SeriesId).ToArray();
                    _records.RemoveRange(MaxRecords, _records.Count - MaxRecords);
                }
                else
                {
                    overflow = [];
                }
            }

            Persist(() =>
            {
                _collection.Upsert(ToDocument(record));
                foreach (var id in overflow)
                    _collection.Delete(id);
            });
        }
    }

    public void Remove(string seriesId)
    {
        lock (_writeGate)
        {
            lock (_gate)
                _records.RemoveAll(x => x.Drama.SeriesId == seriesId);

            Persist(() => _collection.Delete(seriesId));
        }
    }

    public void Clear()
    {
        lock (_writeGate)
        {
            lock (_gate)
                _records.Clear();

            Persist(() => _collection.DeleteAll());
        }
    }

    public void Dispose()
    {
        lock (_writeGate)
        {
            if (_disposed)
                return;
            _disposed = true;
            _db.Dispose();
        }
    }

    private List<HistoryRecord> LoadRecords()
    {
        var records = new List<HistoryRecord>();
        try
        {
            foreach (var document in _collection.FindAll())
            {
                var record = ToRecord(document);
                if (record is not null)
                    records.Add(record);
            }
        }
        catch (Exception ex)
        {
            Trace.TraceWarning("读取浏览历史数据库失败：{0}", ex.Message);
        }

        return records
            .OrderByDescending(x => x.WatchedAt)
            .Take(MaxRecords)
            .ToList();
    }

    private void TrimOverflowInDatabase()
    {
        if (_records.Count < MaxRecords)
            return;

        var keep = _records.Take(MaxRecords).Select(x => x.Drama.SeriesId).ToHashSet(StringComparer.Ordinal);
        try
        {
            var stale = _collection.FindAll()
                .Select(x => GetString(x, "_id"))
                .Where(id => !string.IsNullOrEmpty(id) && !keep.Contains(id))
                .ToArray();
            foreach (var id in stale)
                _collection.Delete(id);
        }
        catch (Exception ex)
        {
            Trace.TraceWarning("整理浏览历史数据库失败：{0}", ex.Message);
        }
    }

    private void MigrateLegacyJson(string? legacyJsonPath)
    {
        if (string.IsNullOrWhiteSpace(legacyJsonPath) || !File.Exists(legacyJsonPath))
            return;

        try
        {
            if (_collection.Count() > 0)
                return;

            var legacy = System.Text.Json.JsonSerializer.Deserialize(
                File.ReadAllText(legacyJsonPath),
                MioReelJsonContext.Default.ListHistoryRecord) ?? [];

            var records = legacy
                .Where(x => x?.Drama is not null && !string.IsNullOrWhiteSpace(x.Drama.SeriesId))
                .OrderByDescending(x => x.WatchedAt)
                .DistinctBy(x => x.Drama.SeriesId)
                .Take(MaxRecords)
                .ToArray();
            if (records.Length == 0)
                return;

            _db.BeginTrans();
            try
            {
                foreach (var record in records)
                    _collection.Upsert(ToDocument(record));
                _db.Commit();
            }
            catch
            {
                _db.Rollback();
                throw;
            }

            // 导入成功后保留一份备份，避免降级或排查问题时丢失旧数据。
            try
            {
                File.Move(legacyJsonPath, legacyJsonPath + ".migrated", overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Trace.TraceWarning("归档旧历史文件失败：{0}", ex.Message);
            }
        }
        catch (Exception ex)
        {
            // 旧文件损坏或不可读时保持原有历史为空，不能让应用启动失败。
            Trace.TraceWarning("迁移旧浏览历史失败：{0}", ex.Message);
        }
    }

    private void Persist(Action action)
    {
        if (_disposed)
            return;

        try
        {
            action();
        }
        catch (Exception ex)
        {
            // 历史保存失败不应打断播放，下次 5 秒保存会再次尝试。
            Trace.TraceWarning("保存浏览历史失败：{0}", ex.Message);
        }
    }

    private static BsonDocument ToDocument(HistoryRecord record)
    {
        var drama = record.Drama;
        var tags = new BsonArray();
        foreach (var tag in drama.Tags)
            tags.Add(tag ?? string.Empty);

        return new BsonDocument
        {
            ["_id"] = drama.SeriesId,
            ["title"] = drama.Title ?? string.Empty,
            ["coverUrl"] = drama.CoverUrl ?? string.Empty,
            ["episodeCount"] = drama.EpisodeCount,
            ["remark"] = drama.Remark ?? string.Empty,
            ["intro"] = drama.Intro ?? string.Empty,
            ["tags"] = tags,
            ["year"] = drama.Year ?? string.Empty,
            ["category"] = (int)drama.Category,
            ["accentPrimary"] = drama.AccentPrimaryHex ?? string.Empty,
            ["accentSecondary"] = drama.AccentSecondaryHex ?? string.Empty,
            ["lastEpisodeNo"] = record.LastEpisodeNo,
            ["progressPercent"] = record.ProgressPercent,
            ["watchedAt"] = record.WatchedAt.ToUnixTimeMilliseconds(),
            ["positionSeconds"] = record.PositionSeconds,
            ["durationSeconds"] = record.DurationSeconds
        };
    }

    private static HistoryRecord? ToRecord(BsonDocument document)
    {
        var seriesId = GetString(document, "_id");
        if (string.IsNullOrWhiteSpace(seriesId))
            return null;

        var drama = new DramaItem(
            seriesId,
            GetString(document, "title"),
            GetString(document, "coverUrl"),
            GetInt32(document, "episodeCount"),
            GetString(document, "remark"),
            GetString(document, "intro"),
            GetTags(document),
            GetString(document, "year"),
            (DramaCategory)GetInt32(document, "category"),
            GetString(document, "accentPrimary"),
            GetString(document, "accentSecondary"));

        var watchedAt = GetInt64(document, "watchedAt");
        return new HistoryRecord(
            drama,
            GetInt32(document, "lastEpisodeNo"),
            GetInt32(document, "progressPercent"),
            watchedAt > 0
                ? DateTimeOffset.FromUnixTimeMilliseconds(watchedAt).ToLocalTime()
                : DateTimeOffset.MinValue,
            GetDouble(document, "positionSeconds"),
            GetDouble(document, "durationSeconds"));
    }

    private static string GetString(BsonDocument document, string key)
        => document.TryGetValue(key, out var value) && value.IsString ? value.AsString : string.Empty;

    private static int GetInt32(BsonDocument document, string key)
    {
        if (!document.TryGetValue(key, out var value))
            return 0;
        return value.IsInt32 ? value.AsInt32 : value.IsInt64 ? (int)value.AsInt64 : 0;
    }

    private static long GetInt64(BsonDocument document, string key)
    {
        if (!document.TryGetValue(key, out var value))
            return 0;
        return value.IsInt64 ? value.AsInt64 : value.IsInt32 ? value.AsInt32 : 0;
    }

    private static double GetDouble(BsonDocument document, string key)
    {
        if (!document.TryGetValue(key, out var value))
            return 0;
        return value.IsDouble ? value.AsDouble : value.IsInt32 ? value.AsInt32 : value.IsInt64 ? value.AsInt64 : 0;
    }

    private static string[] GetTags(BsonDocument document)
    {
        if (!document.TryGetValue("tags", out var value) || !value.IsArray)
            return [];

        return value.AsArray
            .Where(x => x.IsString && !string.IsNullOrWhiteSpace(x.AsString))
            .Select(x => x.AsString)
            .ToArray();
    }

    private static double NormalizeSeconds(double value) => double.IsFinite(value) ? Math.Max(0, value) : 0;
}
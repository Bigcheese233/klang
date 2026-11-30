using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Klang_WinUI.Models;

namespace Klang_WinUI.Services.Cloud;

[JsonSourceGenerationOptions(WriteIndented = false, PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(List<OnlineTrackSnapshot>))]
internal partial class CloudListJsonContext : JsonSerializerContext
{
}

/// <summary>
/// 云端歌单内容的本地缓存：打开过的歌单下次先显示缓存，同时在后台向平台要最新的，变了再换上。
/// 网易云的歌单详情接口一次要 1.5~5 秒（实测，主要是服务器处理时间），缓存后再打开是瞬间的。
/// 内存里一份，磁盘上（数据目录 cloud_lists）一份，重启后也能立即显示。只存歌名、歌手这些列表信息。
/// </summary>
internal static class CloudListCache
{
    private static readonly ConcurrentDictionary<string, List<OnlineTrackSnapshot>> _mem = new();

    private static string Dir => Path.Combine(StateService.ResolveDataDirectory(), "cloud_lists");

    private static string FileFor(string key)
    {
        var safe = string.Concat(key.Select(c => char.IsLetterOrDigit(c) || c is '_' or '-' ? c : '_'));
        return Path.Combine(Dir, safe + ".json");
    }

    /// <summary>取缓存（内存优先，其次磁盘）；没有返回 null。</summary>
    public static List<TrackItem>? Load(string key)
    {
        if (!_mem.TryGetValue(key, out var snaps))
        {
            try
            {
                var path = FileFor(key);
                if (!File.Exists(path)) return null;
                using var fs = File.OpenRead(path);
                snaps = JsonSerializer.Deserialize(fs, CloudListJsonContext.Default.ListOnlineTrackSnapshot);
                if (snaps == null) return null;
                _mem[key] = snaps;
            }
            catch (Exception ex)
            {
                App.LogError("Cloud list cache", ex.Message);
                return null;
            }
        }
        var tracks = CloudSources.FromSnapshots(snaps);
        return tracks.Count > 0 ? tracks : null;
    }

    /// <summary>存一份（磁盘在后台写）。</summary>
    public static void Save(string key, IReadOnlyList<TrackItem> tracks)
    {
        var snaps = tracks.Select(CloudSources.ToSnapshot).ToList();
        _mem[key] = snaps;
        _ = Task.Run(() =>
        {
            try
            {
                Directory.CreateDirectory(Dir);
                var path = FileFor(key);
                var tmp = path + ".tmp";
                File.WriteAllBytes(tmp, JsonSerializer.SerializeToUtf8Bytes(snaps, CloudListJsonContext.Default.ListOnlineTrackSnapshot));
                File.Move(tmp, path, true);
            }
            catch (Exception ex) { App.LogError("Cloud list cache write", ex.Message); }
        });
    }

    /// <summary>两份列表的歌和顺序是否一样（一样就不用替换界面上的列表）。</summary>
    public static bool SameTracks(IReadOnlyList<TrackItem> a, IReadOnlyList<TrackItem> b)
    {
        if (a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
            if (a[i].Id != b[i].Id || a[i].Title != b[i].Title) return false;
        return true;
    }

    /// <summary>退出登录：删掉这个来源的缓存（换账号后不该看到上一个账号的歌单）。</summary>
    public static void Clear(string sourceKey)
    {
        foreach (var k in _mem.Keys.Where(k => k.StartsWith(sourceKey + "_", StringComparison.Ordinal)).ToList()) _mem.TryRemove(k, out _);
        try
        {
            if (!Directory.Exists(Dir)) return;
            foreach (var f in Directory.GetFiles(Dir, sourceKey + "_*.json")) File.Delete(f);
        }
        catch (Exception ex) { App.LogError("Cloud list cache clear", ex.Message); }
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Klang_WinUI.Models;
using Klang_WinUI.Services.Netease;

namespace Klang_WinUI.Services;

/// <summary>
/// 本地歌曲缺封面 / 专辑 / 歌手时，用网易云搜索自动补全，并记下匹配到的歌曲 ID 供取歌词。
/// 后台逐首排队（每首间隔约 1.5 秒），每首歌只尝试一次。
/// </summary>
public sealed class MetadataService
{
    private static readonly Lazy<MetadataService> _instance = new(() => new MetadataService());
    public static MetadataService Instance => _instance.Value;

    private const string UnknownArtist = "未知歌手";
    private const string UnknownAlbum = "未知专辑";

    private readonly Channel<TrackItem> _queue = Channel.CreateUnbounded<TrackItem>();
    private readonly HashSet<string> _queued = new();
    private readonly Dictionary<string, int> _fails = new();   // 每首歌请求失败的次数（本次运行）
    private readonly string _coverDir;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(15) };
    private bool _started;

    /// <summary>某首歌的信息已补全（后台线程触发）。</summary>
    public event Action<TrackItem>? TrackEnriched;

    private static bool Enabled => StateService.Instance.State.AutoFetchMetadata;

    /// <summary>
    /// 补全在后台线程进行；保存曲库要遍历曲目列表，必须回到界面线程做，
    /// 否则会和界面线程上的导入 / 删除同时改动列表。
    /// </summary>
    private static void SaveLibraryOnUi()
    {
        var d = TrackItem.UiDispatcher;
        if (d == null || d.HasThreadAccess) LibraryService.Instance.SaveLibrary();
        else d.SafeEnqueue(() => LibraryService.Instance.SaveLibrary());
    }

    private MetadataService()
    {
        _coverDir = Path.Combine(
            StateService.ResolveDataDirectory(), "covers");
        Directory.CreateDirectory(_coverDir);
    }

    public static bool NeedsCover(TrackItem t)
    {
        var p = t.CoverPath;
        if (string.IsNullOrEmpty(p) || !File.Exists(p)) return true;
        // 封面文件打不开（以前从歌曲里提取到的非图片数据）也算没有封面；结果按路径缓存，免得每次都读文件
        return !_validCover.GetOrAdd(p, LibraryService.FileLooksLikeImage);
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _validCover = new(StringComparer.OrdinalIgnoreCase);

    public static bool NeedsEnrich(TrackItem t) =>
        !t.IsOnline && !t.IsCueTrack && !t.MetaChecked &&
        (NeedsCover(t) || t.Artist == UnknownArtist || t.Album == UnknownAlbum);

    /// <summary>把需要补全的曲目加入后台队列。</summary>
    public void Enqueue(IEnumerable<TrackItem> tracks)
    {
        if (!Enabled) return;
        foreach (var t in tracks)
        {
            if (!NeedsEnrich(t)) continue;
            lock (_queued) { if (!_queued.Add(t.Id)) continue; }
            _queue.Writer.TryWrite(t);
        }
        if (!_started)
        {
            _started = true;
            _ = Task.Run(RunAsync);
        }
    }

    private async Task RunAsync()
    {
        await foreach (var t in _queue.Reader.ReadAllAsync())
        {
            if (!Enabled) { lock (_queued) _queued.Remove(t.Id); continue; }
            try
            {
                await EnrichAsync(t);
            }
            catch { }
            lock (_queued) _queued.Remove(t.Id);

            // 请求失败（没标成已查过、也还需要补）：多半是网易云限流，歇一会儿再把它放回队尾，最多重试 3 次
            if (NeedsEnrich(t))
            {
                int n;
                lock (_fails) { _fails.TryGetValue(t.Id, out n); _fails[t.Id] = ++n; }
                if (n <= 3)
                {
                    await Task.Delay(TimeSpan.FromSeconds(20 * n));
                    lock (_queued) { if (_queued.Add(t.Id)) _queue.Writer.TryWrite(t); }
                    continue;
                }
            }
            await Task.Delay(1500);
        }
    }

    #region 匹配

    // 去掉括号里的附注。曲目名来自文件标签，可能很长或括号不配对；用不回溯的引擎保证线性时间。
    private static readonly Regex BracketRx = new(@"[\(\[（【][^\)\]）】]*[\)\]）】]", RegexOptions.NonBacktracking);
    private static readonly Regex SpacedBracketRx = new(@"\s*[\(\[（【][^\)\]）】]*[\)\]）】]", RegexOptions.NonBacktracking);

    private static string Normalize(string s)
    {
        s = BracketRx.Replace(s ?? "", "");
        s = Regex.Replace(s, @"[\s\-_·・,，.。!！?？'""“”]+", "");
        return s.ToLowerInvariant();
    }

    /// <summary>从曲目推出搜索词；文件名常见 “歌手 - 歌名”，整串交给搜索即可。</summary>
    private static string Keyword(TrackItem t)
    {
        var title = SpacedBracketRx.Replace(t.Title, "").Trim();
        return t.Artist != UnknownArtist ? $"{title} {t.Artist}" : title;
    }

    private static int Score(TrackItem local, TrackItem c)
    {
        string lt = Normalize(local.Title), ct = Normalize(c.Title);
        if (lt.Length == 0 || ct.Length == 0) return 0;

        int score = 0;
        if (lt == ct) score += 60;
        else if (lt.Contains(ct) || ct.Contains(lt)) score += 40; // 文件名里夹带歌手名的情况
        else return 0;

        if (local.Duration > 0 && c.Duration > 0)
        {
            double diff = Math.Abs(local.Duration - c.Duration);
            if (diff <= 3) score += 30;
            else if (diff <= 8) score += 10;
            else return 0; // 时长差太多，基本不是同一首
        }

        if (local.Artist != UnknownArtist)
        {
            string la = Normalize(local.Artist), ca = Normalize(c.Artist);
            if (ca.Contains(la) || la.Contains(ca)) score += 15;
        }
        else if (Normalize(local.Title).Contains(Normalize(c.Artist.Split('/')[0])))
        {
            score += 10; // 文件名里含有歌手名
        }
        return score;
    }

    private async Task<TrackItem?> FindMatchAsync(TrackItem t)
    {
        // 请求失败要抛出去：不能当成“没搜到”把歌曲标成已查过（网易云短时间搜太多会限流）
        var results = await NeteaseService.Instance.TrySearchAsync(Keyword(t), 8)
            ?? throw new InvalidOperationException("search failed");
        return results.Select(c => (c, s: Score(t, c))).Where(x => x.s >= 60)
            .OrderByDescending(x => x.s).Select(x => x.c).FirstOrDefault();
    }

    #endregion

    /// <summary>
    /// 只找这首本地歌对应的网易云歌曲 id（看评论等要用），不改歌名、封面这些信息。
    /// 已经有就直接返回；找不到返回 null；请求失败抛出异常。
    /// </summary>
    public async Task<string?> MatchNeteaseIdAsync(TrackItem t)
    {
        if (t.IsOnline) return null;
        if (!string.IsNullOrEmpty(t.MetaNeteaseId)) return t.MetaNeteaseId;
        var m = await FindMatchAsync(t);
        if (m == null) return null;
        t.MetaNeteaseId = m.CloudId;
        SaveLibraryOnUi();
        return m.CloudId;
    }

    /// <summary>补全封面 / 专辑 / 歌手。成功补到任何一项返回 true。无论结果都标记为已尝试。</summary>
    public async Task<bool> EnrichAsync(TrackItem t)
    {
        if (!NeedsEnrich(t)) return false;

        bool changed = false;
        try
        {
            var m = await FindMatchAsync(t);
            if (m != null)
            {
                t.MetaNeteaseId = m.CloudId;
                if (t.Album == UnknownAlbum && !string.IsNullOrWhiteSpace(m.Album)) { t.Album = m.Album; changed = true; }
                if (t.Artist == UnknownArtist && m.Artist != UnknownArtist) { t.Artist = m.Artist; changed = true; }
                if (NeedsCover(t) && !string.IsNullOrEmpty(m.CoverUrl))
                {
                    var path = await DownloadCoverAsync(t, m.CoverUrl);
                    if (path != null) { t.CoverPath = path; changed = true; }
                }
            }
            t.MetaChecked = true; // 只在请求成功（有无结果均可）后标记，网络异常会抛出而不标记
        }
        catch
        {
            return false;
        }

        SaveLibraryOnUi();
        if (changed) TrackEnriched?.Invoke(t);
        return changed;
    }

    private async Task<string?> DownloadCoverAsync(TrackItem t, string url)
    {
        if (!NetGuard.IsNeteaseUrl(url)) return null;
        try
        {
            var u = url.Contains('?') ? url : url + "?param=800y800";
            var bytes = await _http.GetByteArrayAsync(u);
            if (bytes.Length < 2048) return null;
            var path = Path.Combine(_coverDir, $"meta_{t.Id}.jpg");
            await File.WriteAllBytesAsync(path, bytes);
            return path;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>取在线歌词（本地没有歌词时用）：必要时先搜索匹配，返回 null 表示没找到。</summary>
    public async Task<Cloud.LyricBundle?> FetchLyricsAsync(TrackItem t, CancellationToken ct)
    {
        if (!Enabled || t.IsOnline || t.IsCueTrack) return null;
        try
        {
            if (string.IsNullOrEmpty(t.MetaNeteaseId))
            {
                var m = await FindMatchAsync(t);
                if (m == null) return null;
                t.MetaNeteaseId = m.CloudId;
                SaveLibraryOnUi();
            }
            ct.ThrowIfCancellationRequested();
            var lb = await NeteaseService.Instance.GetLyricsAsync(t.MetaNeteaseId, ct);
            return string.IsNullOrWhiteSpace(lb.Lrc) ? null : lb;
        }
        catch (OperationCanceledException) { throw; }
        catch { return null; }
    }
}

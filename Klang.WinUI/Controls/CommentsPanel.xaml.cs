using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Klang_WinUI.Models;
using Klang_WinUI.Services;
using Klang_WinUI.Services.Netease;

namespace Klang_WinUI.Controls;

/// <summary>
/// 网易云热门评论面板（盖在歌词区上）。网易云歌曲直接用它的 id；本地歌曲用联网补全时匹配到的网易云 id。
/// 打开期间换歌会自动换成新歌的评论；同一首歌取过的评论记在内存里，来回切不重复请求。
/// </summary>
public sealed partial class CommentsPanel : UserControl
{
    public event EventHandler? CloseRequested;

    private CancellationTokenSource? _cts;
    private string? _shownId;
    private readonly Dictionary<string, (List<NeteaseComment> Hot, long Total)> _cache = new();
    private readonly HashSet<string> _matchTried = new();   // 本次运行里已经去网易云匹配过的本地歌曲

    public CommentsPanel()
    {
        InitializeComponent();
    }

    private void Close_Click(object sender, RoutedEventArgs e) => CloseRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>显示这首歌的评论（面板可见时由主窗口在换歌时调用）。</summary>
    public async Task ShowForAsync(TrackItem? track)
    {
        SubtitleText.Text = track == null ? "" : string.IsNullOrWhiteSpace(track.Artist) ? track.Title : $"{track.Title} - {track.Artist}";
        var id = NeteaseService.SongIdFor(track);
        if (id == null && track is { IsOnline: false } && !_matchTried.Contains(track.Id))
        {
            // 本地歌曲还没对应到网易云：现在去搜一次（只记 id，不改歌曲信息）
            _matchTried.Add(track.Id);
            _shownId = null;
            CommentList.ItemsSource = null;
            SetStatus(L.T("正在匹配网易云上的这首歌…"), true);
            try { id = await MetadataService.Instance.MatchNeteaseIdAsync(track); }
            catch { _matchTried.Remove(track.Id); }   // 请求失败下次再试
        }
        if (id == null)
        {
            _shownId = null;
            CommentList.ItemsSource = null;
            SetStatus(track == null ? L.T("还没有播放歌曲") : L.T("在网易云上没找到这首歌，看不到评论。"), false);
            return;
        }
        if (id == _shownId) return;
        _shownId = id;

        _cts?.Cancel();
        var cts = _cts = new CancellationTokenSource();
        if (!_cache.TryGetValue(id, out var data))
        {
            CommentList.ItemsSource = null;
            SetStatus(L.T("正在加载评论…"), true);
            var r = await NeteaseService.Instance.GetHotCommentsAsync(id, 30, cts.Token);
            if (cts.IsCancellationRequested || _shownId != id) return;
            if (r == null)
            {
                _shownId = null;   // 下次打开再试
                SetStatus(L.T("评论加载失败，请稍后再试。"), false);
                return;
            }
            data = r.Value;
            _cache[id] = data;
        }
        if (data.Hot.Count > 0) SubtitleText.Text += "  ·  " + L.F("{0} 条热评", data.Hot.Count);
        CommentList.ItemsSource = data.Hot;
        if (data.Hot.Count == 0) SetStatus(L.T("这首歌还没有热门评论。"), false);
        else HideStatus();
    }

    private void SetStatus(string text, bool busy)
    {
        StatusPanel.Visibility = Visibility.Visible;
        StatusRing.IsActive = busy;
        StatusText.Text = text;
    }

    private void HideStatus()
    {
        StatusPanel.Visibility = Visibility.Collapsed;
        StatusRing.IsActive = false;
    }
}

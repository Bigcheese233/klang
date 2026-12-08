using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Klang_WinUI.Models;
using Klang_WinUI.Services.Cloud;

namespace Klang_WinUI;

/// <summary>
/// 私人 FM：平台每次给几首推荐，按顺序放，快放完时再要一批接在后面（不循环、不随机）。
/// 标题栏显示“私人 FM”标志，里面可以点“不喜欢”（告诉平台并跳过）或退出。放了不属于 FM 的歌就自动退出。
/// </summary>
public sealed partial class MainWindow
{
    private ICloudSource? _fmSource;
    private readonly HashSet<string> _fmIds = new();
    private bool _fmFetching;

    private bool FmActive => _fmSource != null;

    private async void OnFmRequested(object? sender, ICloudSource src)
    {
        BottomTransportBar.UpdateLyricSnippet(L.T("正在打开私人 FM…"));
        var list = await src.GetPersonalFmAsync();
        if (list.Count == 0)
        {
            BottomTransportBar.UpdateLyricSnippet(L.T("私人 FM 暂时打不开，请检查网络或重新登录"));
            return;
        }
        _fmSource = src;
        _fmIds.Clear();
        foreach (var t in list) _fmIds.Add(t.Id);
        LeftNavPane.ReplaceQueue(list);
        FmBadge.Visibility = Visibility.Visible;
        PlayTrack(list[0]);
    }

    /// <summary>换歌时调用：不是 FM 的歌就退出 FM；快放到最后一首了就再要一批。</summary>
    private void FmOnTrackChanged(TrackItem? track)
    {
        if (!FmActive) return;
        if (track == null || !_fmIds.Contains(track.Id)) { StopFm(); return; }
        var q = LeftNavPane.Queue;
        int i = q.IndexOf(track);
        if (i >= q.Count - 2) _ = FmFetchMoreAsync();
    }

    /// <summary>再要一批接到队列后面（去掉已经有的）。返回是否加了新歌。</summary>
    private async Task<bool> FmFetchMoreAsync()
    {
        if (_fmFetching || _fmSource is not { } src) return false;
        _fmFetching = true;
        try
        {
            var more = await src.GetPersonalFmAsync();
            if (_fmSource != src) return false;   // 期间退出了
            var fresh = more.Where(t => _fmIds.Add(t.Id)).ToList();
            if (fresh.Count == 0) return false;
            LeftNavPane.Queue.AddRange(fresh);
            return true;
        }
        finally { _fmFetching = false; }
    }

    /// <summary>FM 里挑下一首：按顺序，不随机、不循环；已经是最后一首返回 null（由 PlayNext 去要新的）。</summary>
    private TrackItem? FmPickNext()
    {
        var q = LeftNavPane.Queue;
        int i = _currentTrack == null ? -1 : q.IndexOf(_currentTrack);
        return i + 1 < q.Count ? q[i + 1] : null;
    }

    /// <summary>FM 放到头了：先要一批再放。</summary>
    private async void FmPlayNextAfterFetch(CancellationToken horizonPlayback)
    {
        BottomTransportBar.UpdateLyricSnippet(L.T("正在获取下一首…"));
        int seq = _playSeq;
        bool fetched = await FmFetchMoreAsync();
        if (horizonPlayback.IsCancellationRequested || seq != _playSeq) return;
        if (fetched && FmPickNext() is { } next) PlayTrack(next, horizonPlayback: horizonPlayback);
        else
        {
            BottomTransportBar.UpdateLyricSnippet(L.T("私人 FM 暂时取不到新歌"));
            FinishHorizonPlaybackStart(horizonPlayback);
        }
    }

    private async void FmDislike_Click(object sender, RoutedEventArgs e)
    {
        if (_fmSource is not { } src || _currentTrack is not { } t) return;
        var next = FmPickNext();
        _horizonPlayback.Cancel();
        if (next != null) PlayTrack(next); else FmPlayNextAfterFetch(default);
        bool ok = await src.FmDislikeAsync(t.CloudId);
        BottomTransportBar.UpdateLyricSnippet(ok ? L.F("已减少推荐类似《{0}》的歌", t.Title) : L.T("反馈“不喜欢”失败"));
    }

    private void FmExit_Click(object sender, RoutedEventArgs e) => StopFm();

    private void StopFm()
    {
        _fmSource = null;
        _fmIds.Clear();
        FmBadge.Visibility = Visibility.Collapsed;
    }
}

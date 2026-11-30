using Microsoft.UI.Xaml;
using Klang_WinUI.Models;

namespace Klang_WinUI;

/// <summary>网易云热门评论：点专辑封面下方的“热评”按钮，在歌词区打开（再点一次回到歌词）；换歌时跟着换。</summary>
public sealed partial class MainWindow
{
    private bool _commentsOpen;
    private bool _commentsHooked;

    private void HookComments()
    {
        if (_commentsHooked) return;
        _commentsHooked = true;
        StageCoverCard.CommentsRequested += (s, e) => SetCommentsOpen(!_commentsOpen);
        CommentsLayer.CloseRequested += (s, e) => SetCommentsOpen(false);
    }

    private void SetCommentsOpen(bool open)
    {
        HookComments();
        _commentsOpen = open;
        CommentsLayer.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        StageLyricsControl.Visibility = open ? Visibility.Collapsed : Visibility.Visible;
        StageCoverCard.SetCommentsButton(_currentTrack != null, open);
        if (open) _ = CommentsLayer.ShowForAsync(_currentTrack);
    }

    /// <summary>换歌了，或者本地歌曲刚联网匹配到网易云 id：评论开着就换成这首的；按钮跟着有没有歌显示。</summary>
    private void RefreshCommentsFor(TrackItem? track)
    {
        HookComments();
        if (track != _currentTrack) return;
        StageCoverCard.SetCommentsButton(track != null, _commentsOpen);
        if (_commentsOpen) _ = CommentsLayer.ShowForAsync(track);
    }
}

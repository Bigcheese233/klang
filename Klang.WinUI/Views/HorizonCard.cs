using System;
using Klang_WinUI.Services;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Text;
using Windows.Foundation;
using Windows.UI;

namespace Klang_WinUI.Views;

internal sealed class HorizonCard : IDisposable
{
    private readonly TaskbarSnapPreviewWindow _window = new();
    private (string Title, string Artist)? _track;
    private (ScreenRect Bounds, double Scale)? _layout;

    public bool HasTrack => _track.HasValue;

    public void Hide()
    {
        _track = null;
        _layout = null;
        _window.Hide();
    }

    public void Dispose()
    {
        Hide();
        _window.Dispose();
    }

    public void Show(IntPtr parent, string title, string artist)
    {
        _track = (title, artist);
        _layout = null;
        Follow(parent);
    }

    public void Follow(IntPtr parent)
    {
        if (_track is not { } track) return;

        var area = TaskbarNative.ClientBounds(parent);
        if (area.Width < 300 || area.Height < 180)
        {
            _window.Hide();
            _layout = null;
            return;
        }
        double scale = Math.Min(TaskbarNative.WindowScale(parent), Math.Min(area.Width / 440d, area.Height / 220d));
        int right = area.Right - (int)(32 * scale), top = area.Top + (int)(54 * scale);
        var rect = new ScreenRect(right - (int)(368 * scale), top, right, top + (int)(108 * scale));
        if (_layout is { } old && old.Scale == scale && old.Bounds.Width == rect.Width && old.Bounds.Height == rect.Height)
        {
            if (old.Bounds != rect) _window.MoveCard(rect);
        }
        else
        {
            _window.ShowCard(rect, ds => Draw(ds, scale, track.Title, track.Artist));
        }
        _layout = (rect, scale);
    }

    private static void Draw(CanvasDrawingSession ds, double scale, string title, string artist)
    {
        ds.Transform = System.Numerics.Matrix3x2.CreateScale((float)scale);
        var mint = Color.FromArgb(255, 94, 244, 204);
        ds.FillRoundedRectangle(0, 0, 367, 107, 12, 12, Color.FromArgb(232, 14, 19, 33));
        ds.FillRoundedRectangle(17, 18, 4, 71, 2, 2, mint);
        void Line(string value, int y, int height, int size, Color color, bool bold)
        {
            using var style = new CanvasTextFormat
            {
                FontFamily = "Segoe UI", FontSize = size,
                FontWeight = bold ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
                WordWrapping = CanvasWordWrapping.NoWrap, TrimmingGranularity = CanvasTextTrimmingGranularity.Character,
                TrimmingSign = CanvasTrimmingSign.Ellipsis, Options = CanvasDrawTextOptions.Clip
            };
            ds.DrawText(value.Replace('\r', ' ').Replace('\n', ' '), new Rect(34, y, 316, height), color, style);
        }
        Line(L.T("Klang · 地平线电台"), 13, 20, 12, mint, true);
        Line(title, 34, 34, 22, Color.FromArgb(255, 255, 255, 255), true);
        Line(artist, 70, 26, 15, Color.FromArgb(255, 201, 213, 232), false);
    }
}

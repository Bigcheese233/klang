using System;
using System.IO;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Klang_WinUI.Models;

namespace Klang_WinUI.Controls;

public sealed partial class VinylCoverCard : UserControl
{
    private const int NUM_BARS = 24;
    private const double BAR_W = 3.4;
    private const double CANVAS_H = 32.0;
    private const double MAX_H = CANVAS_H - 6.0;
    private const double BASE_Y = CANVAS_H - 2.0;

    // 所有会持续或频繁更新的动画都放在合成层（跑在合成线程，跟显示器刷新率走），界面线程只做必要的逻辑：
    // 唱片自转 / 滑出、封面切换过渡用合成动画；频谱每帧只改合成层的缩放 / 位移，不触发布局。
    private readonly Visual _discVisual;
    private readonly Visual _labelVisual;   // 唱片中心的贴纸：只有它旋转
    private readonly Visual _jacketVisual;
    private readonly Visual _metaVisual;
    private readonly Compositor _compositor;
    private ScalarKeyFrameAnimation? _spin;

    private bool _isPlaying = false;

    private readonly Microsoft.UI.Xaml.Shapes.Rectangle[] _bars = new Microsoft.UI.Xaml.Shapes.Rectangle[NUM_BARS];
    private readonly Microsoft.UI.Xaml.Shapes.Ellipse[] _dots = new Microsoft.UI.Xaml.Shapes.Ellipse[NUM_BARS];
    private readonly Visual[] _barVisuals = new Visual[NUM_BARS];
    private readonly Visual[] _dotVisuals = new Visual[NUM_BARS];
    private readonly float[] _targets = new float[NUM_BARS];
    private readonly float[] _values = new float[NUM_BARS];
    private readonly float[] _peaks = new float[NUM_BARS];
    private readonly float[] _peakVels = new float[NUM_BARS];
    private DateTime _lastSpectrumTick = DateTime.UtcNow;
    private bool _renderingHooked;

    public VinylCoverCard()
    {
        InitializeComponent();

        _discVisual = ElementCompositionPreview.GetElementVisual(VinylDisc);
        _jacketVisual = ElementCompositionPreview.GetElementVisual(JacketCard);
        _metaVisual = ElementCompositionPreview.GetElementVisual(MetaInfoPanel);
        _compositor = _discVisual.Compositor;
        ElementCompositionPreview.GetElementVisual(SpectrumCanvas).Opacity = 0f;   // 未播放时不显示频谱
        ElementCompositionPreview.SetIsTranslationEnabled(VinylDisc, true);
        ElementCompositionPreview.SetIsTranslationEnabled(MetaInfoPanel, true);
        // 唱片一直留在界面树里，未播放时只是全透明并藏在封套后面。
        // 以前未播放时把它设成 Collapsed：启动后第一次播放时，“变为可见”和“开始滑出动画”发生在同一刻，
        // 动画会被丢掉，结果唱片一直不出现（暂停再播放一次才出来）。
        _discVisual.Opacity = 0f;
        _labelVisual = ElementCompositionPreview.GetElementVisual(DiscLabel);
        _labelVisual.CenterPoint = new Vector3(48f, 48f, 0f);    // 贴纸以自己的圆心自转
        _jacketVisual.CenterPoint = new Vector3(130f, 130f, 0f);

        // 频谱：柱子固定高度，用合成层的 Scale.Y 表示高度，峰值点用 Translation.Y 定位
        // 颜色在 Loaded / 主题变化时按元素的实际主题设置（Application.Current.Resources 只给浅色主题的值，深色下柱子会是深蓝色）
        for (int i = 0; i < NUM_BARS; i++)
        {
            _bars[i] = new Microsoft.UI.Xaml.Shapes.Rectangle { Width = BAR_W, Height = MAX_H, RadiusX = 1.7, RadiusY = 1.7, Opacity = 0.35 };
            _dots[i] = new Microsoft.UI.Xaml.Shapes.Ellipse { Width = 2.8, Height = 2.8, Opacity = 0, IsHitTestVisible = false };
            SpectrumCanvas.Children.Add(_bars[i]);
            SpectrumCanvas.Children.Add(_dots[i]);
            Canvas.SetTop(_bars[i], BASE_Y - MAX_H);
            Canvas.SetTop(_dots[i], 0);
            ElementCompositionPreview.SetIsTranslationEnabled(_dots[i], true);
            _barVisuals[i] = ElementCompositionPreview.GetElementVisual(_bars[i]);
            _dotVisuals[i] = ElementCompositionPreview.GetElementVisual(_dots[i]);
            _barVisuals[i].CenterPoint = new Vector3((float)(BAR_W / 2), (float)MAX_H, 0f); // 以底边为基准伸缩
            _values[i] = 0.04f;
            _peaks[i] = 0.04f;
        }
        for (int i = 0; i < NUM_BARS; i++) ApplyBar(i, 0.04f, 0.04f);

        Loaded += (s, e) => { ApplySpectrumBrush(); Services.ThemeService.AccentChanged -= ApplySpectrumBrush; Services.ThemeService.AccentChanged += ApplySpectrumBrush; };
        Unloaded += (s, e) => Services.ThemeService.AccentChanged -= ApplySpectrumBrush;
        Loaded += (s, e) => { VinylDiscSettingChanged -= OnVinylDiscSettingChanged; VinylDiscSettingChanged += OnVinylDiscSettingChanged; ApplyDiscLayout(animate: false); };
        Unloaded += (s, e) => VinylDiscSettingChanged -= OnVinylDiscSettingChanged;
        ActualThemeChanged += (s, e) => ApplySpectrumBrush();
    }

    private void ApplySpectrumBrush()
    {
        var accent = Services.ThemeService.AccentFill(this);
        for (int i = 0; i < NUM_BARS; i++)
        {
            _bars[i].Fill = accent;
            _dots[i].Fill = accent;
        }
    }

    #region 唱片自转 / 滑出（合成动画）

    private void StartSpin()
    {
        if (_spin == null)
        {
            // 从“当前角度”起转一整圈，循环时无缝；每圈 12 秒
            _spin = _compositor.CreateScalarKeyFrameAnimation();
            _spin.InsertExpressionKeyFrame(0f, "this.StartingValue");
            _spin.InsertExpressionKeyFrame(1f, "this.StartingValue + 360", _compositor.CreateLinearEasingFunction());
            _spin.Duration = TimeSpan.FromSeconds(12);
            _spin.IterationBehavior = AnimationIterationBehavior.Forever;
        }
        _labelVisual.StartAnimation("RotationAngleInDegrees", _spin);
    }

    private void StopSpin() => _labelVisual.StopAnimation("RotationAngleInDegrees");

    /// <summary>播放时唱片从封套后面滑出的距离：要露出一部分中心贴纸（封面）才看得出它在转。</summary>
    private const float DiscSlide = 110f;

    // ---------------- 盘面绘制（静止层） ----------------

    private void DiscCanvas_Draw(Microsoft.Graphics.Canvas.UI.Xaml.CanvasControl sender, Microsoft.Graphics.Canvas.UI.Xaml.CanvasDrawEventArgs args)
    {
        var ds = args.DrawingSession;
        float w = (float)sender.ActualWidth, h = (float)sender.ActualHeight;
        if (w < 10 || h < 10) return;
        var c = new Vector2(w / 2f, h / 2f);
        float R = Math.Min(w, h) / 2f - 0.5f;
        static Windows.UI.Color A(byte a, byte v) => Windows.UI.Color.FromArgb(a, v, v, v);

        using var disc = Microsoft.Graphics.Canvas.Geometry.CanvasGeometry.CreateCircle(sender, c, R);
        using (ds.CreateLayer(1f, disc))
        {
            // 底色：中心略亮，边缘更深
            using (var bg = new Microsoft.Graphics.Canvas.Brushes.CanvasRadialGradientBrush(sender, A(255, 34), A(255, 12)) { Center = c, RadiusX = R, RadiusY = R })
                ds.FillCircle(c, R, bg);

            // 细密的纹路：深浅按固定的伪随机序列变化，看起来不像尺子画的；三处留出曲目之间的空白带
            float label = 48f, grooveStart = label + 9f, grooveEnd = R - 5f;
            float[] gaps = { grooveStart + (grooveEnd - grooveStart) * 0.30f, grooveStart + (grooveEnd - grooveStart) * 0.56f, grooveStart + (grooveEnd - grooveStart) * 0.80f };
            uint seed = 12345;
            for (float r = grooveStart; r < grooveEnd; r += 1.35f)
            {
                seed = seed * 1664525u + 1013904223u;
                bool inGap = false;
                foreach (var g in gaps) if (Math.Abs(r - g) < 1.8f) inGap = true;
                if (inGap) continue;
                byte a = (byte)(10 + (seed >> 24) % 22);
                ds.DrawCircle(c, r, A(a, 255), 0.6f);
                ds.DrawCircle(c, r + 0.65f, Windows.UI.Color.FromArgb((byte)(a + 30), 0, 0, 0), 0.6f);
            }
            foreach (var g in gaps) ds.DrawCircle(c, g, A(16, 255), 2.4f);

            // 固定方向的高光：左上和右下各一道扇形反光，另有两道很弱的次级反光
            using (var ring = Microsoft.Graphics.Canvas.Geometry.CanvasGeometry.CreateCircle(sender, c, grooveEnd + 3f)
                       .CombineWith(Microsoft.Graphics.Canvas.Geometry.CanvasGeometry.CreateCircle(sender, c, label + 3f), Matrix3x2.Identity, Microsoft.Graphics.Canvas.Geometry.CanvasGeometryCombine.Exclude))
            using (ds.CreateLayer(1f, ring))
            {
                const float step = 1.5f;
                for (float deg = 0; deg < 360; deg += step)
                {
                    static float Lobe(float d, float center, float width)
                    {
                        float x = Math.Abs(d - center) % 360f; if (x > 180f) x = 360f - x;
                        return MathF.Exp(-(x / width) * (x / width));
                    }
                    float v = 58f * (Lobe(deg, 225f, 15f) + Lobe(deg, 45f, 15f)) + 14f * (Lobe(deg, 135f, 24f) + Lobe(deg, 315f, 24f));
                    if (v < 1f) continue;
                    float a0 = deg * MathF.PI / 180f, a1 = (deg + step + 0.2f) * MathF.PI / 180f;
                    var d0 = new Vector2(MathF.Cos(a0), MathF.Sin(a0)); var d1 = new Vector2(MathF.Cos(a1), MathF.Sin(a1));
                    using var pb = new Microsoft.Graphics.Canvas.Geometry.CanvasPathBuilder(sender);
                    pb.BeginFigure(c);
                    pb.AddLine(c + d0 * (R + 2f));
                    pb.AddLine(c + d1 * (R + 2f));
                    pb.EndFigure(Microsoft.Graphics.Canvas.Geometry.CanvasFigureLoop.Closed);
                    using var wedge = Microsoft.Graphics.Canvas.Geometry.CanvasGeometry.CreatePath(pb);
                    ds.FillGeometry(wedge, A((byte)Math.Min(255f, v), 255));
                }
            }

            // 贴纸外侧的光滑区和盘缘
            ds.DrawCircle(c, label + 4.5f, A(20, 255), 7f);
            ds.DrawCircle(c, R - 1.2f, A(46, 255), 1.2f);
            ds.DrawCircle(c, R - 3.2f, Windows.UI.Color.FromArgb(120, 0, 0, 0), 2.4f);

            // 封套投在唱片上的阴影：唱片滑出到位后，封套右边缘正好在盘面的这个位置
            float edge = (float)(JacketWithDisc - VinylDisc.Margin.Left) - DiscSlide;
            using var shadow = new Microsoft.Graphics.Canvas.Brushes.CanvasLinearGradientBrush(sender, Windows.UI.Color.FromArgb(150, 0, 0, 0), Windows.UI.Color.FromArgb(0, 0, 0, 0))
            {
                StartPoint = new Vector2(edge, 0), EndPoint = new Vector2(edge + 34f, 0)
            };
            ds.FillRectangle(edge - 4f, 0, 40f, h, shadow);
        }
    }

    /// <summary>设置里切换“黑胶唱片”后，所有封面卡片立即按新设置显示或收起唱片。</summary>
    public static event Action? VinylDiscSettingChanged;
    public static void NotifyVinylDiscSettingChanged() => VinylDiscSettingChanged?.Invoke();

    private void OnVinylDiscSettingChanged() =>
        DispatcherQueue.SafeEnqueue(() =>
        {
            ApplyDiscLayout(animate: true);
            SlideDisc(_isPlaying && Services.StateService.Instance.State.ShowVinylDisc);
        });

    private const double JacketWithDisc = 260, JacketAlone = 300;

    /// <summary>
    /// 关闭黑胶唱片后，封面右侧原本留给唱片的空间就空着了：把封面放大到 300（和下方文字、频谱同宽），
    /// 布局更饱满；打开时恢复 260，给唱片留出位置。
    /// </summary>
    private void ApplyDiscLayout(bool animate)
    {
        bool disc = Services.StateService.Instance.State.ShowVinylDisc;
        double size = disc ? JacketWithDisc : JacketAlone;
        if (Math.Abs(JacketCard.Width - size) < 0.5) return;
        double from = JacketCard.Width;

        JacketCard.Width = JacketCard.Height = size;
        JacketCard.CornerRadius = new CornerRadius(disc ? 14 : 16);
        StageBox.Height = disc ? 270 : size;
        _jacketVisual.CenterPoint = new Vector3((float)size / 2f, (float)size / 2f, 0f);
        DiscCanvas.Invalidate();   // 封套投影的位置跟封面宽度有关

        if (animate)
        {
            // 尺寸已经一步到位，用一次缩放把视觉上的变化补成平滑过渡
            var ease = _compositor.CreateCubicBezierEasingFunction(new Vector2(0.2f, 0f), new Vector2(0f, 1f));
            _jacketVisual.StartAnimation("Scale", Scale3((float)(from / size), 1f, 420, ease));
        }
    }

    private void SlideDisc(bool show)
    {
        var ease = _compositor.CreateCubicBezierEasingFunction(new Vector2(0.16f, 1f), new Vector2(0.3f, 1f));
        var dur = TimeSpan.FromMilliseconds(520);

        var x = _compositor.CreateScalarKeyFrameAnimation();
        x.InsertExpressionKeyFrame(0f, "this.StartingValue");
        x.InsertKeyFrame(1f, show ? DiscSlide : 0f, ease);
        x.Duration = dur;
        var op = _compositor.CreateScalarKeyFrameAnimation();
        op.InsertExpressionKeyFrame(0f, "this.StartingValue");
        op.InsertKeyFrame(1f, show ? 1f : 0f, ease);
        op.Duration = TimeSpan.FromMilliseconds(360);

        _discVisual.StartAnimation("Translation.X", x);
        _discVisual.StartAnimation("Opacity", op);
    }

    #endregion

    #region 频谱（每帧只改合成层属性）

    private void SpectrumCanvas_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        double w = SpectrumCanvas.ActualWidth;
        if (w <= 0) return;
        // 柱子铺满与封面等宽的区域，左右边缘与封面、文字对齐
        double barW = Math.Clamp(w / NUM_BARS * 0.42, BAR_W, 5.0);
        double gap = (w - NUM_BARS * barW) / (NUM_BARS - 1);
        for (int i = 0; i < NUM_BARS; i++)
        {
            double x = i * (barW + gap);
            _bars[i].Width = barW;
            Canvas.SetLeft(_bars[i], x);
            Canvas.SetLeft(_dots[i], x + barW / 2.0 - 1.4);
            _barVisuals[i].CenterPoint = new Vector3((float)(barW / 2), (float)MAX_H, 0f);
        }
    }

    /// <summary>按 Qt 版的几何显示一根柱与它的峰值点：高度 = 缩放，透明度随能量变化。</summary>
    private void ApplyBar(int i, float val, float peak)
    {
        double bh = Math.Max(2.8, val * MAX_H);
        var v = _barVisuals[i];
        v.Scale = new Vector3(1f, (float)(bh / MAX_H), 1f);
        v.Opacity = (float)(0.28 + 0.64 * val);

        var d = _dotVisuals[i];
        if (peak > val + 0.04f)
        {
            d.Properties.InsertVector3("Translation", new Vector3(0f, (float)(Math.Max(1.5, BASE_Y - peak * MAX_H - 3.2) - 1.4), 0f));
            d.Opacity = 0.45f;
        }
        else
        {
            d.Opacity = 0f;
        }
    }

    private void HookRendering()
    {
        if (_renderingHooked) return;
        _renderingHooked = true;
        _lastSpectrumTick = DateTime.UtcNow;
        CompositionTarget.Rendering += OnRendering;   // 每个显示帧一次，跟刷新率走
    }

    private void UnhookRendering()
    {
        if (!_renderingHooked) return;
        _renderingHooked = false;
        CompositionTarget.Rendering -= OnRendering;
    }

    private void OnRendering(object? sender, object e) => StepSpectrumPhysics();

    private void StepSpectrumPhysics()
    {
        var now = DateTime.UtcNow;
        double dt = Math.Clamp((now - _lastSpectrumTick).TotalSeconds, 0.002, 0.05);
        _lastSpectrumTick = now;

        double riseAlpha = 1.0 - Math.Exp(-22.0 * dt);
        double fallAlpha = 1.0 - Math.Exp(-7.5 * dt);
        bool hasActiveEnergy = false;

        for (int i = 0; i < NUM_BARS; i++)
        {
            float tgt = _isPlaying ? _targets[i] : 0.04f;
            float cur = _values[i];

            if (tgt > cur)
                cur += (float)((tgt - cur) * riseAlpha);
            else
                cur += (float)((tgt - cur) * fallAlpha);

            cur = Math.Clamp(cur, 0.04f, 1.0f);
            _values[i] = cur;

            // 峰值保持与重力回落计算
            if (cur >= _peaks[i])
            {
                _peaks[i] = cur;
                _peakVels[i] = 0f;
            }
            else
            {
                _peakVels[i] += (float)(1.5 * dt);
                _peaks[i] = Math.Max(cur, _peaks[i] - (float)(_peakVels[i] * dt));
            }

            if (cur > 0.06f || _peaks[i] > 0.1f) hasActiveEnergy = true;

            ApplyBar(i, cur, _peaks[i]);
        }

        if (!hasActiveEnergy && !_isPlaying) UnhookRendering();
    }

    #endregion

    public void SetPlaying(bool isPlaying)
    {
        _isPlaying = isPlaying;

        if (isPlaying)
        {
            StartSpin();
            HookRendering();
        }
        else
        {
            StopSpin();
            for (int i = 0; i < NUM_BARS; i++) _targets[i] = 0.04f;
        }

        SlideDisc(isPlaying && Services.StateService.Instance.State.ShowVinylDisc);

        // 频谱只在播放时出现：暂停 / 没有曲目时淡出隐藏
        var specVisual = ElementCompositionPreview.GetElementVisual(SpectrumCanvas);
        var fade = _compositor.CreateScalarKeyFrameAnimation();
        fade.InsertExpressionKeyFrame(0f, "this.StartingValue");
        fade.InsertKeyFrame(1f, isPlaying ? 1f : 0f);
        fade.Duration = TimeSpan.FromMilliseconds(isPlaying ? 300 : 220);
        specVisual.StartAnimation("Opacity", fade);
    }

    // ================= 封面跟随鼠标倾斜 =================
    // 鼠标在封面上移动时，封面朝鼠标所在的一侧轻微倾斜（带透视），并有一块高光跟着鼠标走；移开后平滑回正。

    private const float MaxTiltDeg = 7f;
    private float _tiltX, _tiltY, _tiltTargetX, _tiltTargetY;   // 绕 X / Y 轴的角度（度）
    private float _shine, _shineTarget;
    private double _shineX = 0.5, _shineY = 0.5;
    private bool _tiltHooked;
    private DateTime _tiltLast;

    private void JacketCard_PointerMoved(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        double w = JacketCard.ActualWidth, h = JacketCard.ActualHeight;
        if (w <= 0 || h <= 0) return;
        var p = e.GetCurrentPoint(JacketCard).Position;
        double nx = Math.Clamp(p.X / w, 0, 1), ny = Math.Clamp(p.Y / h, 0, 1);
        // 鼠标在右边 → 右侧“被按下去”；在上边 → 上侧被按下去
        _tiltTargetY = (float)((nx - 0.5) * 2 * MaxTiltDeg);
        _tiltTargetX = (float)(-(ny - 0.5) * 2 * MaxTiltDeg);
        _shineTarget = 1f;
        _shineX = nx; _shineY = ny;
        HookTilt();
    }

    private void JacketCard_PointerExited(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        _tiltTargetX = _tiltTargetY = 0;
        _shineTarget = 0f;
        HookTilt();
    }

    private void HookTilt()
    {
        if (_tiltHooked) return;
        _tiltHooked = true;
        _tiltLast = DateTime.UtcNow;
        CompositionTarget.Rendering += OnTiltFrame;
    }

    private void OnTiltFrame(object? sender, object e)
    {
        var now = DateTime.UtcNow;
        float dt = (float)Math.Min(0.05, (now - _tiltLast).TotalSeconds);
        _tiltLast = now;
        float k = 1f - MathF.Exp(-10f * dt);
        _tiltX += (_tiltTargetX - _tiltX) * k;
        _tiltY += (_tiltTargetY - _tiltY) * k;
        _shine += (_shineTarget - _shine) * k;

        bool settled = MathF.Abs(_tiltTargetX - _tiltX) < 0.02f && MathF.Abs(_tiltTargetY - _tiltY) < 0.02f && MathF.Abs(_shineTarget - _shine) < 0.01f;
        if (settled) { _tiltX = _tiltTargetX; _tiltY = _tiltTargetY; _shine = _shineTarget; }

        float cx = (float)JacketCard.ActualWidth / 2f, cy = (float)JacketCard.ActualHeight / 2f;
        if (_tiltX == 0 && _tiltY == 0) _jacketVisual.TransformMatrix = Matrix4x4.Identity;
        else
        {
            var persp = Matrix4x4.Identity;
            persp.M34 = -1f / 900f;   // 透视：观察点在 900 DIP 之外
            _jacketVisual.TransformMatrix =
                Matrix4x4.CreateTranslation(-cx, -cy, 0)
                * Matrix4x4.CreateRotationX(_tiltX * MathF.PI / 180f)
                * Matrix4x4.CreateRotationY(_tiltY * MathF.PI / 180f)
                * persp
                * Matrix4x4.CreateTranslation(cx, cy, 0);
        }

        TiltShine.Opacity = _shine;
        var pt = new Windows.Foundation.Point(_shineX, _shineY);
        TiltShineBrush.Center = pt;
        TiltShineBrush.GradientOrigin = pt;

        if (settled)
        {
            _tiltHooked = false;
            CompositionTarget.Rendering -= OnTiltFrame;
        }
    }

    private bool _eggOn, _eggPeekHooked;

    /// <summary>彩蛋：封面上边缘的小人是否出现。</summary>
    public void SetEasterEggVisible(bool visible)
    {
        _eggOn = visible;
        if (visible || !EggSitter.IsPeeking) EggSitter.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>彩蛋没打开时，小人从封面后面探头看几秒再缩回去（放初音的歌时的提示）。</summary>
    public void PeekEasterEgg()
    {
        if (_eggOn || EggSitter.IsPeeking) return;
        if (!_eggPeekHooked)
        {
            _eggPeekHooked = true;
            EggSitter.PeekFinished += () => { if (!_eggOn) EggSitter.Visibility = Visibility.Collapsed; };
        }
        EggSitter.Visibility = Visibility.Visible;
        EggSitter.Peek();
    }

    /// <summary>封面在不在屏幕上（探头前检查一下，免得白探）。</summary>
    public bool IsOnScreen => IsLoaded && ActualWidth > 0 && Visibility == Visibility.Visible;

    /// <summary>当前是不是初音的歌。</summary>
    public void SetEasterEggMiku(bool on) => EggSitter.SetMiku(on);

    /// <summary>初音的歌播放中：高潮段、歌词时间和正在唱的那句。</summary>
    public void EasterEggSongTick(bool chorus, double lyricTime, LyricLine? line) => EggSitter.SetSong(chorus, lyricTime, line);

    /// <summary>小人头顶冒一行字。</summary>
    public void PopEasterEgg(string text) { if (_eggOn) EggSitter.Pop(text); }

    /// <summary>初音的生日（3 月 9 日、8 月 31 日）：戴帽子、放蛋糕。</summary>
    public void SetEasterEggBirthday(bool on) => EggSitter.Birthday = on;

    /// <summary>彩蛋小人跟着音乐：是否在播放、当前歌曲的 BPM（0 = 不知道）。</summary>
    public void UpdateEasterEgg(bool playing, double bpm) => EggSitter.SetPlaying(playing, bpm);

    /// <summary>切歌时彩蛋小人挥一下（图片模式挥葱）。</summary>
    public void GreetEasterEgg() => EggSitter.Greet();

    /// <summary>点了封面下方的“热评”按钮。</summary>
    public event EventHandler? CommentsRequested;

    private void CommentsButton_Click(object sender, RoutedEventArgs e) => CommentsRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>“热评”按钮：有歌时显示；评论打开时用强调色。</summary>
    public void SetCommentsButton(bool visible, bool open)
    {
        _commentsOpen = open;
        if (!_commentsThemeHooked)
        {
            // 颜色是代码里按主题取的：主题或强调色变了要重新上色
            _commentsThemeHooked = true;
            ActualThemeChanged += (s, e) => ApplyCommentsColor();
            Services.ThemeService.AccentChanged += ApplyCommentsColor;
        }
        CommentsButton.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        ApplyCommentsColor();
    }

    private bool _commentsOpen, _commentsThemeHooked;

    private void ApplyCommentsColor()
    {
        bool open = _commentsOpen;
        var brush = open ? Services.ThemeService.AccentText(this) : Services.ThemeService.Brush(this, "TextFillColorSecondaryBrush");
        CommentsIcon.Foreground = brush;
        CommentsLabel.Foreground = brush;
        ToolTipService.SetToolTip(CommentsButton, open ? L.T("回到歌词") : L.T("网易云热评"));
    }

    /// <summary>点了封面右上角的 MV 按钮。</summary>
    public event EventHandler? MvRequested;

    /// <summary>当前歌曲是否有 MV（决定是否显示 MV 按钮）。</summary>
    public void SetMvAvailable(bool available) => MvButton.Visibility = available ? Visibility.Visible : Visibility.Collapsed;

    private void MvButton_Click(object sender, RoutedEventArgs e) => MvRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>动态封面：本地视频路径（没有时为 null）和音乐是否在播放。</summary>
    public void SetDynamicCover(string? path, bool playing) => DynamicCover.Set(path, playing);

    /// <summary>封面所在的元素：列表缩略图 / 沉浸模式的封面和它之间做连贯转场。</summary>
    public UIElement CoverTarget => JacketCard;

    /// <summary>下一次换封面不做交叉淡入（由连贯转场接管，两个动画叠在一起会出现一次明暗跳变）。</summary>
    public bool SkipNextCrossfade { get; set; }

    private string? _lastTrackId;
    private string? _lastCoverPath;
    // 文字滚动和封面交叉淡入各用一个序号。以前共用一个：云端歌曲先显示、封面下载完又更新一次，
    // 第二次更新把序号加了一，正在进行的文字滚动以为“又换了歌”，淡出之后就不再淡入，标题和歌手一直是透明的
    private int _metaSeq, _coverSeq;

    private ScalarKeyFrameAnimation Scalar(float from, float to, int ms, CompositionEasingFunction ease)
    {
        var a = _compositor.CreateScalarKeyFrameAnimation();
        a.InsertKeyFrame(0f, from);
        a.InsertKeyFrame(1f, to, ease);
        a.Duration = TimeSpan.FromMilliseconds(ms);
        return a;
    }

    private Vector3KeyFrameAnimation Scale3(float from, float to, int ms, CompositionEasingFunction ease)
    {
        var a = _compositor.CreateVector3KeyFrameAnimation();
        a.InsertKeyFrame(0f, new Vector3(from, from, 1f));
        a.InsertKeyFrame(1f, new Vector3(to, to, 1f), ease);
        a.Duration = TimeSpan.FromMilliseconds(ms);
        return a;
    }

    /// <summary>
    /// 封面交叉过渡：旧封面盖在上面，轻微放大并淡出；新封面从略大的尺寸收回原位并淡入。
    /// 唱片封套整体只做很轻的缩放，不再整块变暗。
    /// </summary>
    private void CrossfadeCover(ImageSource? oldSource, bool newHasCover)
    {
        var ease = _compositor.CreateCubicBezierEasingFunction(new Vector2(0.2f, 0f), new Vector2(0f, 1f));
        const int ms = 560;

        var newV = ElementCompositionPreview.GetElementVisual(CoverImage);
        var oldV = ElementCompositionPreview.GetElementVisual(OldCoverImage);
        var size = new Vector3((float)JacketCard.ActualWidth / 2f, (float)JacketCard.ActualHeight / 2f, 0f);
        newV.CenterPoint = size;
        oldV.CenterPoint = size;

        if (oldSource != null)
        {
            OldCoverImage.Source = oldSource;
            OldCoverImage.Visibility = Visibility.Visible;
            var batch = _compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
            oldV.StartAnimation("Opacity", Scalar(1f, 0f, ms, ease));
            oldV.StartAnimation("Scale", Scale3(1f, 1.06f, ms, ease));
            batch.End();
            int seq = ++_coverSeq;
            batch.Completed += (s, e) =>
            {
                if (seq != _coverSeq) return;   // 期间又开始了新的交叉淡入，旧封面层交给它
                OldCoverImage.Visibility = Visibility.Collapsed;
                OldCoverImage.Source = null;
            };
        }

        if (newHasCover)
        {
            newV.StartAnimation("Opacity", Scalar(0f, 1f, ms, ease));
            newV.StartAnimation("Scale", Scale3(1.04f, 1f, ms + 120, ease));
        }

        _jacketVisual.StartAnimation("Scale", Scale3(0.985f, 1f, ms, ease));
    }

    /// <summary>标题 / 歌手 / 专辑：旧文字上移淡出，换成新文字后从下方上浮淡入。</summary>
    private void RollMeta(Action swap)
    {
        var easeOut = _compositor.CreateCubicBezierEasingFunction(new Vector2(0.4f, 0f), new Vector2(1f, 1f));
        var easeIn = _compositor.CreateCubicBezierEasingFunction(new Vector2(0.16f, 1f), new Vector2(0.3f, 1f));
        int seq = ++_metaSeq;

        var batch = _compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        _metaVisual.StartAnimation("Opacity", Scalar(_metaVisual.Opacity, 0f, 150, easeOut));
        _metaVisual.StartAnimation("Translation.Y", Scalar(0f, -8f, 150, easeOut));
        batch.End();
        batch.Completed += (s, e) =>
        {
            if (seq != _metaSeq) return;   // 期间又换了歌：交给最新那次滚动
            swap();
            _metaVisual.StartAnimation("Opacity", Scalar(0f, 1f, 420, easeIn));
            _metaVisual.StartAnimation("Translation.Y", Scalar(10f, 0f, 460, easeIn));
        };
    }
    /// <summary>质量徽标：格式信息，疑似假无损时加一个警示后缀并在提示里说明原因。</summary>
    public void UpdateTrackBadge(TrackItem track)
    {
        if (string.IsNullOrEmpty(track.FormatBadge)) { QualityBadgeBorder.Visibility = Visibility.Collapsed; return; }
        QualityBadgeText.Text = track.FormatBadge;
        ToolTipService.SetToolTip(QualityBadgeBorder, track.IsSuspectFake ? track.AuthText : null);
        QualityBadgeBorder.Visibility = Visibility.Visible;
    }

    public void UpdateTrack(TrackItem? track)
    {
        string? id = track?.Id;
        string? cover = track != null && !string.IsNullOrEmpty(track.CoverPath) && File.Exists(track.CoverPath) ? track.CoverPath : null;
        bool trackChanged = id != _lastTrackId;
        bool coverChanged = cover != _lastCoverPath;
        _lastTrackId = id;
        _lastCoverPath = cover;

        // ---- 文字：换歌时滚动替换；同一首歌（比如补全了信息）直接替换 ----
        void SwapMeta()
        {
            if (track == null)
            {
                TitleText.Text = L.T("暂无播放曲目");
                ArtistText.Text = L.T("点击左侧栏的按钮导入本地音乐");
                AlbumText.Text = "";
                QualityBadgeBorder.Visibility = Visibility.Collapsed;
                return;
            }
            TitleText.Text = string.IsNullOrWhiteSpace(track.Title) ? L.T("未命名曲目") : track.Title;
            ArtistText.Text = string.IsNullOrWhiteSpace(track.Artist) ? "未知艺术家" : track.Artist;
            AlbumText.Text = string.IsNullOrWhiteSpace(track.Album) ? "" : track.Album;
            UpdateTrackBadge(track);
        }
        if (trackChanged && IsLoaded) RollMeta(SwapMeta);
        else SwapMeta();

        // ---- 封面：旧封面盖在上面淡出，新封面淡入 ----
        if (!coverChanged && !trackChanged) return;
        ImageSource? oldSource = CoverImage.Visibility == Visibility.Visible ? CoverImage.Source : null;

        bool hasCover = false;
        if (cover != null)
        {
            try
            {
                // 按显示大小解码（封套 260、悬停时略放大，乘上屏幕缩放）。不设的话：这张图同时给唱片贴纸的
                // ImageBrush 用，系统就按原图解码，一张 3000×3000 的封面要 36 MB
                double scale = XamlRoot?.RasterizationScale ?? 1.5;
                CoverImage.Source = new BitmapImage(new Uri(cover)) { DecodePixelWidth = (int)Math.Ceiling(JacketCard.Width * scale * 1.15) };
                CoverImage.Visibility = Visibility.Visible;
                FallbackPanel.Visibility = Visibility.Collapsed;
                hasCover = true;
            }
            catch { }
        }
        if (!hasCover)
        {
            CoverImage.Visibility = Visibility.Collapsed;
            FallbackPanel.Visibility = Visibility.Visible;
        }

        // 唱片中心的贴纸跟着换成这张封面
        if (hasCover && CoverImage.Source != null)
        {
            DiscLabelBrush.ImageSource = CoverImage.Source;
            DiscLabelCover.Visibility = Visibility.Visible;
            DiscLabelIcon.Visibility = Visibility.Collapsed;
        }
        else
        {
            DiscLabelCover.Visibility = Visibility.Collapsed;
            DiscLabelIcon.Visibility = Visibility.Visible;
        }

        bool skip = SkipNextCrossfade;
        SkipNextCrossfade = false;
        if (IsLoaded && coverChanged && !skip) CrossfadeCover(oldSource, hasCover);
    }

    public void UpdateSpectrum(float[] bands)
    {
        if (bands == null || bands.Length == 0) return;
        if (_eggOn) EggSitter.FeedSpectrum(bands);

        // 将输入的 FFT 声学能量插值映射至 20 根物理律动柱
        for (int i = 0; i < NUM_BARS; i++)
        {
            double srcIdx = i * (bands.Length - 1) / (double)(NUM_BARS - 1);
            int idx0 = (int)srcIdx;
            int idx1 = Math.Min(bands.Length - 1, idx0 + 1);
            double frac = srcIdx - idx0;
            float val = (float)(bands[idx0] * (1.0 - frac) + bands[idx1] * frac);
            _targets[i] = Math.Clamp(val, 0.0f, 1.0f);
        }

        HookRendering();
    }
}

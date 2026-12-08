using System;
using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.UI.Dispatching;
using Klang_WinUI.Models;
using Klang_WinUI.Services;
using Klang_WinUI.Views;

namespace Klang_WinUI;

public sealed partial class MainWindow
{
    private HorizonReceiver? _horizonReceiver;
    private HorizonSession _horizon = new();
    private readonly HorizonButtons _buttons = new();
    private readonly HorizonCard _radioCard = new();
    private DispatcherQueueTimer? _horizonTimer, _previewTimer;
    private HorizonSession? _demo;
    private long _demoStart;
    private string _beforeDemo = "";
    private string _horizonStatus = L.T("未启用");
    private int _gamePid;
    private long _checkGameAt;
    private TrackItem? _horizonPlayingTrack;  // 新曲目真正播放或混音接管后更新
    private readonly HorizonTrackAnnouncement _trackAnnouncement = new();
    private readonly HorizonPlaybackOwnership _horizonPlayback = new();
    private readonly HorizonDiagnostics? _horizonDiagnostics = HorizonDiagnostics.Start();
    private bool _cardFailed;
    private bool _cardPreviewing;

    private void ConfigureHorizon()
    {
        if (!State.HorizonEnabled) { StopHorizon(); return; }
        if (_horizonReceiver?.Port == State.HorizonPort) return;
        StopHorizon();
        if (!HorizonSession.ValidPort(State.HorizonPort)) { _horizonStatus = L.T("端口无效，请重新设置"); return; }
        try
        {
            _horizonReceiver = new HorizonReceiver(State.HorizonPort);
            _horizonTimer ??= CreateHorizonTimer();
            _horizonTimer.Start();
            _horizonStatus = L.T("正在等待驾驶数据");
            _horizonDiagnostics?.PlaybackEvent($"listener_started port={_horizonReceiver.Port}");
        }
        catch (SocketException ex) { HorizonError(ex); }
    }

    private DispatcherQueueTimer CreateHorizonTimer()
    {
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(100);
        timer.Tick += (_, _) =>
        {
            try
            {
                if (_demo == null) TickHorizon();
                else
                {
                    // 试听期间也清掉积压数据，避免结束后把旧包判成刚收到的驾驶数据。
                    _horizonReceiver?.DiscardPending();
                    TickDemo();
                }
            }
            catch (SocketException ex) { HorizonError(ex); }
            catch (Exception ex)
            {
                StopHorizon();
                _horizonStatus = L.F("联动已停止 · {0}", ex.Message);
            }
        };
        return timer;
    }

    private void HorizonError(SocketException ex)
    {
        _horizonDiagnostics?.PlaybackEvent($"listener_error {ex.SocketErrorCode}");
        StopHorizon();
        _horizonStatus = ex.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied
            ? L.T("端口被占用或不可用，请换一个端口后应用") : L.F("监听失败 · {0}", ex.SocketErrorCode);
    }

    private void EndHorizonSession()
    {
        HorizonEnvelope.Target = 1;
        if (_horizonPlayback.Cancel()) PauseHorizonPlayback();
        _horizon = new();
        _gamePid = 0;
        _buttons.Read(false, HorizonDirection.None, HorizonDirection.None);
        _trackAnnouncement.Reset();
        if (!_cardPreviewing) _radioCard.Hide();
    }

    private void StopHorizon()
    {
        _horizonTimer?.Stop();
        _horizonReceiver?.Dispose();
        _horizonReceiver = null;
        FinishHorizonPreview();
        EndHorizonSession();
        _radioCard.Dispose();
        _checkGameAt = 0;
        _cardFailed = false;
        _horizonStatus = L.T("未启用");
    }

    private static int FindHorizon()
    {
        var games = Process.GetProcessesByName("ForzaHorizon6");
        try { return games.Length == 0 ? 0 : games[0].Id; }
        finally { foreach (var process in games) process.Dispose(); }
    }

    private void TickHorizon()
    {
        if (_horizonReceiver == null || _demo != null) return;
        long now = Environment.TickCount64;
        var diagnostics = _horizonDiagnostics?.IsRecording(now) == true ? _horizonDiagnostics : null;
        _horizon.PauseAtZeroSpeed = State.HorizonPauseAtZeroSpeed;
        _horizon.ZeroSpeedPauseMs = HorizonSession.NormalizeZeroSpeedPause(State.HorizonZeroSpeedPauseMs);
        _horizonReceiver.Drain(_horizon, now, diagnostics);
        // 只在 FH6 进程存在时应用遥测，避免单凭相同格式的数据触发联动。
        if (now >= _checkGameAt && (_gamePid != 0 || _horizon.Phase != HorizonPhase.Waiting))
        {
            _checkGameAt = now + 1500;
            int pid = FindHorizon();
            if (_gamePid != 0 && _gamePid != pid) EndHorizonSession();
            _gamePid = pid;
        }
        if (_gamePid == 0)
        {
            if (_horizon.Phase != HorizonPhase.Waiting) _horizon = new();
            _horizonStatus = L.F("等待 FH6 驾驶数据 · 127.0.0.1:{0}", State.HorizonPort);
            diagnostics?.Sample(now, _horizon, false, false, HorizonDirection.None);
            return;
        }

        bool first = _horizon.Tick(now);
        bool driving = _horizon.Phase == HorizonPhase.Driving;
        int volumePercent = ApplyHorizonGain(_horizon);
        var engine = AudioEngineService.Instance;
        if (first && State.HorizonAutoPlay && !engine.IsPlaying && !_pendingOnlineStart && !MvLayer.IsOpen &&
            _currentTrack is { } selected)
        {
            var request = _horizonPlayback.Start();
            if (engine.HasSource)
            {
                engine.Resume();
                FinishHorizonPlaybackStart(request);
            }
            else PlayTrack(selected, horizonPlayback: request);
        }
        var hwnd = TaskbarNative.ForegroundFor(_gamePid);
        bool active = driving && hwnd != IntPtr.Zero && !MvLayer.IsOpen;
        var enabled = HorizonDirection.None;
        if (State.HorizonPreviousEnabled) enabled |= HorizonDirection.Left;
        if (State.HorizonNextEnabled) enabled |= HorizonDirection.Right;
        bool pad = active && enabled != HorizonDirection.None && _horizon.Fresh(now);
        var interval = TimeSpan.FromMilliseconds(pad ? 32 : 100);
        if (_horizonTimer!.Interval != interval) _horizonTimer.Interval = interval;
        var pressed = pad || diagnostics != null ? ReadDirection() : null;
        var eligiblePress = pad ? pressed : null;
        int step = _buttons.Read(eligiblePress.HasValue, eligiblePress.GetValueOrDefault(), enabled);
        bool skipRequested = step != 0;
        diagnostics?.Sample(now, _horizon, hwnd != IntPtr.Zero, pad, enabled);
        diagnostics?.Input(pressed.GetValueOrDefault(), pad, step, skipRequested);
        if (skipRequested)
        {
            if (step > 0) PlayNext(); else PlayPrev();
        }
        _horizonStatus = _horizon.Phase == HorizonPhase.Waiting
            ? L.T("正在等待驾驶数据")
            : L.F("{0} · 播放器音量 {1}%", driving ? L.T("驾驶中") : L.T("遥测暂停"), volumePercent);
        if (_cardFailed) _horizonStatus += " · " + L.T("歌曲提示不可用");
        var playingTrack = engine.IsPlaying ? _horizonPlayingTrack : null;
        diagnostics?.Track(playingTrack?.Id, now);
        if (_cardPreviewing) return;
        var action = _trackAnnouncement.Update(active && State.HorizonOverlay, playingTrack?.Id,
            State.HorizonOverlaySeconds, now, paused: engine.HasSource && !engine.IsPlaying);
        if (action == HorizonCardAction.Show) UpdateHorizonCard(hwnd, show: true, playingTrack);
        else if (action == HorizonCardAction.Hide) _radioCard.Hide();
        else if (active && _radioCard.HasTrack) UpdateHorizonCard(hwnd, show: false);
    }

    private void FinishHorizonPlaybackStart(CancellationToken request)
    {
        if (request.CanBeCanceled && request == _horizonPlayback.Token && !AudioEngineService.Instance.IsPlaying)
            _horizonPlayback.Cancel();
    }

    private void PauseHorizonPlayback()
    {
        AudioEngineService.Instance.Pause();
        _media.SetPlaybackState(false, _currentTrack != null);
        BottomTransportBar.UpdateLyricSnippet(L.T("已暂停"));
    }

    private int ApplyHorizonGain(HorizonSession session)
    {
        float gain = session.Gain(State.HorizonDrivingPercent, State.HorizonQuietPercent);
        HorizonEnvelope.Target = gain;
        return (int)Math.Round(gain * 100);
    }

    private void UpdateHorizonCard(IntPtr hwnd, bool show, TrackItem? track = null)
    {
        try
        {
            if (show) _radioCard.Show(hwnd, track?.Title ?? L.T("驶向地平线"), track?.Artist ?? "Klang");
            else _radioCard.Follow(hwnd);
            _cardFailed = false;
        }
        catch (Exception ex)
        {
            _cardFailed = true;
            _horizonStatus = L.F("歌曲提示不可用 · {0}", ex.Message);
            _radioCard.Hide();
        }
    }

    // 试听用内存数据验证解析和音量包络，不触发起播或切歌。
    private void RunHorizonPreview()
    {
        if (_demo != null) { FinishHorizonPreview(); return; }
        if (!AudioEngineService.Instance.IsPlaying)
        {
            _horizonStatus = L.T("请先播放一首歌，再试听联动");
            return;
        }
        _beforeDemo = _horizonStatus;
        _demo = new HorizonSession();
        _demoStart = Environment.TickCount64;
        _horizonTimer ??= CreateHorizonTimer();
        _horizonTimer.Start();
        if (!_cardPreviewing) PreviewHorizon();
        TickDemo();
    }

    private void TickDemo()
    {
        if (_demo == null) return;
        long ms = Environment.TickCount64 - _demoStart;
        if (ms >= 8000) { FinishHorizonPreview(); return; }
        if (ms < 1000 || ms >= 5500)
        {
            Span<byte> data = stackalloc byte[HorizonSession.PacketSize];
            data.Clear();
            data[0] = 1;
            _demo.Receive(data, ms);
        }
        _demo.Tick(ms);
        int volumePercent = ApplyHorizonGain(_demo);
        string stage = _demo.Phase == HorizonPhase.Quiet ? L.T("遥测暂停") : ms < 5500 ? L.T("正在驾驶") : L.T("恢复驾驶");
        _horizonStatus = L.F("试听 · {0}，播放器音量 {1}%", stage, volumePercent);
    }

    private void FinishHorizonPreview()
    {
        StopHorizonCardPreview();
        if (_demo == null) return;
        _demo = null;
        _trackAnnouncement.Reset();
        try { _horizonReceiver?.DiscardPending(); }
        catch (SocketException ex) { HorizonError(ex); return; }

        _horizon.Tick(Environment.TickCount64);
        ApplyHorizonGain(_horizon);
        if (_horizonReceiver == null) _horizonTimer?.Stop();
        _horizonStatus = _beforeDemo;
    }

    private void PreviewHorizon()
    {
        if (_cardPreviewing)
        {
            StopHorizonCardPreview();
            return;
        }
        _trackAnnouncement.Reset();
        UpdateHorizonCard(WinRT.Interop.WindowNative.GetWindowHandle(this), show: true, _currentTrack);
        if (_cardFailed) return;
        _cardPreviewing = true;
        int duration = HorizonTrackAnnouncement.NormalizeDuration(State.HorizonOverlaySeconds);
        if (duration == HorizonTrackAnnouncement.Continuous) return;
        if (_previewTimer == null)
        {
            _previewTimer = DispatcherQueue.CreateTimer();
            _previewTimer.IsRepeating = false;
            _previewTimer.Tick += (_, _) => StopHorizonCardPreview();
        }
        _previewTimer.Interval = TimeSpan.FromSeconds(duration);
        _previewTimer.Start();
    }

    private void StopHorizonCardPreview()
    {
        if (!_cardPreviewing) return;
        _cardPreviewing = false;
        _previewTimer?.Stop();
        _radioCard.Hide();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PadState
    {
        public uint Packet;
        public ushort Buttons;
        public byte LeftTrigger, RightTrigger;
        public short LX, LY, RX, RY;
    }
    [DllImport("xinput1_4.dll")]
    private static extern uint XInputGetState(uint index, out PadState state);
    private static HorizonDirection? ReadDirection()
    {
        if (XInputGetState(0, out var state) != 0) return null;
        return (HorizonDirection)state.Buttons & (HorizonDirection.Left | HorizonDirection.Right);
    }
}

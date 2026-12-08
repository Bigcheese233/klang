using System;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace Klang_WinUI.Services;

internal enum HorizonPhase { Waiting, Driving, Quiet }

// FH6 Data Out: https://support.forza.net/hc/en-us/articles/51744149102611
// The game stops sending during menus, rewind and replays. Silence is ambiguous.
internal sealed class HorizonSession
{
    public const int PacketSize = 324;
    public const int DefaultPort = 5500;
    public const int GraceMs = 1200;
    public const int ZeroSpeedPauseStepMs = 100;
    public const int MaxZeroSpeedPauseMs = 1000;
    public const int DefaultZeroSpeedPauseMs = ZeroSpeedPauseStepMs;
    private const int SpeedOffset = 256; // FH6's 324-byte Data Out layout.
    public HorizonPhase Phase { get; private set; }
    private long _lastDrive;
    private long? _zeroSpeedSince;
    public bool PauseAtZeroSpeed { get; set; }
    public int ZeroSpeedPauseMs { get; set; } = DefaultZeroSpeedPauseMs;
    public bool Fresh(long now) => Phase == HorizonPhase.Driving && now - _lastDrive < 180;
    public bool Started { get; private set; }

    public static bool ValidPort(int port) => port is >= 1024 and <= 65535 and not (>= 5200 and <= 5300);

    public static int NormalizeZeroSpeedPause(int milliseconds) =>
        milliseconds is >= ZeroSpeedPauseStepMs and <= MaxZeroSpeedPauseMs && milliseconds % ZeroSpeedPauseStepMs == 0
            ? milliseconds : DefaultZeroSpeedPauseMs;

    internal static float ReadSpeed(ReadOnlySpan<byte> packet) => BinaryPrimitives.ReadSingleLittleEndian(packet[SpeedOffset..]);

    public bool Receive(ReadOnlySpan<byte> packet, long now)
    {
        if (packet.Length != PacketSize) return false;
        int race = BinaryPrimitives.ReadInt32LittleEndian(packet);
        if (race is not (0 or 1)) return false;
        if (race == 1)
        {
            if (now - _lastDrive >= GraceMs) _zeroSpeedSince = null;
            _lastDrive = now;
            Phase = HorizonPhase.Driving;
            if (PauseAtZeroSpeed && ReadSpeed(packet) == 0f)
            {
                _zeroSpeedSince ??= now;
                if (now - _zeroSpeedSince.Value >= ZeroSpeedPauseMs) Phase = HorizonPhase.Quiet;
            }
            else _zeroSpeedSince = null;
        }
        else
        {
            _zeroSpeedSince = null;
            if (Phase != HorizonPhase.Waiting) Phase = HorizonPhase.Quiet;
        }
        return true;
    }

    // Only the first driving transition can request playback. Never toggle on a reconnect.
    public bool Tick(long now)
    {
        if (Phase == HorizonPhase.Driving && now - _lastDrive >= GraceMs) Phase = HorizonPhase.Quiet;
        if (Started || Phase != HorizonPhase.Driving) return false;
        Started = true;
        return true;
    }

    public float Gain(int drivingPercent, int quietPercent)
    {
        if (Phase == HorizonPhase.Waiting) return 1f;
        float driving = Math.Clamp(drivingPercent, 0, 100) / 100f;
        return Phase == HorizonPhase.Quiet
            ? driving * (Math.Clamp(quietPercent, 0, 100) / 100f)
            : driving;
    }
}

// UI thread drains a bounded batch from loopback. Raw packets are not retained.
internal sealed class HorizonReceiver : IDisposable
{
    private readonly Socket _socket = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
    private readonly byte[] _buffer = new byte[65535];

    public HorizonReceiver(int port)
    {
        try
        {
            _socket.ExclusiveAddressUse = true;
            _socket.Blocking = false;
            _socket.Bind(new IPEndPoint(IPAddress.Loopback, port));
        }
        catch { _socket.Dispose(); throw; }
    }
    public int Port => ((IPEndPoint)_socket.LocalEndPoint!).Port;
    public void DiscardPending() => Drain(null, 0);

    public void Drain(HorizonSession? session, long now, HorizonDiagnostics? diagnostics = null)
    {
        for (int i = 0; i < 64; i++)
        {
            int n = _socket.Receive(_buffer, SocketFlags.None, out var error);
            if (error == SocketError.WouldBlock) break;
            if (error != SocketError.Success) throw new SocketException((int)error);
            if (session == null) continue;
            var packet = _buffer.AsSpan(0, n);
            bool accepted = session.Receive(packet, now);
            diagnostics?.Receive(packet, accepted);
        }
    }
    public void Dispose() => _socket.Dispose();
}

// One scalar crosses from UI to audio. The envelope runs on the audio thread,
// after the ordinary volume/ReplayGain calculation, without editing either.
internal sealed class HorizonEnvelope
{
    public static volatile float Target = 1;
    private float _current = Target, _to;
    private double _step;
    public HorizonEnvelope() => _to = _current;
    private int _left;
    public void BeginBlock(int rate)
    {
        float target = Target;
        if (target == _to) return;
        _to = target;
        _left = Math.Max(1, (int)(rate * (target < _current ? 0.5 : 0.8)));
        _step = ((double)_current - target) / _left;
    }
    public float Next()
    {
        if (_left > 0) _current = (float)(_to + _step * --_left);
        return _current;
    }
}

[Flags]
internal enum HorizonDirection { None = 0, Left = 4, Right = 8 }

internal sealed class HorizonButtons
{
    private bool _wasActive;
    private HorizonDirection _previous;

    public int Read(bool active, HorizonDirection pressed, HorizonDirection enabled)
    {
        var edge = active && _wasActive ? pressed & ~_previous & enabled : HorizonDirection.None;
        _wasActive = active;
        _previous = pressed;
        if (edge != pressed) return 0;
        return edge switch { HorizonDirection.Left => -1, HorizonDirection.Right => 1, _ => 0 };
    }
}

// A session owns only the audio it started and its automatic continuations.
internal sealed class HorizonPlaybackOwnership
{
    private sealed record Playback(CancellationTokenSource Source, CancellationToken Token);
    private Playback? _current;

    public CancellationToken Token => Volatile.Read(ref _current)?.Token ?? default;

    public CancellationToken Start()
    {
        var source = new CancellationTokenSource();
        var playback = new Playback(source, source.Token);
        Cancel(Interlocked.Exchange(ref _current, playback));
        return playback.Token;
    }

    public bool Cancel() => Cancel(Interlocked.Exchange(ref _current, null));

    private static bool Cancel(Playback? playback)
    {
        if (playback == null) return false;
        using (playback.Source) playback.Source.Cancel();
        return true;
    }
}

internal enum HorizonCardAction { None, Show, Hide }

internal sealed class HorizonTrackAnnouncement
{
    public const int DefaultSeconds = 10;
    public const int MaxSeconds = 10;
    public const int Continuous = 0;

    private bool _wasEligible;
    private long? _visibleUntil;
    private string? _lastPlayingTrackId;

    public static int NormalizeDuration(int seconds) => seconds is >= Continuous and <= MaxSeconds
        ? seconds : DefaultSeconds;

    public void Reset()
    {
        _wasEligible = false;
        _visibleUntil = null;
    }

    public HorizonCardAction Update(bool eligible, string? playingTrackId, int seconds, long now, bool paused = false)
    {
        int duration = NormalizeDuration(seconds);
        bool continuous = duration == Continuous;
        bool changed = playingTrackId != null && playingTrackId != _lastPlayingTrackId;
        // 限时提示要求始终在前台驾驶。持续显示可在恢复驾驶后显示当前曲目。
        bool show = playingTrackId != null && (continuous ? _visibleUntil != long.MaxValue || changed
            : _wasEligible && changed);
        _wasEligible = eligible;
        if (playingTrackId != null) _lastPlayingTrackId = playingTrackId;

        if (!eligible || paused || (continuous && playingTrackId == null)) return Hide();
        if (show)
        {
            _visibleUntil = continuous ? long.MaxValue : now + duration * 1000L;
            return HorizonCardAction.Show;
        }

        // 切歌或缓冲期间可以暂时没有音源，限时提示仍按原定时结束。
        if (!continuous && _visibleUntil == long.MaxValue) _visibleUntil = now + duration * 1000L;
        return _visibleUntil is long end && now >= end ? Hide() : HorizonCardAction.None;
    }

    private HorizonCardAction Hide()
    {
        if (_visibleUntil == null) return HorizonCardAction.None;
        _visibleUntil = null;
        return HorizonCardAction.Hide;
    }
}

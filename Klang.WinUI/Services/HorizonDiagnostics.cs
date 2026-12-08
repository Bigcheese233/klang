using System;
using System.Buffers.Binary;
using System.IO;

namespace Klang_WinUI.Services;

// Opt-in, local-only sampling. Log counters and playback events, never packet bodies or track IDs.
internal sealed class HorizonDiagnostics
{
    private const int DurationMs = 5 * 60 * 1000;
    private readonly long _endAt;
    private long _nextSample;
    private string? _path;
    private int _raceOn, _raceOff, _invalid, _timestampChanges;
    private uint _firstTimestamp, _lastTimestamp;
    private float _minSpeed = float.PositiveInfinity, _maxSpeed = float.NegativeInfinity;
    private HorizonDirection _previousDirection;
    private string? _previousTrack;

    private HorizonDiagnostics(string path, long now)
    {
        _path = path;
        _nextSample = now + 1000;
        _endAt = now + DurationMs;
        Write("session_start duration_s=300 speed_unit=m/s");
    }

    public static HorizonDiagnostics? Start()
    {
        string? path = Environment.GetEnvironmentVariable("KLANG_FH6_DIAGNOSTICS");
        if (string.IsNullOrWhiteSpace(path)) return null;
        var diagnostics = new HorizonDiagnostics(path, Environment.TickCount64);
        return diagnostics._path == null ? null : diagnostics;
    }

    public bool IsRecording(long now) => _path != null && now < _endAt;

    public void Receive(ReadOnlySpan<byte> packet, bool accepted)
    {
        if (!accepted)
        {
            _invalid++;
            return;
        }

        uint timestamp = BinaryPrimitives.ReadUInt32LittleEndian(packet[4..]);
        if (_raceOn + _raceOff == 0) _firstTimestamp = timestamp;
        else if (_lastTimestamp != timestamp) _timestampChanges++;
        _lastTimestamp = timestamp;
        if (packet[0] == 1) _raceOn++;
        else _raceOff++;

        float speed = HorizonSession.ReadSpeed(packet);
        if (!float.IsFinite(speed)) return;
        _minSpeed = Math.Min(_minSpeed, speed);
        _maxSpeed = Math.Max(_maxSpeed, speed);
    }

    public void Sample(long now, HorizonSession session, bool gameForeground, bool padEligible, HorizonDirection enabled)
    {
        if (!IsRecording(now) || now < _nextSample) return;
        _nextSample = now + 1000;
        string telemetry = _raceOn + _raceOff == 0 ? "" : FormattableString.Invariant(
            $" timestamp_first={_firstTimestamp} timestamp_last={_lastTimestamp} timestamp_changes={_timestampChanges}");
        if (float.IsFinite(_minSpeed))
            telemetry += FormattableString.Invariant($" speed_min={_minSpeed:F2} speed_max={_maxSpeed:F2}");
        var zeroSpeedPause = session.PauseAtZeroSpeed ? session.ZeroSpeedPauseMs.ToString() : "off";
        Write($"telemetry race_on={_raceOn} race_off={_raceOff} invalid={_invalid}{telemetry} phase={session.Phase} zero_speed_pause_ms={zeroSpeedPause} foreground={gameForeground} pad_eligible={padEligible} enabled={enabled}");
        _raceOn = _raceOff = _invalid = _timestampChanges = 0;
        _minSpeed = float.PositiveInfinity;
        _maxSpeed = float.NegativeInfinity;
    }

    public void Input(HorizonDirection direction, bool eligible, int step, bool accepted)
    {
        if (direction != _previousDirection || step != 0)
            Write($"dpad direction={direction} eligible={eligible} step={step} skip_requested={accepted}");
        _previousDirection = direction;
    }

    public void Track(string? id, long now)
    {
        if (!IsRecording(now) || id == null || id == _previousTrack) return;
        _previousTrack = id;
        Write("track_changed");
    }

    public void PlaybackEvent(string eventName)
    {
        if (IsRecording(Environment.TickCount64)) Write(eventName);
    }

    private void Write(string line)
    {
        if (_path == null) return;
        try { File.AppendAllText(_path, $"{DateTime.Now:HH:mm:ss.fff} {line}{Environment.NewLine}"); }
        catch (ArgumentException) { _path = null; }
        catch (IOException) { _path = null; }
        catch (UnauthorizedAccessException) { _path = null; }
    }
}

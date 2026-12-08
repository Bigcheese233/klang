using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using Klang_WinUI.Services;

int count = 0;
void Check(bool ok, string name)
{
    if (!ok) throw new Exception(name);
    Console.WriteLine($"PASS {++count}  {name}");
}
var data = new byte[324];
var s = new HorizonSession();
Check(s.Phase == HorizonPhase.Waiting && !s.Tick(1) && s.Gain(40, 30) == 1, "waiting preserves the main volume");
Check(!s.Receive(new byte[323], 0) && !s.Receive(new byte[325], 0), "reject wrong sizes");
Check(s.Receive(data, 0) && s.Phase == HorizonPhase.Waiting, "no first start on menu");
BinaryPrimitives.WriteInt32LittleEndian(data, -1);
Check(!s.Receive(data, 0), "invalid race flag");
BinaryPrimitives.WriteInt32LittleEndian(data, 1);
Check(s.Receive(data, 100) && s.Tick(100) && s.Phase == HorizonPhase.Driving, "first drive");
Check(s.Gain(60, 30) == .6f && s.Gain(0, 30) == 0, "driving volume scales the main volume, including mute");
Check(s.Fresh(150) && !s.Fresh(300), "disable controller before quiet grace");
Check(!s.Tick(1299) && s.Phase == HorizonPhase.Driving, "ignore transient gaps");
Check(!s.Tick(1300) && s.Phase == HorizonPhase.Quiet && s.Gain(100, 30) == .3f, "quiet after grace");
Check(Math.Abs(s.Gain(60, 30) - .18f) < .0001f, "quiet volume is relative to the configured driving volume");
Check(s.Gain(100, -99) == 0 && s.Gain(200, 200) == 1, "safe gain bounds");
Check(s.Receive(data, 1400) && !s.Tick(1400) && s.Gain(60, 30) == .6f, "reconnect restores the configured driving volume without requesting playback");
Check(s.Receive(new byte[324], 1500) && s.Phase == HorizonPhase.Quiet, "explicit stop");
var stopped = new HorizonSession { PauseAtZeroSpeed = true, ZeroSpeedPauseMs = 1000 };
var zeroSpeed = new byte[324];
zeroSpeed[0] = 1;
var moving = (byte[])zeroSpeed.Clone();
BinaryPrimitives.WriteSingleLittleEndian(moving.AsSpan(256), 0.01f);
stopped.Receive(moving, 0);
stopped.Tick(0);
stopped.Receive(zeroSpeed, 100);
stopped.Receive(zeroSpeed, 1099);
Check(stopped.Fresh(1099), "zero speed under one second still allows controller input");
stopped.Receive(zeroSpeed, 1100);
Check(stopped.Phase == HorizonPhase.Quiet && !stopped.Fresh(1100) && stopped.Gain(100, 30) == .3f,
    "one second at zero speed disables controller input and applies quiet volume");
stopped.Receive(zeroSpeed, 1250);
Check(!stopped.Fresh(1250), "ongoing zero speed packets keep telemetry paused");
stopped.Receive(moving, 1300);
Check(stopped.Fresh(1300) && !stopped.Tick(1300), "motion restores controller input without restarting playback");
stopped.Receive(zeroSpeed, 1400);
Check(stopped.Fresh(1400), "motion resets the zero speed timer");
stopped.Receive(zeroSpeed, 2600);
Check(stopped.Fresh(2600), "telemetry gap resets the zero speed timer");
stopped.Receive(new byte[324], 2750);
stopped.Receive(zeroSpeed, 3600);
Check(stopped.Fresh(3600), "explicit telemetry pause resets the zero speed timer");
stopped.PauseAtZeroSpeed = false;
stopped.Receive(zeroSpeed, 4700);
Check(stopped.Fresh(4700), "disabling the option keeps zero speed driving packets active");
for (int delay = 100; delay <= 1000; delay += 100)
{
    var adjustableStop = new HorizonSession { PauseAtZeroSpeed = true, ZeroSpeedPauseMs = HorizonSession.NormalizeZeroSpeedPause(delay) };
    adjustableStop.Receive(zeroSpeed, 0);
    adjustableStop.Receive(zeroSpeed, delay - 1);
    bool wasDriving = adjustableStop.Fresh(delay - 1);
    adjustableStop.Receive(zeroSpeed, delay);
    Check(wasDriving && !adjustableStop.Fresh(delay) && adjustableStop.Phase == HorizonPhase.Quiet,
        $"zero speed pause takes effect at {delay} ms");
}
Check(new HorizonSession().ZeroSpeedPauseMs == 100
    && HorizonSession.NormalizeZeroSpeedPause(0) == 100
    && HorizonSession.NormalizeZeroSpeedPause(245) == 100
    && HorizonSession.NormalizeZeroSpeedPause(1100) == 100, "new and invalid delay settings use the 100 ms default");
Check(!HorizonSession.ValidPort(0) && !HorizonSession.ValidPort(5200) && !HorizonSession.ValidPort(5300)
    && HorizonSession.ValidPort(5500) && !HorizonSession.ValidPort(65536), "port checks");
var buttons = new HorizonButtons();
const HorizonDirection none = HorizonDirection.None, left = HorizonDirection.Left, right = HorizonDirection.Right;
const HorizonDirection both = left | right;
Check(buttons.Read(false, right, both) == 0 && buttons.Read(true, right, both) == 0, "no held input across focus");
Check(buttons.Read(true, none, both) == 0 && buttons.Read(true, right, both) == 1
    && buttons.Read(true, right, both) == 0, "one step per press");
Check(buttons.Read(true, none, left) == 0 && buttons.Read(true, right, left) == 0
    && buttons.Read(true, left, left) == -1, "only the enabled left direction triggers");
Check(buttons.Read(true, none, right) == 0 && buttons.Read(true, left, right) == 0
    && buttons.Read(true, right, right) == 1, "only the enabled right direction triggers");
Check(buttons.Read(true, none, both) == 0 && buttons.Read(true, both, both) == 0
    && buttons.Read(true, right, both) == 0, "releasing one of two held directions does not trigger a late skip");

var owner = new HorizonPlaybackOwnership();
Check(!owner.Cancel() && !owner.Token.CanBeCanceled, "ending an unused session does not claim manual playback");
var autoStart = owner.Start();
using var initialRequest = CancellationTokenSource.CreateLinkedTokenSource(autoStart);
Check(owner.Cancel() && initialRequest.IsCancellationRequested && !owner.Token.CanBeCanceled,
    "ending the session cancels a pending auto-start request");
var playing = owner.Start();
using var automaticNext = CancellationTokenSource.CreateLinkedTokenSource(owner.Token);
Check(owner.Cancel() && playing.IsCancellationRequested && automaticNext.IsCancellationRequested,
    "manual takeover cancels an outstanding automatic queue continuation");
using var manualRequest = new CancellationTokenSource();
Check(!owner.Cancel() && !manualRequest.IsCancellationRequested,
    "ending a session after manual takeover does not cancel the new request");
var oldSession = owner.Start();
var nextSession = owner.Start();
Check(oldSession.IsCancellationRequested && !nextSession.IsCancellationRequested,
    "starting another session cancels only the old session");
owner.Cancel();
var announcement = new HorizonTrackAnnouncement();
Check(announcement.Update(true, "a", 5, 0) == HorizonCardAction.None &&
    announcement.Update(true, "a", 5, 100) == HorizonCardAction.None,
    "starting or continuing to drive does not display the current song");
Check(announcement.Update(true, "b", 5, 200) == HorizonCardAction.Show &&
    announcement.Update(true, "b", 5, 300) == HorizonCardAction.None,
    "a track change during continuous foreground driving displays once");
Check(announcement.Update(false, "b", 5, 400) == HorizonCardAction.Hide &&
    announcement.Update(false, "b", 5, 500) == HorizonCardAction.None &&
    announcement.Update(true, "b", 5, 600) == HorizonCardAction.None,
    "leaving gameplay hides the card and returning does not redisplay the song");
Check(announcement.Update(false, "c", 5, 700) == HorizonCardAction.None &&
    announcement.Update(true, "c", 5, 800) == HorizonCardAction.None,
    "a track change in a menu is not displayed on return");
Check(announcement.Update(false, "c", 5, 900) == HorizonCardAction.None &&
    announcement.Update(true, "d", 5, 1000) == HorizonCardAction.None &&
    announcement.Update(true, "e", 5, 1100) == HorizonCardAction.Show,
    "returning to the game establishes a new baseline without displaying a card");
Check(announcement.Update(true, null, 5, 1200, paused: true) == HorizonCardAction.Hide &&
    announcement.Update(true, "e", 5, 1300) == HorizonCardAction.None &&
    announcement.Update(true, "f", 5, 1400) == HorizonCardAction.Show,
    "pausing audio hides the timed card without redisplaying the same track on resume");
Check(Enumerable.Range(0, 11).All(seconds => HorizonTrackAnnouncement.NormalizeDuration(seconds) == seconds)
    && HorizonTrackAnnouncement.NormalizeDuration(-1) == 10
    && HorizonTrackAnnouncement.NormalizeDuration(11) == 10, "card duration accepts continuous and 1 through 10 seconds");

var timedCard = new HorizonTrackAnnouncement();
timedCard.Update(true, "a", 10, 0);
Check(timedCard.Update(true, null, 10, 100) == HorizonCardAction.None &&
    timedCard.Update(true, null, 10, 900) == HorizonCardAction.None &&
    timedCard.Update(true, "b", 10, 1000) == HorizonCardAction.Show,
    "a new timed card waits for the new track to start after buffering");
Check(timedCard.Update(true, "b", 10, 1050) == HorizonCardAction.None &&
    timedCard.Update(true, null, 10, 2000) == HorizonCardAction.None &&
    timedCard.Update(true, "b", 10, 3000) == HorizonCardAction.None &&
    timedCard.Update(true, null, 10, 10999) == HorizonCardAction.None &&
    timedCard.Update(true, null, 10, 11000) == HorizonCardAction.Hide,
    "10-second card stays visible across playback gaps and hides at its deadline");
Check(timedCard.Update(true, "c", 1, 12000) == HorizonCardAction.Show &&
    timedCard.Update(true, "d", 1, 12500) == HorizonCardAction.Show &&
    timedCard.Update(true, "d", 1, 13000) == HorizonCardAction.None &&
    timedCard.Update(true, "d", 1, 13500) == HorizonCardAction.Hide,
    "switching again replaces the card and starts a new one-second deadline");

var continuousCard = new HorizonTrackAnnouncement();
Check(continuousCard.Update(true, "a", 0, 0) == HorizonCardAction.Show &&
    continuousCard.Update(true, "a", 0, 100) == HorizonCardAction.None &&
    continuousCard.Update(true, "b", 0, 200) == HorizonCardAction.Show,
    "continuous card shows immediately and redraws only on a track change");
Check(continuousCard.Update(false, "b", 0, 300) == HorizonCardAction.Hide &&
    continuousCard.Update(true, "b", 0, 400) == HorizonCardAction.Show &&
    continuousCard.Update(true, null, 0, 500) == HorizonCardAction.Hide &&
    continuousCard.Update(true, "b", 0, 600) == HorizonCardAction.Show,
    "continuous card returns after foreground or playback is restored");
Check(continuousCard.Update(true, "b", 10, 700) == HorizonCardAction.None &&
    continuousCard.Update(true, "b", 10, 10699) == HorizonCardAction.None &&
    continuousCard.Update(true, "b", 10, 10700) == HorizonCardAction.Hide,
    "switching from continuous to timed gives the visible card a deadline");
foreach (int rate in new[] { 44100, 48000, 96000 })
{
    var gain = new HorizonEnvelope();
    HorizonEnvelope.Target = .3f;
    gain.BeginBlock(rate);
    float previous = 1;
    for (int i = 0; i < rate / 2; i++)
    {
        float current = gain.Next();
        if (current > previous || current < .3f) throw new Exception("non-monotone fade down");
        previous = current;
    }
    Check(previous == .3f && new HorizonEnvelope().Next() == .3f, $"500ms quiet, new track at {rate}");
    HorizonEnvelope.Target = 1;
    gain.BeginBlock(rate);
    for (int i = 0; i < rate * 8 / 10; i++)
    {
        float current = gain.Next();
        if (current < previous || current > 1) throw new Exception("non-monotone fade up");
        previous = current;
    }
    Check(previous == 1, $"800ms restore at {rate}");
}
var envelope = new HorizonEnvelope();
HorizonEnvelope.Target = 0;
envelope.BeginBlock(48000);
for (int i = 0; i < 12000; ++i) envelope.Next();
HorizonEnvelope.Target = 1;
envelope.BeginBlock(48000);
Check(Math.Abs(envelope.Next() - .5) < .001, "reverse fade without level jump");
bool received;
int port;
using (var receiver = new HorizonReceiver(0))
{
    port = receiver.Port;
    using var sender = new UdpClient(AddressFamily.InterNetwork);
    var ep = new IPEndPoint(IPAddress.Loopback, port);
    s = new HorizonSession();
    receiver.Drain(s, 0);
    sender.Send(new byte[1600], ep);
    sender.Send(data, ep);
    received = SpinWait.SpinUntil(() => { receiver.Drain(s, 50); return s.Tick(50); }, 1500);
    bool occupied = false;
    try { using var duplicate = new HorizonReceiver(port); } catch (SocketException) { occupied = true; }
    Check(occupied, "exclusive port");
}
using var retry = new HorizonReceiver(port);
Check(retry.Port == port, "release and rebind");
if (!received)
{
    Console.Error.WriteLine($"FAIL UDP loopback timed out ({count} other checks passed)");
    return 1;
}
Check(received, "loopback UDP bad then good");
using (var receiver = new HorizonReceiver(0))
using (var sender = new UdpClient(AddressFamily.InterNetwork))
{
    var target = new IPEndPoint(IPAddress.Loopback, receiver.Port);
    var previouslyDriving = new HorizonSession();
    previouslyDriving.Receive(data, 0);
    previouslyDriving.Tick(0);
    sender.Send(data, target);
    receiver.DiscardPending();

    receiver.Drain(previouslyDriving, 8000);
    Check(!previouslyDriving.Tick(8000) && previouslyDriving.Phase == HorizonPhase.Quiet,
        "queued driving data cannot extend a session during preview");

    var afterPreview = new HorizonSession();
    sender.Send(data, target);
    receiver.DiscardPending();
    receiver.Drain(afterPreview, 8000);
    Check(!afterPreview.Tick(8000) && afterPreview.Phase == HorizonPhase.Waiting,
        "ending preview does not treat discarded data as a first drive");

    sender.Send(data, target);
    Check(SpinWait.SpinUntil(() =>
    {
        receiver.Drain(afterPreview, 8100);
        return afterPreview.Tick(8100);
    }, 1500), "fresh driving data starts a session after preview");
}
string diagnosticPath = Path.Combine(Path.GetTempPath(), $"Klang.FH6-{Guid.NewGuid():N}.log");
string? oldDiagnosticPath = Environment.GetEnvironmentVariable("KLANG_FH6_DIAGNOSTICS");
try
{
    Environment.SetEnvironmentVariable("KLANG_FH6_DIAGNOSTICS", diagnosticPath);
    var diagnostics = HorizonDiagnostics.Start() ?? throw new Exception("Unable to start FH6 diagnostics");
    using var sender = new UdpClient(AddressFamily.InterNetwork);
    var target = new IPEndPoint(IPAddress.Loopback, retry.Port);
    long now = Environment.TickCount64;
    s = new HorizonSession();
    data[0] = 0;
    BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4), 900);
    BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(256), 0f);
    sender.Send(data, target);
    sender.Send(new byte[323], target);
    data[0] = 1;
    BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4), 917);
    BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(256), 22.5f);
    sender.Send(data, target);
    Check(SpinWait.SpinUntil(() =>
    {
        retry.Drain(s, now, diagnostics);
        return s.Phase == HorizonPhase.Driving;
    }, 1500), "diagnostics observe the production receiver");
    s.PauseAtZeroSpeed = true;
    s.ZeroSpeedPauseMs = 300;
    diagnostics.Sample(now + 1000, s, true, true, right);
    diagnostics.Input(right, true, 1, true);
    diagnostics.Track("private-test-track", now);
    diagnostics.PlaybackEvent("natural_track_end");
    string log = File.ReadAllText(diagnosticPath);
    Check(log.Contains("race_on=1 race_off=1 invalid=1")
        && log.Contains("timestamp_first=900 timestamp_last=917 timestamp_changes=1")
        && log.Contains("speed_min=0.00 speed_max=22.50") && log.Contains("zero_speed_pause_ms=300"),
        "log records race flag, packet timestamp, speed range and selected zero speed delay");
    Check(log.Contains("direction=Right eligible=True step=1 skip_requested=True")
        && log.Contains("track_changed") && log.Contains("natural_track_end")
        && !log.Contains("private-test-track"), "log distinguishes pad requests from natural endings without retaining track IDs");
    Check(!diagnostics.IsRecording(now + 301000), "diagnostic session expires automatically");
}
finally
{
    Environment.SetEnvironmentVariable("KLANG_FH6_DIAGNOSTICS", oldDiagnosticPath);
    File.Delete(diagnosticPath);
}
Console.WriteLine($"{count} checks passed");
return 0;

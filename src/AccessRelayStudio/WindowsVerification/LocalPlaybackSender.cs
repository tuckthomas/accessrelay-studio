using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using EliteScriptStudio.Core;
using EliteScriptStudio.RemotePlay;
using static EliteScriptStudio.RemotePlay.GStreamerNative;

namespace EliteScriptStudio.Desktop;

// Synthetic test media for the offline host and the isolated compilation experiment.
internal sealed class LocalPlaybackSender : IDisposable
{
    private readonly nint _pipeline, _remote;
    private readonly MessageHandler _channel, _ack;
    private int _messages;
    private readonly string? _responseFolder;
    private readonly MessageHandler? _input;
    private readonly long[] _actions = new long[30];
    private int _actionCount;
    private nint _marker, _tone;
    internal bool CompleteHandshake => Volatile.Read(ref _messages) == 511;

    // Check the actual wire data on the receiving peer, without recording payloads.
    private static int ValidateMessage(string payload)
    {
        using var doc = JsonDocument.Parse(payload);
        var root = doc.RootElement;
        if (root.TryGetProperty("message", out var control))
            return control.GetString() switch
            {
                "authorizationRequest" when Guid.TryParse(root.GetProperty("accessKey").GetString(), out _) => 2,
                "gamepadChanged" when root.GetProperty("gamepadIndex").GetInt32() == 0 && !root.GetProperty("wasAdded").GetBoolean() => 4,
                "videoKeyframeRequested" when root.GetProperty("ifrRequested").GetBoolean() => 8,
                _ => 0
            };
        if (!Guid.TryParse(root.GetProperty("id").GetString(), out _)) return 0;
        string? type = root.GetProperty("type").GetString(), cv = root.GetProperty("cv").GetString();
        if (type == "Handshake" && cv == "0" && root.GetProperty("version").GetString() == "messageV1") return 1;
        if (type != "Message" || cv != "") return 0;
        var text = root.GetProperty("content").GetString();
        return root.GetProperty("target").GetString() switch
        {
            "/streaming/systemUi/configuration" when text == """{"version":[0,2,0],"systemUis":[]}""" => 16,
            "/streaming/characteristics/orientationchanged" when text == """{"orientation":0}""" => 32,
            "/streaming/characteristics/touchinputenabledchanged" when text == """{"touchInputEnabled":false}""" => 64,
            "/streaming/characteristics/clientdevicecapabilities" when text == "{}" => 128,
            "/streaming/characteristics/dimensionschanged" when text == """{"horizontal":1920,"vertical":1080,"preferredWidth":1920,"preferredHeight":1080,"safeAreaLeft":0,"safeAreaTop":0,"safeAreaRight":1920,"safeAreaBottom":1080,"supportsCustomResolution":true}""" => 256,
            _ => 0
        };
    }

    internal LocalPlaybackSender(bool highDefinition = false, string? responseFolder = null)
    {
        if (responseFolder != null && !GStreamerPeer.LocalCuesMuted)
            throw new InvalidOperationException("The response test requires a non-playing audio sink.");
        _responseFolder = responseFolder;
        _pipeline = gst_parse_launch(LocalPlaybackMedia.Pipeline(highDefinition, responseFolder != null), out var error);
        if (error != 0 || _pipeline == 0)
        {
            if (_pipeline != 0) gst_object_unref(_pipeline);
            throw Error(error, "Unavailable local playback codecs.");
        }
        _remote = gst_bin_get_by_name(_pipeline, "remote");
        try { BindLoopback(_remote); }
        catch
        {
            if (_remote != 0) gst_object_unref(_remote);
            gst_object_unref(_pipeline);
            throw;
        }
        if (responseFolder != null)
        {
            _marker = gst_bin_get_by_name(_pipeline, "choice");
            _tone = gst_bin_get_by_name(_pipeline, "tone");
            _input = OnInput;
        }
        _ack = (channel, message, _) =>
        {
            int bit;
            try { bit = ValidateMessage(Text(message)); }
            catch (Exception) { return; } // Never throw across a native callback.
            Interlocked.Or(ref _messages, bit);
            if (bit == 1)
                gst_webrtc_data_channel_send_string_full(channel, """{"type":"HandshakeAck"}""", 0);
        };
        _channel = (_, channel, _) =>
        {
            GetPointer(channel, "label", out var label, 0);
            string name = Text(label);
            g_free(label);
            if (name == "input" && _input != null) g_signal_connect_data(channel, "on-message-data", _input, 0, 0, 0);
            if (name is "message" or "control") g_signal_connect_data(channel, "on-message-string", _ack, 0, 0, 0);
        };
        g_signal_connect_data(_remote, "on-data-channel", _channel, 0, 0, 0);
        gst_element_set_state(_pipeline, 4);
    }

    // A two-state menu surrogate toggles only after the local WebRTC endpoint
    // receives D-pad Down. A second process checks the painted player window.
    private void OnInput(nint channel, nint payload, nint data)
    {
        try
        {
            var bytes = g_bytes_get_data(payload, out var length);
            if (length != 38 || bytes == 0) return;
            int buttons = Marshal.ReadInt16(bytes, 16);
            lock (_actions)
            {
                if (_marker == 0 || _tone == 0) return;
                if (buttons == 0) { gst_util_set_object_arg(_tone, "volume", "0"); return; }
                if (buttons != 0x200 || _actionCount >= _actions.Length) return;
                _actions[_actionCount++] = Stopwatch.GetTimestamp();
                gst_util_set_object_arg(_tone, "volume", "0.04");
                gst_util_set_object_arg(_marker, "foreground-color", _actionCount % 2 == 1 ? "0xff19412b" : "0xff17294d");
            }
        }
        catch (Exception) { } // No managed exceptions across a native callback. Missing events fail the observer.
    }

    internal static async Task ExerciseInputAsync(GStreamerPeer peer, string directory, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        var ct = timeout.Token;
        while (!File.Exists(Path.Combine(directory, "observer.ready"))) await Task.Delay(25, ct);
        using var log = new StreamWriter(new FileStream(Path.Combine(directory, "dispatch.csv"), FileMode.CreateNew, FileAccess.Write, FileShare.Read));
        log.WriteLine("Action,StartTicks,AcceptedTicks,ReleaseTicks");
        using (var pad = peer.AttachController())
        {
            if (pad.UsesVirtualDevice) throw new InvalidOperationException("The test requires a local input channel.");
            for (int i = 1; i <= 30; i++)
            {
                // Vary the phase relative to the sender's 60 Hz clock.
                await Task.Delay(730 + (i * 47) % 119, ct);
                long start = Stopwatch.GetTimestamp();
                if (!pad.TryWrite(new ControllerState { Buttons = (ushort)ControlId.DPadDown }))
                    throw new IOException("The local channel rejected the press.");
                long accepted = Stopwatch.GetTimestamp();
                await Task.Delay(60, ct);
                if (!pad.TryWrite(default)) throw new IOException("The local channel rejected neutral.");
                log.WriteLine($"{i},{start},{accepted},{Stopwatch.GetTimestamp()}");
            }
        }
        if (peer.HasControllerOutput) throw new InvalidOperationException("The response test retained input.");
        await log.FlushAsync(ct);
        await Task.Delay(2500, ct);
        using var done = new FileStream(Path.Combine(directory, "dispatch.done"), FileMode.CreateNew);
    }

    internal string Answer(string offer, CancellationToken ct)
    {
        GStreamerPeer.SetDescription(_remote, "set-remote-description", 1, offer, ct);
        string answer = GStreamerPeer.WithPromise(_remote, "create-answer", 0, reply =>
            GStreamerPeer.DescriptionText(g_value_get_boxed(gst_structure_get_value(reply, "answer"))), ct);
        GStreamerPeer.SetDescription(_remote, "set-local-description", 3, answer, ct);
        return answer;
    }

    internal async Task<XboxIce[]> ExchangeAsync(IEnumerable<XboxIce> candidates, CancellationToken ct)
    {
        foreach (var item in LocalPlaybackMedia.RequireLoopback(candidates.ToArray()))
        {
            string candidate = item.Candidate;
            if (candidate.StartsWith("a=", StringComparison.Ordinal)) candidate = candidate[2..];
            if (candidate.StartsWith("candidate:", StringComparison.Ordinal) && item.SdpMLineIndex is >= 0 and < 32)
                Candidate(_remote, "add-ice-candidate", (uint)item.SdpMLineIndex, candidate);
        }
        return LocalPlaybackMedia.RequireLoopback(await GStreamerPeer.LocalIceAsync(_remote, ct));
    }

    public void Dispose()
    {
        gst_element_set_state(_pipeline, 1);
        lock (_actions)
        {
            if (_marker != 0) { gst_object_unref(_marker); _marker = 0; }
            if (_tone != 0) { gst_object_unref(_tone); _tone = 0; }
        }
        gst_object_unref(_remote);
        gst_object_unref(_pipeline);
        GC.KeepAlive(_channel);
        GC.KeepAlive(_ack);
        GC.KeepAlive(_input);
        if (_responseFolder != null)
        {
            using var log = new StreamWriter(new FileStream(Path.Combine(_responseFolder, "received.csv"), FileMode.CreateNew, FileAccess.Write));
            var audio = GStreamerPeer.ReadLocalCues();
            log.WriteLine("Action,ReceivedTicks,DecodedCueTicks");
            for (int i = 0; i < _actionCount; i++)
                log.WriteLine($"{i + 1},{_actions[i]},{(audio.Length == _actionCount ? audio[i] : 0)}");
        }
    }
}

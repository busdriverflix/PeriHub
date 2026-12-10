using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using PeriHub.Core.Devices.Earbuds;
using PeriHub.Core.Services;

namespace PeriHub.Core.Devices;

/// <summary>
/// EarFun Air Pro 4+ over Bluetooth. Connection state comes from BlueZ, everything else (battery per bud and case,
/// noise control, EQ, touch gestures, ...) from EarFun's GAIA protocol on an RFCOMM channel. One short session per request.
/// </summary>
public sealed partial class EarbudsDevice : IDevice
{
    public string Id => "earbuds";
    private const string NameMatch = "EarFun Air Pro 4";

    // key -> (set command, get command, UI value -> wire byte, wire byte -> UI value)
    private sealed record Setting(ushort Set, ushort Get, Func<int, byte> ToWire, Func<int, int> FromWire, int Max, bool Reboot = false);
    private static byte Id1(int v) => (byte)v;
    private static readonly Dictionary<string, Setting> Settings = new()
    {
        ["ambient"] = new(0x0314, 0x0315, Id1, v => v, 2),          // 0 off, 1 noise cancelling, 2 transparency
        ["anc"] = new(0x033A, 0x033B, Id1, v => v, 4),               // 2 strong, 3 balanced, 4 AI environment, 0 AI ear, 1 wind
        ["transparency"] = new(0x033C, 0x033D, Id1, v => v, 1),     // 0 default, 1 natural
        ["mic"] = new(0x0330, 0x0331, Id1, v => v, 2),               // 0 auto, 1 left, 2 right
        ["game"] = new(0x0312, 0x0313, Id1, v => v, 1),              // low latency
        ["inear"] = new(0x0349, 0x034A, v => (byte)(v == 1 ? 0 : 1), v => v == 0 ? 1 : 0, 1), // wire says "disabled"
        ["touch"] = new(0x0334, 0x0335, v => (byte)(v == 1 ? 0 : 1), v => v == 0 ? 1 : 0, 1),
        ["dual"] = new(0x0327, 0x0326, Id1, v => v, 1, Reboot: true),
        ["advaudio"] = new(0x034B, 0x034C, Id1, v => v, 1),          // 0 Fast Pair, 1 LE Audio
        ["codec"] = new(0x032E, 0x032F, Id1, v => v, 19),            // 0 stable, 1 aptX, 3 aptX Adaptive, 19 aptX Lossless, 8 LDAC
        ["voice"] = new(0x0338, 0x0339, v => (byte)(4 - v), v => Math.Max(0, 4 - v), 4), // 0 = off .. 4 = loudest
    };
    private static readonly int[] ValidCodecs = [0, 1, 3, 8, 19];
    private static readonly string[] GestureTypes = ["single", "double", "triple", "long"];
    private static readonly byte[] GestureTypeCode = [0x01, 0x02, 0x03, 0x11];
    private static readonly int[] ValidActions = [16, 2, 3, 5, 4, 1, 7, 6, 8, 9, 10, 11, 13];

    /// <summary>Band id, frequency (Hz, as the protocol wants it), Q for the Air Pro 4's 10-band equalizer.</summary>
    private static readonly (byte Id, ushort Freq, ushort Q)[] EqBands =
    [
        (0xA1, 0x005E, 0x0B33), (0xA2, 0x00BD, 0x0B33), (0xA3, 0x0177, 0x0B33), (0xA4, 0x02EE, 0x0B33), (0xA5, 0x05DC, 0x0B33),
        (0xA6, 0x0BB8, 0x0B33), (0xA7, 0x1770, 0x0B33), (0xA8, 0x2EE0, 0x0B33), (0xA9, 0x5DC0, 0x0B33), (0xAA, 0xBB80, 0x0B33),
    ];

    private readonly SemaphoreSlim _lock = new(1, 1); // one RFCOMM conversation at a time
    private string? _mac;
    private int _channel;

    public async Task<DeviceStatus> QueryAsync(CancellationToken ct)
    {
        var info = new Dictionary<string, string>();
        var disconnected = new DeviceStatus(Id, "EarFun Air Pro 4+", false, null, "Nicht verbunden", info);
        try
        {
            var mac = await FindConnectedAsync(ct);
            if (mac is null) { _mac = null; return disconnected; }
            _mac = mac;

            var (_, text) = await ProcessRunner.RunAsync("bluetoothctl", ["info", mac], ct: ct);
            int? battery = null;
            var m = BatteryRegex().Match(text);
            if (m.Success) battery = int.Parse(m.Groups[1].Value);
            info["address"] = mac;

            // exact values per bud and case from the earbuds themselves; BlueZ's single number is only the fallback
            try
            {
                var r = await ExchangeAsync([0x0306, 0x0307, 0x0317], ct);
                var left = Level(r, 0x0306); var right = Level(r, 0x0307); var cs = Level(r, 0x0317);
                if (left is not null) info["left"] = left.ToString()!;
                if (right is not null) info["right"] = right.ToString()!;
                if (cs is not null) info["case"] = cs.ToString()!;
                var buds = new[] { left, right }.Where(v => v is > 0).Select(v => v!.Value).ToArray();
                if (buds.Length > 0) battery = buds.Min();
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { Console.Error.WriteLine($"Earbuds GAIA battery: {ex.Message}"); }

            var codec = await ReadCodecAsync(mac, ct);
            if (codec is not null) info["codec"] = codec;
            return new DeviceStatus(Id, "EarFun Air Pro 4+", true, battery, "Verbunden", info);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Console.Error.WriteLine($"Earbuds query failed: {ex.Message}");
            return disconnected;
        }
    }

    /// <summary>Full live state for the GUI. Values the earbuds did not answer are simply missing.</summary>
    public async Task<Dictionary<string, object?>> ReadStateAsync(CancellationToken ct)
    {
        var cmds = new List<ushort> { 0x0309, 0x030B };
        cmds.AddRange(Settings.Values.Select(s => s.Get));
        var r = await ExchangeAsync(cmds, ct);
        var state = new Dictionary<string, object?>();
        foreach (var (key, s) in Settings)
            if (r.TryGetValue(s.Get, out var p) && p.Length >= 2) state[key] = s.FromWire(p[1]);
        if (r.TryGetValue(0x0309, out var fw)) state["firmware"] = Encoding.UTF8.GetString(fw).Trim('\0');
        // 030B: one leading byte, then 8 x u16 (last byte = action): single L/R, double L/R, triple L/R, long L/R
        if (r.TryGetValue(0x030B, out var t) && t.Length >= 17)
            for (int i = 0; i < 8; i++) state[$"gesture.{GestureTypes[i / 2]}.{(i % 2 == 0 ? "left" : "right")}"] = (int)t[1 + i * 2 + 1];
        return state;
    }

    public async Task SetAsync(string key, int value, CancellationToken ct)
    {
        if (key.StartsWith("gesture.", StringComparison.Ordinal)) { await SetGestureAsync(key, value, ct); return; }
        if (key == "find")
        {
            if (value is < 0 or > 3) throw new ArgumentException("find: 0..3");
            await ExchangeAsync([], ct, [GaiaPacket.Encode(0x0332, [(byte)value])]);
            return;
        }
        if (!Settings.TryGetValue(key, out var s)) throw new ArgumentException($"unknown earbuds setting '{key}'");
        if (value < 0 || value > s.Max || (key == "codec" && !ValidCodecs.Contains(value))) throw new ArgumentException($"{key}: value {value} not allowed");
        var packets = new List<byte[]> { GaiaPacket.Encode(s.Set, [s.ToWire(value)]) };
        if (s.Reboot) packets.Add(GaiaPacket.Encode(0x0308)); // the earbuds restart to apply this one
        await ExchangeAsync([], ct, packets);
    }

    private async Task SetGestureAsync(string key, int action, CancellationToken ct)
    {
        var parts = key.Split('.');
        var type = parts.Length == 3 ? Array.IndexOf(GestureTypes, parts[1]) : -1;
        if (type < 0 || parts[2] is not ("left" or "right")) throw new ArgumentException($"bad gesture '{key}'");
        if (!ValidActions.Contains(action)) throw new ArgumentException($"gesture action {action} not allowed");
        byte[] payload = parts[2] == "left"
            ? [GestureTypeCode[type], (byte)action, 0, 0]
            : [0, 0, GestureTypeCode[type], (byte)action];
        await ExchangeAsync([], ct, [GaiaPacket.Encode(0x030A, payload)]);
    }

    /// <summary>Sets all 10 bands. Slider unit -10..10, which the earbuds' app maps to about +-6 dB.</summary>
    public async Task SetEqualizerAsync(double[] values, CancellationToken ct)
    {
        if (values.Length != EqBands.Length || values.Any(v => v is < -10 or > 10 || double.IsNaN(v))) throw new ArgumentException("10 values between -10 and 10 expected");
        await ExchangeAsync([], ct, EncodeEqualizer(values));
    }

    internal static List<byte[]> EncodeEqualizer(double[] values)
    {
        var list = new List<byte[]>();
        for (int i = 0; i < EqBands.Length; i++)
        {
            var (id, freq, q) = EqBands[i];
            var gain = (ushort)(short)Math.Round(values[i] * 36); // 60 * 0.6 as in the vendor app
            list.Add(GaiaPacket.Encode(0x0E01,
                [id, 0xFF, 0x98, (byte)(freq >> 8), (byte)freq, (byte)(gain >> 8), (byte)gain, (byte)(q >> 8), (byte)q],
                GaiaPacket.VendorV3));
        }
        return list;
    }

    // ---------- transport ----------

    private static int? Level(Dictionary<ushort, byte[]> r, ushort cmd) =>
        r.TryGetValue(cmd, out var p) && p.Length >= 2 && p[1] is > 0 and <= 100 ? p[1] : null;

    /// <summary>Opens a session, sends the requests (and any raw packets), and collects answers until the link goes quiet.</summary>
    private async Task<Dictionary<ushort, byte[]>> ExchangeAsync(IEnumerable<ushort> requests, CancellationToken ct, IEnumerable<byte[]>? raw = null)
    {
        var mac = _mac ?? throw new InvalidOperationException("Ohrhörer nicht verbunden");
        var packets = requests.Select(c => GaiaPacket.Encode(c)).Concat(raw ?? []).ToList();
        var expectAnswers = packets.Count;
        await _lock.WaitAsync(ct);
        try
        {
            return await Task.Run(() =>
            {
                using var sock = OpenSession(mac);
                foreach (var p in packets) sock.Send(p);
                var answers = new Dictionary<ushort, byte[]>();
                var buffer = new List<byte>();
                var deadline = Stopwatch.StartNew();
                var got = 0;
                while (deadline.ElapsedMilliseconds < 4000 && got < expectAnswers)
                {
                    ct.ThrowIfCancellationRequested();
                    var chunk = sock.Receive(600);
                    if (chunk is null) break;        // link closed
                    if (chunk.Length == 0) { if (got > 0) break; continue; } // quiet after answers: done
                    buffer.AddRange(chunk);
                    foreach (var (cmd, payload) in GaiaPacket.Decode(buffer)) { answers[cmd] = payload; got++; }
                }
                return answers;
            }, ct);
        }
        finally { _lock.Release(); }
    }

    private RfcommSocket OpenSession(string mac)
    {
        foreach (var ch in Candidates(mac))
        {
            try { var s = RfcommSocket.Connect(mac, ch); _channel = ch; return s; }
            catch (IOException ex) { Console.Error.WriteLine($"Earbuds: {ex.Message}"); }
        }
        throw new IOException("Keine GAIA-Verbindung zu den Ohrhörern möglich (vielleicht hält die Handy-App sie belegt)");
    }

    private IEnumerable<int> Candidates(string mac)
    {
        var seen = new HashSet<int>();
        if (_channel > 0 && seen.Add(_channel)) yield return _channel;
        foreach (var c in new[] { 11, 12 }) if (seen.Add(c)) yield return c; // what the Air Pro 4 advertises for "GAIA"
    }

    private static async Task<string?> FindConnectedAsync(CancellationToken ct)
    {
        var (_, list) = await ProcessRunner.RunAsync("bluetoothctl", ["devices", "Connected"], ct: ct);
        var line = list.Split('\n').FirstOrDefault(l => l.Contains(NameMatch, StringComparison.OrdinalIgnoreCase));
        var mac = line?.Split(' ', StringSplitOptions.RemoveEmptyEntries).ElementAtOrDefault(1);
        return mac is not null && MacRegex().IsMatch(mac) ? mac : null; // never pass odd text on to other commands
    }

    private static async Task<string?> ReadCodecAsync(string mac, CancellationToken ct)
    {
        try
        {
            var (_, cards) = await ProcessRunner.RunAsync("pactl", ["list", "cards"], ct: ct);
            var card = "bluez_card." + mac.Replace(':', '_');
            var idx = cards.IndexOf(card, StringComparison.OrdinalIgnoreCase);
            if (idx < 0) return null;
            var m = ActiveProfileRegex().Match(cards, idx);
            if (!m.Success) return null;
            var prof = m.Groups[1].Value;
            return prof.StartsWith("a2dp", StringComparison.Ordinal) ? "Musik (A2DP)" : prof.StartsWith("headset", StringComparison.Ordinal) ? "Telefonie (HFP, Mikrofon aktiv)" : prof;
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { return null; }
    }

    [GeneratedRegex(@"^[0-9A-Fa-f]{2}(:[0-9A-Fa-f]{2}){5}$")] private static partial Regex MacRegex();
    [GeneratedRegex(@"Battery Percentage:\s*0x[0-9a-fA-F]+\s*\((\d+)\)")] private static partial Regex BatteryRegex();
    [GeneratedRegex(@"(?:Active Profile|Aktives Profil):\s*(\S+)")] private static partial Regex ActiveProfileRegex();
}

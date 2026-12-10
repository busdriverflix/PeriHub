using System.Globalization;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace PeriHub.Gui;

public partial class MainWindow : Window
{
    /// <summary>One device tile in the list plus its detail pane.</summary>
    private sealed record Tile(string Id, string Title, string IconKey, Control Pane, Button UpdateButton, TextBlock UpdateResult)
    {
        public TextBlock Sub { get; init; } = new() { FontSize = 12, Opacity = 0.7 };
        public TextBlock Pct { get; init; } = new() { FontSize = 11, HorizontalAlignment = HorizontalAlignment.Center, IsVisible = false };
        public StackPanel Info { get; init; } = new();
    }

    private readonly CoreClient _core = new();
    private readonly DispatcherTimer _poll = new() { Interval = TimeSpan.FromSeconds(3) };
    private readonly Slider[] _bands;
    private readonly List<Tile> _tiles = [];
    private readonly Dictionary<string, DispatcherTimer> _debounce = new();
    private bool _loading;          // true while we set controls from code, so no command is sent back
    private bool _presetsFilled;
    private bool _settingsLoaded;
    private bool _mouseLoaded;
    private bool _kbLoaded;
    private DateTime _kbIgnoreUntil = DateTime.MaxValue;
    private DateTime _mouseIgnoreUntil = DateTime.MaxValue; // controls report 'changed' on their own while they are set up; those are not user input
    private readonly Dictionary<string, double[]> _presetBands = new();
    private bool _compact;
    private double _expandedWidth = 940;

    // volume is sent immediately while dragging, but strictly one request at a time (latest value wins)
    private bool _volBusy;
    private int _volPending = -1;

    public MainWindow()
    {
        InitializeComponent();
        _bands = [Band0, Band1, Band2, Band3, Band4];
        BuildEarbudsControls();

        _tiles.Add(new("headset", "Logitech PRO X 2", "IconHeadset", HeadsetPane, HeadsetUpdateButton, HeadsetUpdateResult));
        _tiles.Add(new("dualsense", "DualSense", "IconGamepad", PadPane, PadUpdateButton, PadUpdateResult));
        _tiles.Add(new("keyboard", "ROCCAT Vulcan II", "IconKeyboard", KeyboardPane, KeyboardUpdateButton, KeyboardUpdateResult));
        _tiles.Add(new("mouse", "Aerox 5 Wireless", "IconMouse", MousePane, MouseUpdateButton, MouseUpdateResult));
        _tiles.Add(new("earbuds", "EarFun Air Pro 4+", "IconEarbuds", BudsPane, BudsUpdateButton, BudsUpdateResult));
        foreach (var t in _tiles) BuildTile(t);
        DeviceList.SelectionChanged += (_, _) => ShowSelectedPane();
        DeviceList.SelectedIndex = int.TryParse(Environment.GetEnvironmentVariable("PERIHUB_START_TILE"), out var startTile) && startTile < _tiles.Count ? startTile : 0;
        SidetoneLabel.Text = "?"; // the headset cannot report its current sidetone

        foreach (var (label, minutes) in new[] { ("Nie", 0), ("5 Minuten", 5), ("15 Minuten", 15), ("30 Minuten", 30), ("60 Minuten", 60), ("90 Minuten", 90) })
            InactiveBox.Items.Add(new ComboBoxItem { Content = label, Tag = minutes });

        VolumeSlider.ValueChanged += (_, _) =>
        {
            VolumeLabel.Text = $"{(int)VolumeSlider.Value} %";
            if (!_loading) PushVolume((int)VolumeSlider.Value);
        };
        SidetoneSlider.ValueChanged += (_, _) => { SidetoneLabel.Text = ((int)SidetoneSlider.Value).ToString(); Debounced("side", () => Send("headset.sidetone", ("level", ((int)SidetoneSlider.Value).ToString()))); };
        foreach (var b in _bands) b.ValueChanged += (_, _) => Debounced("eq", SendEqualizer);
        PresetBox.SelectionChanged += (_, _) =>
        {
            if (_loading || PresetBox.SelectedItem is not string name || !_presetBands.TryGetValue(name, out var values)) return;
            _loading = true;
            for (int i = 0; i < _bands.Length && i < values.Length; i++) _bands[i].Value = values[i];
            _loading = false;
            SendEqualizer();
        };
        InactiveBox.SelectionChanged += (_, _) =>
        {
            if (_loading || InactiveBox.SelectedItem is not ComboBoxItem { Tag: int m }) return;
            Send("headset.inactive", ("minutes", m.ToString()));
        };

        UpdateAllButton.Click += async (_, _) => await RunUpdateCheck(UpdateAllButton, UpdateAllResult, null);
        foreach (var t in _tiles)
        {
            var tile = t;
            tile.UpdateButton.Click += async (_, _) => await RunUpdateCheck(tile.UpdateButton, tile.UpdateResult, tile.Id);
        }
        foreach (var (label, mode) in new[] { ("Eigene Farben", "static"), ("Regenbogen", "rainbow"), ("Aus", "off") })
            MouseModeBox.Items.Add(new ComboBoxItem { Content = label, Tag = mode });
        MouseModeBox.SelectedIndex = 0;
        MouseModeBox.SelectionChanged += (_, _) => { UpdateMouseColorsEnabled(); Debounced("mouse", SendMouseLights, 400); };
        foreach (var cp in new[] { TopColor, MiddleColor, BottomColor }) cp.ColorChanged += (_, _) => Debounced("mouse", SendMouseLights, 700);
        foreach (var (label, mode) in new[] { ("Eine Farbe", "static"), ("Regenbogen-Welle", "rainbow"), ("Aus", "off"), ("Standard", "default") })
            KeyboardModeBox.Items.Add(new ComboBoxItem { Content = label, Tag = mode });
        KeyboardModeBox.SelectedIndex = 0;
        KeyboardModeBox.SelectionChanged += (_, _) => { UpdateKeyboardColorEnabled(); Debounced("kb", SendKeyboardLights, 400); };
        KeyboardColor.ColorChanged += (_, _) => Debounced("kb", SendKeyboardLights, 700);
        ResetEqButton.Click += (_, _) =>
        {
            _loading = true; // set the controls without sending one command per slider
            foreach (var b in _bands) b.Value = 0;
            PresetBox.SelectedItem = _presetBands.FirstOrDefault(p => p.Value.All(v => v == 0)).Key; // "flat" if the headset has it
            _loading = false;
            SendEqualizer(); // saved by the core like any other EQ change
        };
        PadSonyLink.Click += (_, _) => OpenUrl("https://www.playstation.com/en-us/support/hardware/accessories/");
        CollapseButton.Click += (_, _) => SetCompact(!_compact);
        SurroundToggle.IsCheckedChanged += async (_, _) =>
        {
            if (_loading) return;
            var want = SurroundToggle.IsChecked == true;
            SurroundToggle.IsEnabled = false;
            try { await _core.CallAsync("surround.set", new() { ["enabled"] = want.ToString().ToLowerInvariant() }); }
            catch (Exception ex)
            {
                ConnectionBanner.Text = $"Surround: {ex.Message}"; ConnectionBanner.IsVisible = true;
                _loading = true; SurroundToggle.IsChecked = !want; _loading = false; // show what is really the case
            }
            SurroundToggle.IsEnabled = true;
        };

        _poll.Tick += async (_, _) => await RefreshAsync();
        _poll.Start();
        Opened += async (_, _) => await RefreshAsync();
    }

    // ---------- tiles ----------

    private void BuildTile(Tile t)
    {
        var icon = new Avalonia.Controls.Shapes.Path
        {
            Data = (Geometry)this.FindResource(t.IconKey)!,
            Stroke = new SolidColorBrush(Color.Parse("#6FA8DC")), StrokeThickness = 1.8,
            StrokeLineCap = PenLineCap.Round, StrokeJoin = PenLineJoin.Round,
            Stretch = Stretch.Uniform, Width = 30, Height = 30,
        };
        t.Info.Margin = new Thickness(12, 0, 0, 0);
        t.Info.VerticalAlignment = VerticalAlignment.Center;
        t.Info.Children.Add(new TextBlock { Text = t.Title, FontWeight = FontWeight.SemiBold });
        t.Info.Children.Add(t.Sub);
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Children = { icon, t.Info } };
        DeviceList.Items.Add(new ListBoxItem
        {
            Padding = new Thickness(10),
            Margin = new Thickness(0, 0, 0, 6),
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Content = new StackPanel { Children = { row, t.Pct } },
        });
        t.Sub.Text = "…";
    }

    private void ShowSelectedPane()
    {
        var sel = DeviceList.SelectedIndex;
        for (int i = 0; i < _tiles.Count; i++) _tiles[i].Pane.IsVisible = i == sel;
    }

    private void SetCompact(bool compact)
    {
        _compact = compact;
        if (compact) _expandedWidth = Width;
        DetailArea.IsVisible = !compact;
        LeftPanel.Width = compact ? 84 : 260;
        UpdateAllButton.Content = compact ? "⟳" : "Nach Updates suchen";
        UpdateAllResult.IsVisible = !compact;
        foreach (var t in _tiles) { t.Info.IsVisible = !compact; t.Pct.IsVisible = compact; }
        CollapseButton.Content = compact ? "›" : "‹";
        MinWidth = compact ? 0 : 130;
        Width = compact ? 84 + 12 + 28 + 12 + 24 : _expandedWidth;
    }

    // ---------- commands ----------

    private async Task RunUpdateCheck(Button button, TextBlock result, string? device)
    {
        button.IsEnabled = false; result.Text = "Suche …";
        try
        {
            var data = (await _core.CallAsync("updates.check", device is null ? null : new() { ["device"] = device })).GetProperty("data");
            if (device == "dualsense" && data.TryGetProperty("controller", out var fw)) result.Text = DescribeControllerFirmware(fw);
            else if (device == "dualsense") result.Text = "Controller nicht verbunden, Firmware nicht prüfbar.";
            else if (data.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String) result.Text = $"Fehler: {e.GetString()}";
            else if (device is not null && data.TryGetProperty("supported", out var s) && !s.GetBoolean()) result.Text = "fwupd kennt dieses Gerät nicht, automatische Prüfung nicht möglich.";
            else if (data.GetProperty("updates").GetInt32() is var n && n == 0) result.Text = "Kein Update gefunden.";
            else result.Text = $"{n} Update(s): {string.Join(", ", data.GetProperty("devices").EnumerateArray().Select(x => x.GetString()))}";
        }
        catch (Exception ex) { result.Text = $"Fehler: {ex.Message}"; }
        button.IsEnabled = true;
    }

    /// <summary>Plain-language summary of the Sony version comparison.</summary>
    private static string DescribeControllerFirmware(JsonElement fw)
    {
        var installed = fw.GetProperty("installed").GetString();
        var latest = fw.TryGetProperty("latest", out var l) && l.ValueKind == JsonValueKind.String ? l.GetString() : null;
        return fw.GetProperty("status").GetString() switch
        {
            "current" => $"Aktuell: Firmware {installed} ist laut Sony die neueste.",
            "newer" => $"Neue Firmware verfügbar: {latest} (installiert: {installed}). Installieren geht nur mit Sonys PlayStation-Accessories-App (Windows) oder an der PS5.",
            "ahead" => $"Installiert: {installed}, Sonys Liste kennt nur {latest}. Die Version ist neuer als die Liste.",
            _ => fw.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String ? $"Nicht prüfbar: {e.GetString()}" : "Nicht prüfbar.",
        };
    }

    private static void OpenUrl(string url)
    {
        var psi = new System.Diagnostics.ProcessStartInfo("xdg-open") { UseShellExecute = false };
        psi.ArgumentList.Add(url);
        try { System.Diagnostics.Process.Start(psi); } catch { /* no browser available: nothing sensible to do */ }
    }

    private async void PushVolume(int percent)
    {
        if (_volBusy) { _volPending = percent; return; }
        _volBusy = true;
        try
        {
            while (percent >= 0)
            {
                _volPending = -1;
                await _core.CallAsync("audio.volume", new() { ["percent"] = percent.ToString() });
                percent = _volPending;
            }
        }
        catch (Exception ex) { ConnectionBanner.Text = $"Lautstärke: {ex.Message}"; ConnectionBanner.IsVisible = true; }
        finally { _volBusy = false; }
    }

    private void Debounced(string key, Action action, int ms = 350)
    {
        if (_loading) return;
        if (!_debounce.TryGetValue(key, out var t))
        {
            t = new DispatcherTimer();
            t.Tick += (_, _) => { t.Stop(); action(); };
            _debounce[key] = t;
        }
        t.Interval = TimeSpan.FromMilliseconds(ms);
        t.Stop(); t.Start();
    }

    private void UpdateMouseColorsEnabled() =>
        MouseColors.IsEnabled = MouseModeBox.SelectedItem is ComboBoxItem { Tag: "static" };

    private void UpdateKeyboardColorEnabled() =>
        KeyboardColors.IsEnabled = KeyboardModeBox.SelectedItem is ComboBoxItem { Tag: "static" };

    private void SendKeyboardLights()
    {
        if (!_kbLoaded || DateTime.UtcNow < _kbIgnoreUntil) return; // never push lighting just because the window opened
        if (KeyboardModeBox.SelectedItem is not ComboBoxItem { Tag: string mode }) return;
        Send("keyboard.lights", ("mode", mode), ("color", Hex(KeyboardColor.Color)));
    }

    private static string Hex(Color c) => $"{c.R:x2}{c.G:x2}{c.B:x2}";

    private void SendMouseLights()
    {
        if (!_mouseLoaded || DateTime.UtcNow < _mouseIgnoreUntil) return; // never push lighting just because the window opened
        if (MouseModeBox.SelectedItem is not ComboBoxItem { Tag: string mode }) return;
        Send("mouse.lights", ("mode", mode), ("top", Hex(TopColor.Color)), ("middle", Hex(MiddleColor.Color)), ("bottom", Hex(BottomColor.Color)));
    }

    private void SendEqualizer() =>
        Send("headset.eq", ("bands", string.Join(",", _bands.Select(b => Math.Round(b.Value).ToString(CultureInfo.InvariantCulture)))));

    private async void Send(string cmd, params (string, string)[] args)
    {
        try { await _core.CallAsync(cmd, args.ToDictionary(a => a.Item1, a => a.Item2)); }
        catch (Exception ex) { ConnectionBanner.Text = $"Befehl fehlgeschlagen: {ex.Message}"; ConnectionBanner.IsVisible = true; }
    }

    // ---------- saved settings ----------

    /// <summary>Shows what the core has saved (and re-applies on connect) so the controls start with the real values. Runs inside RefreshAsync, i.e. with _loading set.</summary>
    private async Task LoadSavedSettingsAsync()
    {
        try
        {
            var h = (await _core.CallAsync("settings.get")).GetProperty("data");
            if (h.TryGetProperty("eq", out var eq) && eq.ValueKind == JsonValueKind.Array)
            {
                var values = eq.EnumerateArray().Select(v => v.GetDouble()).ToArray();
                for (int i = 0; i < _bands.Length && i < values.Length; i++) _bands[i].Value = values[i];
                var match = _presetBands.FirstOrDefault(p => p.Value.SequenceEqual(values)).Key;
                PresetBox.SelectedItem = match; // null when it is a custom curve
            }
            if (h.TryGetProperty("sidetone", out var st) && st.ValueKind == JsonValueKind.Number)
            { SidetoneSlider.Value = st.GetInt32(); SidetoneLabel.Text = st.GetInt32().ToString(); }
            if (h.TryGetProperty("inactiveMinutes", out var im) && im.ValueKind == JsonValueKind.Number)
                InactiveBox.SelectedItem = InactiveBox.Items.OfType<ComboBoxItem>().FirstOrDefault(i => i.Tag is int m && m == im.GetInt32());
            _settingsLoaded = true;
        }
        catch (Exception ex) { ConnectionBanner.Text = $"Einstellungen laden: {ex.Message}"; ConnectionBanner.IsVisible = true; }
    }

    private async Task LoadSavedKeyboardAsync()
    {
        try
        {
            var k = (await _core.CallAsync("keyboard.get")).GetProperty("data");
            if (k.GetProperty("mode").ValueKind == JsonValueKind.String)
            {
                var mode = k.GetProperty("mode").GetString();
                KeyboardModeBox.SelectedItem = KeyboardModeBox.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string?)i.Tag == mode);
                if (k.GetProperty("color").GetString() is { Length: 6 } hex && Color.TryParse("#" + hex, out var col)) KeyboardColor.Color = col;
            }
            UpdateKeyboardColorEnabled();
            _kbIgnoreUntil = DateTime.UtcNow.AddSeconds(2); // late change events from the color picker land in this window
            if (_debounce.TryGetValue("kb", out var pending)) pending.Stop();
            _kbLoaded = true;
        }
        catch (Exception ex) { ConnectionBanner.Text = $"Tastatur-Einstellungen laden: {ex.Message}"; ConnectionBanner.IsVisible = true; }
    }

    private async Task LoadSavedMouseAsync()
    {
        try
        {
            var m = (await _core.CallAsync("mouse.get")).GetProperty("data");
            if (m.GetProperty("mode").ValueKind == JsonValueKind.String)
            {
                var mode = m.GetProperty("mode").GetString();
                MouseModeBox.SelectedItem = MouseModeBox.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string?)i.Tag == mode);
                foreach (var (cp, key) in new[] { (TopColor, "top"), (MiddleColor, "middle"), (BottomColor, "bottom") })
                    if (m.GetProperty(key).GetString() is { Length: 6 } hex && Color.TryParse("#" + hex, out var col)) cp.Color = col;
            }
            UpdateMouseColorsEnabled();
            _mouseIgnoreUntil = DateTime.UtcNow.AddSeconds(2); // late change events from the color pickers land in this window
            if (_debounce.TryGetValue("mouse", out var pending)) pending.Stop();
            _mouseLoaded = true;
        }
        catch (Exception ex) { ConnectionBanner.Text = $"Maus-Einstellungen laden: {ex.Message}"; ConnectionBanner.IsVisible = true; }
    }

    // ---------- polling ----------

    private async Task RefreshAsync()
    {
        JsonElement status;
        int? volume = null;
        bool? surroundRunning = null;
        try
        {
            status = (await _core.CallAsync("status")).GetProperty("data");
            var vol = (await _core.CallAsync("audio.get")).GetProperty("data").GetProperty("volume");
            if (vol.ValueKind == JsonValueKind.Number) volume = vol.GetInt32();
            surroundRunning = (await _core.CallAsync("surround.get")).GetProperty("data").GetProperty("running").GetBoolean();
        }
        catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException)
        {
            ConnectionBanner.Text = "Der PeriHub-Core läuft nicht. Starte ihn, dann verbindet sich dieses Fenster automatisch.";
            ConnectionBanner.IsVisible = true;
            return;
        }
        catch (Exception ex) { ConnectionBanner.Text = ex.Message; ConnectionBanner.IsVisible = true; return; }

        ConnectionBanner.IsVisible = false;
        _loading = true; // everything below only sets controls from state; must not send commands back
        try
        {
            foreach (var d in status.GetProperty("devices").EnumerateArray())
            {
                var id = d.GetProperty("id").GetString();
                var tile = _tiles.First(t => t.Id == id);
                var connected = d.GetProperty("connected").GetBoolean();
                var battery = d.GetProperty("battery").ValueKind == JsonValueKind.Number ? d.GetProperty("battery").GetInt32() : (int?)null;
                var stateText = d.GetProperty("batteryState").GetString();
                var text = connected ? (battery is { } b ? $"{stateText} · {b} %" : stateText) : stateText;
                tile.Sub.Text = text;
                tile.Pct.Text = connected && battery is { } p ? $"{p} %" : "–";

                switch (id)
                {
                    case "headset":
                        HeadsetStatus.Text = text; HeadsetBattery.Value = battery ?? 0;
                        if (!_presetsFilled && d.GetProperty("info").TryGetProperty("presets", out var presets))
                        {
                            foreach (var name in presets.GetString()!.Split(',')) PresetBox.Items.Add(name);
                            if (d.GetProperty("info").TryGetProperty("presetBands", out var pb))
                                foreach (var entry in pb.GetString()!.Split('|'))
                                {
                                    var parts = entry.Split(':');
                                    _presetBands[parts[0]] = parts[1].Split(',').Select(v => double.Parse(v, CultureInfo.InvariantCulture)).ToArray();
                                }
                            _presetsFilled = true;
                        }
                        break;
                    case "keyboard":
                        KeyboardStatus.Text = stateText;
                        break;
                    case "mouse":
                        MouseStatus.Text = text; MouseBattery.Value = battery ?? 0;
                        break;
                    case "earbuds":
                    {
                        BudsStatus.Text = text;
                        var binfo = d.GetProperty("info");
                        foreach (var (bar, key) in new[] { (BudsLeft, "left"), (BudsRight, "right"), (BudsCase, "case") })
                            bar.Value = binfo.TryGetProperty(key, out var lv) && int.TryParse(lv.GetString(), out var pct) ? pct : 0;
                        BudsInfo.Text = connected ? (binfo.TryGetProperty("codec", out var codec) ? $"Audio-Modus: {codec.GetString()}" : "") + _budsFirmware : "";
                        BudsControls.IsEnabled = connected;
                        if (!connected) _budsLoaded = false;
                        else if (!_budsLoaded && !_budsLoadBusy) _ = LoadEarbudsAsync();
                        break;
                    }
                    case "dualsense":
                        PadStatus.Text = text; PadBattery.Value = battery ?? 0;
                        var info = d.GetProperty("info");
                        PadInfo.Text = !connected ? "" : info.TryGetProperty("updateVersion", out var uv)
                            ? $"Verbindung: {info.GetProperty("connection").GetString()}   ·   Firmware: {uv.GetString()} (Build {info.GetProperty("build").GetString()})"
                            : $"Verbindung: {info.GetProperty("connection").GetString()}   ·   Firmware: {info.GetProperty("firmware").GetString()}";
                        break;
                }
            }
            if (!_settingsLoaded && _presetsFilled) await LoadSavedSettingsAsync();
            if (!_mouseLoaded) await LoadSavedMouseAsync();
            if (!_kbLoaded) await LoadSavedKeyboardAsync();
            if (surroundRunning is { } sr && SurroundToggle.IsEnabled) SurroundToggle.IsChecked = sr;
            if (volume is { } v && !_volBusy && !VolumeSlider.IsPointerOver)
            {
                VolumeSlider.Value = v; VolumeLabel.Text = $"{v} %";
            }
        }
        finally { _loading = false; }
    }
}

using System.Globalization;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;

namespace PeriHub.Gui;

/// <summary>Detail pane of the EarFun Air Pro 4+: noise control, equalizer, touch gestures, audio and connection options.</summary>
public partial class MainWindow
{
    private bool _budsLoading;        // true while controls are filled from the earbuds' answers: nothing is sent back
    private bool _budsLoaded;         // state read for the current connection
    private bool _budsLoadBusy;
    private readonly Dictionary<string, Action<int>> _budsApply = new();
    private readonly Slider[] _budsBands = new Slider[10];
    private ComboBox _budsPreset = null!;
    private readonly Dictionary<string, double[]> _budsPresets = new()
    {
        ["Standard"] = [0, 0, 0, 0, 0, 0, 0, 0, 0, 0],
        ["Natürlich"] = [0, 0, 1, 2, 2, -1, -1, -1, -2, 1],
        ["Bass-Boost"] = [8, 6, 4, 2, 0, 0, 0, 0, 0, 0],
        ["Höhen-Boost"] = [0, 0, 0, 0, 0, 0, 2, 2, 3, 4],
        ["Weich"] = [-5, -4, -2, 0, 2, 3, 0, -2, -3, -5],
        ["Dynamisch"] = [6, 6, 4, 2, 2, 3, 4, 5, 6, 7],
        ["Klar"] = [3, 2, 2, 2, 3, 5, 3, 3, 4, 5],
        ["Entspannt"] = [2, 1, 0, 0, 0, -1, -2, -3, -4, -5],
        ["Stimme"] = [-3, -2, 0, 2, 3, 5, 3, 2, 0, -1],
    };
    private static readonly string[] BandNames = ["31", "63", "125", "250", "500", "1k", "2k", "4k", "8k", "16k"];

    private static readonly (string, int)[] GestureActions =
    [
        ("Keine", 16), ("Lauter", 2), ("Leiser", 3), ("Nächster Titel", 5), ("Voriger Titel", 4), ("Wiedergabe / Pause", 1),
        ("Spielmodus", 7), ("Sprachassistent", 6), ("Geräuschkontrolle (alle Modi)", 8), ("Geräuschkontrolle (Normal / Wind)", 9),
        ("Geräuschkontrolle (Normal / Umgebung)", 10), ("Geräuschkontrolle (Wind / Umgebung)", 11), ("Wahlwiederholung", 13),
    ];

    private void BuildEarbudsControls()
    {
        var c = BudsControls;
        c.Children.Add(Header("Geräuschkontrolle"));
        c.Children.Add(Row("Modus", MakeCombo("ambient", [("Aus", 0), ("Geräuschunterdrückung", 1), ("Transparenz", 2)])));
        c.Children.Add(Row("Unterdrückung", MakeCombo("anc", [("Stark", 2), ("Ausgewogen", 3), ("KI, umgebungsadaptiv", 4), ("KI, ohradaptiv", 0), ("Windgeräusche", 1)])));
        c.Children.Add(Row("Transparenz", MakeCombo("transparency", [("Standard", 0), ("Natürlich", 1)])));

        c.Children.Add(Header("Equalizer"));
        _budsPreset = new ComboBox { Width = 220, PlaceholderText = "Preset wählen …" };
        foreach (var name in _budsPresets.Keys) _budsPreset.Items.Add(name);
        _budsPreset.SelectionChanged += (_, _) =>
        {
            if (_budsLoading || _budsPreset.SelectedItem is not string name) return;
            SetBudsBands(_budsPresets[name]);
            SendBudsEq();
        };
        var reset = new Button { Content = "Zurücksetzen" };
        reset.Click += (_, _) => { SetBudsBands(_budsPresets["Standard"]); _budsPreset.SelectedItem = "Standard"; SendBudsEq(); };
        c.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Children = { _budsPreset, reset } });
        var eq = new Grid { Height = 170, MaxWidth = 560, Width = 560, HorizontalAlignment = HorizontalAlignment.Left };
        for (int i = 0; i < 10; i++)
        {
            eq.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
            var s = new Slider { Orientation = Orientation.Vertical, Minimum = -10, Maximum = 10, Height = 130, HorizontalAlignment = HorizontalAlignment.Center };
            s.ValueChanged += (_, _) => { if (!_budsLoading) Debounced("budseq", SendBudsEq); };
            _budsBands[i] = s;
            var col = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, Children = { s, new TextBlock { Text = BandNames[i], FontSize = 11, HorizontalAlignment = HorizontalAlignment.Center } } };
            Grid.SetColumn(col, i);
            eq.Children.Add(col);
        }
        c.Children.Add(eq);
        c.Children.Add(Hint("Frequenzen in Hz. Die Regler gehen von −10 bis +10; das entspricht etwa ±6 dB. Die Ohrhörer können ihren EQ nicht zurückmelden, PeriHub merkt sich deshalb den zuletzt gesetzten."));

        c.Children.Add(Header("Touch-Steuerung"));
        c.Children.Add(Row("Touch aktiv", MakeToggle("touch")));
        var grid = new Grid { MaxWidth = 580, HorizontalAlignment = HorizontalAlignment.Left, Width = 580, RowSpacing = 6, ColumnSpacing = 10 };
        grid.ColumnDefinitions.Add(new ColumnDefinition(105, GridUnitType.Pixel));
        grid.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
        grid.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
        string[] gestureLabels = ["Einmal tippen", "Zweimal tippen", "Dreimal tippen", "Gedrückt halten"], gestureKeys = ["single", "double", "triple", "long"];
        grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        grid.Children.Add(PlaceAt(new TextBlock { Text = "Links", FontSize = 12, Opacity = 0.7 }, 0, 1));
        grid.Children.Add(PlaceAt(new TextBlock { Text = "Rechts", FontSize = 12, Opacity = 0.7 }, 0, 2));
        for (int g = 0; g < 4; g++)
        {
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            grid.Children.Add(PlaceAt(new TextBlock { Text = gestureLabels[g], VerticalAlignment = VerticalAlignment.Center }, g + 1, 0));
            foreach (var (side, col) in new[] { ("left", 1), ("right", 2) })
            {
                var combo = MakeCombo($"gesture.{gestureKeys[g]}.{side}", GestureActions);
                combo.HorizontalAlignment = HorizontalAlignment.Stretch;
                grid.Children.Add(PlaceAt(combo, g + 1, col));
            }
        }
        c.Children.Add(grid);

        c.Children.Add(Header("Audio und Verbindung"));
        c.Children.Add(Row("Spielmodus (geringe Latenz)", MakeToggle("game")));
        c.Children.Add(Row("Audio-Codec", MakeCombo("codec", [("Stabile Verbindung", 0), ("aptX", 1), ("aptX Adaptive", 3), ("aptX Adaptive Lossless", 19), ("LDAC", 8)])));
        c.Children.Add(Row("Erweiterter Audiomodus", MakeCombo("advaudio", [("Google Fast Pair", 0), ("LE Audio", 1)])));
        c.Children.Add(Row("Zwei Geräte gleichzeitig", MakeToggle("dual")));
        c.Children.Add(Hint("Die Option „Zwei Geräte gleichzeitig“ startet die Ohrhörer neu; sie verbinden sich danach von selbst wieder. Codec und Audiomodus können die Verbindung kurz unterbrechen."));
        c.Children.Add(Row("Mikrofon", MakeCombo("mic", [("Bestes Ohr automatisch", 0), ("Nur links", 1), ("Nur rechts", 2)])));
        c.Children.Add(Row("Trage-Erkennung", MakeToggle("inear")));
        var voice = new Slider { Minimum = 0, Maximum = 4, Width = 220, TickFrequency = 1, IsSnapToTickEnabled = true };
        voice.ValueChanged += (_, _) => { if (!_budsLoading) Debounced("budsvoice", () => Send("earbuds.set", ("key", "voice"), ("value", ((int)voice.Value).ToString()))); };
        _budsApply["voice"] = v => voice.Value = v;
        c.Children.Add(Row("Lautstärke der Ansagen", voice));

        c.Children.Add(Header("Ohrhörer finden"));
        var find = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        foreach (var (label, value) in new[] { ("Links piepen", 1), ("Rechts piepen", 2), ("Beide piepen", 3), ("Stopp", 0) })
        {
            var b = new Button { Content = label };
            var v = value;
            b.Click += (_, _) => Send("earbuds.set", ("key", "find"), ("value", v.ToString()));
            find.Children.Add(b);
        }
        c.Children.Add(find);
        c.Children.Add(Hint("Spielt einen lauten Ton ab. Nicht tragen, solange er läuft."));
    }

    private static TextBlock Header(string text) => new() { Text = text, FontWeight = Avalonia.Media.FontWeight.SemiBold, Margin = new Thickness(0, 12, 0, 0) };
    private static TextBlock Hint(string text) => new() { Text = text, FontSize = 11, Opacity = 0.6, TextWrapping = Avalonia.Media.TextWrapping.Wrap, MaxWidth = 640, HorizontalAlignment = HorizontalAlignment.Left };
    private static T PlaceAt<T>(T control, int row, int col) where T : Control { Grid.SetRow(control, row); Grid.SetColumn(control, col); return control; }

    private static Control Row(string label, Control control)
    {
        var grid = new Grid { MaxWidth = 640, HorizontalAlignment = HorizontalAlignment.Left, Width = 640 };
        grid.ColumnDefinitions.Add(new ColumnDefinition(260, GridUnitType.Pixel));
        grid.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
        grid.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center });
        Grid.SetColumn(control, 1);
        grid.Children.Add(control);
        return grid;
    }

    private ComboBox MakeCombo(string key, (string Label, int Value)[] items)
    {
        var combo = new ComboBox { Width = 260 };
        foreach (var (label, value) in items) combo.Items.Add(new ComboBoxItem { Content = label, Tag = value });
        combo.SelectionChanged += (_, _) =>
        {
            if (_budsLoading || combo.SelectedItem is not ComboBoxItem { Tag: int v }) return;
            Send("earbuds.set", ("key", key), ("value", v.ToString()));
        };
        _budsApply[key] = v => combo.SelectedItem = combo.Items.OfType<ComboBoxItem>().FirstOrDefault(i => i.Tag is int t && t == v);
        return combo;
    }

    private ToggleSwitch MakeToggle(string key)
    {
        var t = new ToggleSwitch { OnContent = "An", OffContent = "Aus" };
        t.IsCheckedChanged += (_, _) =>
        {
            if (_budsLoading) return;
            Send("earbuds.set", ("key", key), ("value", t.IsChecked == true ? "1" : "0"));
        };
        _budsApply[key] = v => t.IsChecked = v == 1;
        return t;
    }

    private void SetBudsBands(double[] values)
    {
        var was = _budsLoading;
        _budsLoading = true; // set all sliders without one command per slider
        for (int i = 0; i < _budsBands.Length; i++) _budsBands[i].Value = values[i];
        _budsLoading = was;
    }

    private void SendBudsEq()
    {
        if (_budsLoading) return;
        var values = _budsBands.Select(b => Math.Round(b.Value)).ToArray();
        var preset = _budsPresets.FirstOrDefault(p => p.Value.SequenceEqual(values)).Key;
        _budsLoading = true; _budsPreset.SelectedItem = preset; _budsLoading = false; // null for a custom curve
        var args = new List<(string, string)> { ("bands", string.Join(",", values.Select(v => v.ToString(CultureInfo.InvariantCulture)))) };
        if (preset is not null) args.Add(("preset", preset));
        Send("earbuds.eq", args.ToArray());
    }

    /// <summary>Reads the earbuds' real state once per connection and fills the controls (without sending anything back).</summary>
    private async Task LoadEarbudsAsync()
    {
        if (_budsLoadBusy) return;
        _budsLoadBusy = true;
        try
        {
            var data = (await _core.CallAsync("earbuds.get")).GetProperty("data");
            _budsLoading = true;
            try
            {
                foreach (var p in data.EnumerateObject())
                    if (_budsApply.TryGetValue(p.Name, out var apply) && p.Value.ValueKind == JsonValueKind.Number) apply(p.Value.GetInt32());
                if (data.TryGetProperty("eq", out var eq) && eq.ValueKind == JsonValueKind.Array)
                {
                    var values = eq.EnumerateArray().Select(v => v.GetDouble()).ToArray();
                    if (values.Length == 10) { for (int i = 0; i < 10; i++) _budsBands[i].Value = values[i]; }
                    _budsPreset.SelectedItem = _budsPresets.FirstOrDefault(p => p.Value.SequenceEqual(values)).Key;
                }
                var fw = data.TryGetProperty("firmware", out var f) && f.ValueKind == JsonValueKind.String ? $"   ·   Firmware: {f.GetString()}" : "";
                _budsFirmware = fw;
            }
            finally { _budsLoading = false; }
            _budsLoaded = true;
        }
        catch (Exception ex) { BudsInfo.Text = $"Einstellungen der Ohrhörer nicht lesbar: {ex.Message}"; }
        finally { _budsLoadBusy = false; }
    }

    private string _budsFirmware = "";
}

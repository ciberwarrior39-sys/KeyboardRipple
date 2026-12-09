// Keyboard Ripple — tray app for the MSI Cyborg 15 A13UCK 4-zone keyboard.
// Rainbow colour-cycle glow; each key press sends a coloured wave outward from that key's zone.
// Talks straight to the lighting controller (USB HID 1462:1601) with the reports captured
// from Mystic Light. Nothing is saved to the keyboard: the next Apply in MSI Center
// (or a reboot) restores your normal profile.
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using HidSharp;
using Microsoft.Win32;

static class Program
{
    [STAThread]
    static void Main()
    {
        using var single = new Mutex(true, "KeyboardRipple", out bool first);
        if (!first) return;   // already running (e.g. started with Windows), two copies would fight

        // Self-check: report bytes must match what Mystic Light sent in the capture.
        if (Convert.ToHexString(Lights.SetColor(255, 0, 0, 64)[..22]) != "020203580200000F000000FF000032FF000064FF0000"
            || Lights.Hue(0) != (255, 0, 0) || Lights.Hue(1 / 3.0) != (0, 255, 0) || Lights.Hue(2 / 3.0) != (0, 0, 255)
            || Lights.ZoneOf('Q') != 0 || Lights.ZoneOf(' ') != 1 || Lights.ZoneOf('L') != 2 || Lights.ZoneOf(0x6B) != 3)
            throw new Exception("self-check failed");

        var s = Settings.Load();
        var presses = new ConcurrentQueue<int>();   // zones pressed, filled by the keyboard hook
        new Thread(() => Animate(s, presses)) { IsBackground = true }.Start();

        var held = new HashSet<int>();   // ignore auto-repeat while a key is held down
        Lights.Hook = (n, w, l) =>
        {
            if (n >= 0)
            {
                int vk = Marshal.ReadInt32(l);
                if ((w == 0x100 || w == 0x104) && held.Add(vk) && s.Enabled) presses.Enqueue(Lights.ZoneOf(vk));
                else if (w == 0x101 || w == 0x105) held.Remove(vk);
            }
            return Lights.CallNextHookEx(IntPtr.Zero, n, w, l);
        };
        Lights.SetWindowsHookEx(13 /* WH_KEYBOARD_LL */, Lights.Hook, Lights.GetModuleHandle(null), 0);

        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        var toggle = new ToolStripMenuItem("Ripple on") { Checked = s.Enabled, CheckOnClick = true };
        toggle.CheckedChanged += (_, _) => { s.Enabled = toggle.Checked; s.Save(); };
        var autostart = new ToolStripMenuItem("Start with Windows") { Checked = Autostart.Get(), CheckOnClick = true };
        autostart.CheckedChanged += (_, _) => Autostart.Set(autostart.Checked);
        var menu = new ContextMenuStrip();
        menu.Items.Add(toggle);
        menu.Items.Add("Settings…", null, (_, _) => SettingsWindow.Show(s));
        menu.Items.Add(autostart);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => Application.Exit());

        var icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!) ?? SystemIcons.Application;   // the app.ico embedded in the exe
        using var tray = new NotifyIcon { Icon = icon, Text = "Keyboard Ripple", ContextMenuStrip = menu, Visible = true };
        tray.DoubleClick += (_, _) => SettingsWindow.Show(s);
        Application.Run();   // also the message loop the keyboard hook needs
        tray.Visible = false;
    }

    static void Animate(Settings s, ConcurrentQueue<int> presses)
    {
        HidStream? hid = null;
        int len = 0;
        var sources = new List<(double t, int zone, (byte R, byte G, byte B) rgb)>();
        var sent = new (byte, byte, byte)?[4];
        var clock = Stopwatch.StartNew();
        double hue = 0;
        while (true)
        {
            Thread.Sleep(30);
            double now = clock.Elapsed.TotalSeconds;
            while (presses.TryDequeue(out int z)) { sources.Add((now, z, Lights.Hue(hue))); hue = (hue + s.HueStep) % 1; }
            sources.RemoveAll(x => now - x.t > 3);
            if (!s.Enabled) { Array.Clear(sent); continue; }   // off: leave the keyboard alone

            try
            {
                if (hid == null)
                {
                    var dev = DeviceList.Local.GetHidDevices(0x1462, 0x1601).FirstOrDefault(d => d.GetMaxFeatureReportLength() >= 22)
                              ?? throw new IOException("MSI lighting controller (USB 1462:1601) not found.");
                    len = dev.GetMaxFeatureReportLength();
                    hid = dev.Open();
                    Array.Clear(sent);
                }

                for (int z = 0; z < 4; z++)
                {
                    var full = Lights.Hue((now / s.GlowCycle + z * s.GlowZoneShift) % 1);
                    (double R, double G, double B) glow = (full.R * s.GlowLevel, full.G * s.GlowLevel, full.B * s.GlowLevel);
                    double r = glow.R, g = glow.G, b = glow.B;   // each ripple pulls the zone toward its own colour
                    foreach (var src in sources)
                    {
                        int dist = Math.Abs(z - src.zone);
                        double dt = now - src.t - dist * s.ZoneDelay;   // wave reaches farther zones later
                        if (dt < 0) continue;
                        double e = Math.Exp(-dt / s.FadeTime) * Math.Pow(s.Spread, dist);
                        r += (src.rgb.R - glow.R) * e; g += (src.rgb.G - glow.G) * e; b += (src.rgb.B - glow.B) * e;
                    }
                    var c = ((byte)Math.Clamp(r, 0, 255), (byte)Math.Clamp(g, 0, 255), (byte)Math.Clamp(b, 0, 255));
                    if (sent[z] == c) continue;   // only write zones that changed
                    hid.SetFeature(Lights.SelectZone(z, len));
                    hid.SetFeature(Lights.SetColor(c.Item1, c.Item2, c.Item3, len));
                    sent[z] = c;
                }
            }
            catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException)
            {
                // e.g. after sleep/resume the handle goes stale: drop it and reopen next time round
                hid?.Dispose(); hid = null;
                Thread.Sleep(1000);
            }
        }
    }
}

class Settings
{
    public bool Enabled { get; set; } = true;
    public double GlowLevel { get; set; } = 0.15;     // resting glow brightness (0..1)
    public double GlowCycle { get; set; } = 20;       // seconds for the glow to go once round the rainbow
    public double GlowZoneShift { get; set; } = 0;    // hue offset between neighbouring zones (0 = one colour)
    public double HueStep { get; set; } = 0.08;       // colour-wheel step per key press
    public double ZoneDelay { get; set; } = 0.07;     // seconds for the wave to travel one zone
    public double FadeTime { get; set; } = 0.20;      // seconds for a zone to fade back (to ~37%)
    public double Spread { get; set; } = 0.05;        // strength kept per zone the wave travels

    static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "KeyboardRipple", "settings.json");

    public static Settings Load()
    {
        try { return JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath)) ?? new(); }
        catch (Exception ex) when (ex is IOException or JsonException) { return new(); }   // first run or unreadable: defaults
    }

    public void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
    }
}

static class SettingsWindow
{
    static Form? open;

    public static void Show(Settings s)
    {
        if (open != null) { open.Activate(); return; }
        var rows = new (string label, Func<double> get, Action<double> set, double min, double max, double step)[]
        {
            ("Glow brightness",                 () => s.GlowLevel,     v => s.GlowLevel = v,     0,    1,    0.01),
            ("Glow cycle (seconds per rainbow)", () => s.GlowCycle,     v => s.GlowCycle = v,     2,    120,  1),
            ("Glow zone shift (0 = one colour)", () => s.GlowZoneShift, v => s.GlowZoneShift = v, 0,    0.5,  0.01),
            ("Ripple colour step per key",      () => s.HueStep,       v => s.HueStep = v,       0,    0.5,  0.01),
            ("Wave delay (seconds per zone)",   () => s.ZoneDelay,     v => s.ZoneDelay = v,     0,    0.3,  0.01),
            ("Fade time (seconds)",             () => s.FadeTime,      v => s.FadeTime = v,      0.05, 2,    0.01),
            ("Spread (strength per zone)",      () => s.Spread,        v => s.Spread = v,        0,    1,    0.01),
        };

        var table = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, Padding = new Padding(10) };
        table.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 50));
        foreach (var r in rows)
        {
            int steps = (int)Math.Round((r.max - r.min) / r.step);
            var value = new Label { Text = r.get().ToString("0.00"), AutoSize = true, Anchor = AnchorStyles.Left };
            var bar = new TrackBar { Minimum = 0, Maximum = steps, TickStyle = TickStyle.None, Dock = DockStyle.Fill,
                                     Value = Math.Clamp((int)Math.Round((r.get() - r.min) / r.step), 0, steps) };
            bar.ValueChanged += (_, _) => { double v = r.min + bar.Value * r.step; r.set(v); value.Text = v.ToString("0.00"); };   // applies live
            table.Controls.Add(new Label { Text = r.label, AutoSize = true, Anchor = AnchorStyles.Left });
            table.Controls.Add(bar);
            table.Controls.Add(value);
        }

        open = new Form
        {
            Text = "Keyboard Ripple settings", Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!), ClientSize = new Size(620, rows.Length * 48 + 20),
            FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, StartPosition = FormStartPosition.CenterScreen,
        };
        open.Controls.Add(table);
        open.FormClosed += (_, _) => { s.Save(); open = null; };
        open.Show();
    }
}

static class Autostart
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public static bool Get() => Registry.CurrentUser.OpenSubKey(RunKey)?.GetValue("KeyboardRipple") != null;

    public static void Set(bool on)
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true)!;
        if (on) key.SetValue("KeyboardRipple", $"\"{Environment.ProcessPath}\"");
        else key.DeleteValue("KeyboardRipple", throwOnMissingValue: false);
    }
}

static class Lights
{
    public static byte[] SelectZone(int zone, int len)
    {
        var b = new byte[len];
        b[0] = 2; b[1] = 1; b[2] = (byte)(1 << zone);
        return b;
    }

    public static byte[] SetColor(byte r, byte g, byte bl, int len)
    {
        var b = new byte[len];
        new byte[] { 2, 2, 3, 0x58, 2, 0, 0, 0x0F, 0, 0 }.CopyTo(b, 0);   // header as captured (meaning of 58 02 / 0F unknown)
        int i = 10;
        foreach (byte pos in new byte[] { 0, 50, 100 })   // 3 gradient stops, same colour = steady
        { b[i++] = pos; b[i++] = r; b[i++] = g; b[i++] = bl; }
        return b;
    }

    // Fully saturated, full-brightness colour for a hue in 0..1 (red → yellow → green → cyan → blue → magenta).
    public static (byte R, byte G, byte B) Hue(double h)
    {
        double f(double n) { double k = (n + h * 6) % 6; return 255 * (1 - Math.Max(0, Math.Min(Math.Min(k, 4 - k), 1))); }
        return ((byte)f(5), (byte)f(3), (byte)f(1));
    }

    // Zone borders read from the Mystic Light layout screen.
    public static int ZoneOf(int vk)
    {
        if (vk is (>= 0x60 and <= 0x6F) or 0x90 or (>= 0x21 and <= 0x28) or 0x2C or 0x2D or 0x2E
                or 0x08 or 0x0D or 0xDC or 0xA1) return 3;                      // numpad, arrows, nav, Backspace, Enter, \, RShift
        if (vk is >= 0x70 and <= 0x7B) return Math.Min((vk - 0x70) / 4, 2);     // F1-4, F5-8, F9-12
        char c = (char)vk;
        if ("1234QWERASDFZXC".Contains(c) || vk is 0x1B or 0x09 or 0x14 or 0xA0 or 0xA2 or 0x5B or 0xA4 or 0xC0) return 0;
        if ("5678TYUIGHJVBNM".Contains(c) || vk == 0x20) return 1;
        return 2;   // rest of the main block: 9 0 - = O P [ ] K L ; ' , . / RAlt RCtrl
    }

    public delegate IntPtr HookProc(int n, IntPtr w, IntPtr l);
    public static HookProc? Hook;   // kept in a static so the GC doesn't collect it while Windows calls it
    [DllImport("user32.dll")] public static extern IntPtr SetWindowsHookEx(int id, HookProc fn, IntPtr mod, uint thread);
    [DllImport("user32.dll")] public static extern IntPtr CallNextHookEx(IntPtr h, int n, IntPtr w, IntPtr l);
    [DllImport("kernel32.dll")] public static extern IntPtr GetModuleHandle(string? name);
}

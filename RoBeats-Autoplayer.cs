using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

public static class RoBeatsPlayer
{
    public const int DefaultVariationMs = 6;
    private static readonly int[] DefaultKeys = { (int)Keys.D, (int)Keys.F, (int)Keys.J, (int)Keys.K };
    private static readonly string BindingPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "RoBeats-Autoplayer", "keys.txt");
    private const int RowsAbove = 130;
    private const int FrameHeight = RowsAbove + 4;
    private const int HitRow = RowsAbove;
    private static volatile bool exiting;

    [StructLayout(LayoutKind.Sequential)]
    private struct Point { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct ClientRect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Input { public uint Type; public InputData Data; }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputData
    {
        [FieldOffset(0)] public KeyboardInput Keyboard;
        [FieldOffset(0)] public MouseInput Mouse;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardInput
    {
        public ushort VirtualKey, ScanCode;
        public uint Flags, Time;
        public UIntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int X, Y;
        public uint Data, Flags, Time;
        public UIntPtr ExtraInfo;
    }

    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out int processId);
    [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr window, out ClientRect rect);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(IntPtr window, ref Point point);
    [DllImport("user32.dll")] private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr value);
    [DllImport("user32.dll")] private static extern uint MapVirtualKey(uint code, uint mode);
    [DllImport("winmm.dll")] private static extern uint timeBeginPeriod(uint period);
    [DllImport("winmm.dll")] private static extern uint timeEndPeriod(uint period);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, Input[] inputs, int size);

    private enum NoteAction { Tap, Hold, Release }

    private struct NoteEvent
    {
        public long Due;
        public NoteAction Action;
        public bool AlternateColor;
    }

    private sealed class ScrollTiming
    {
        public int VariationMs = DefaultVariationMs;
        public int ChordShiftMs { get; private set; }
        private readonly Random random = new Random();
        public double Speed;
        public int LookAhead, Offset;
        private long lastFrame = -1, chordTime;
        private int chordTop;

        private void Measure(int pixels, long milliseconds, double pitch)
        {
            if (milliseconds < 16 || pixels < pitch * 0.20) return;
            double sample = pixels / (double)milliseconds;
            if (sample < pitch * 0.002 || sample > pitch * 0.025) return;
            Speed = Speed == 0 ? sample : Speed * 0.84 + sample * 0.16;
        }

        public long Project(Lane lane, int top, long now, double pitch)
        {
            // One chord should contribute one speed sample and use one deadline.
            if (lastFrame == now && Math.Abs(chordTop - top) <= Math.Max(2, pitch * 0.03))
                return chordTime;
            Measure(top - lane.FirstTop, now - lane.FirstSeenAt, pitch);
            lastFrame = now;
            chordTop = top;
            long delay = Delay(top, pitch);
            chordTime = now + delay;
            // Favor small shifts. Leave at least 4 ms of scheduling room and
            // use the measured deadline directly while speed is unknown.
            int radius = Speed > 0 ? (int)Math.Min(VariationMs, Math.Max(0, delay - 4)) : 0;
            ChordShiftMs = random.Next(radius + 1) - random.Next(radius + 1);
            return chordTime;
        }

        public long Delay(int top, double pitch)
        {
            // Bars are 0.32 lanes tall. Estimate when the center reaches the line,
            // allowing one frame for screen capture and input processing.
            double speed = Speed > 0 ? Speed : pitch * 0.008;
            double distance = LookAhead + HitRow - top - pitch * 0.16 + Offset;
            return Math.Max(0, (long)Math.Round(distance / speed) - 16);
        }
    }

    private sealed class Lane
    {
        public int Key, X;
        public ScrollTiming Timing;
        public readonly Queue<NoteEvent> Pending = new Queue<NoteEvent>();
        public int FirstTop = -1, PreviousTop = -1;
        public long FirstSeenAt, LastBarDue = -1000;
        public bool TrackingHold, StripBelow;
        public double Hue;
        public double AlternateHue = -1;
        public bool AlternateColor;
        public bool WasWide, Down, Holding;
        public long ReleaseAt, BodySeenAt, FlashUntil;
    }

    private static Lane[] CreateLanes(int[] keys, Color[] colors)
    {
        var lanes = new Lane[4];
        for (int i = 0; i < lanes.Length; i++)
            lanes[i] = new Lane { Key = keys[i], Hue = colors[i].GetHue() };

        // Fever can exchange the two middle colors. Keys and queued events
        // always belong to the physical lane, even during a color transition.
        lanes[1].AlternateHue = lanes[2].Hue;
        lanes[2].AlternateHue = lanes[1].Hue;
        return lanes;
    }

    private static bool CanBind(int code)
    {
        Keys key = (Keys)code;
        if (key == Keys.Escape || key == Keys.F2 || (key >= Keys.F4 && key <= Keys.F9) ||
            key == Keys.OemOpenBrackets || key == Keys.OemCloseBrackets) return false;
        return code >= 8 && code <= 254 && Enum.IsDefined(typeof(Keys), key) &&
            key != Keys.LWin && key != Keys.RWin && key != Keys.Menu && key != Keys.ControlKey &&
            key != Keys.ShiftKey && key != Keys.Tab && key != Keys.CapsLock &&
            !(key >= Keys.LShiftKey && key <= Keys.RMenu) &&
            MapVirtualKey((uint)code, 4) != 0;
    }

    private static string KeyLabel(int code)
    {
        if (code >= (int)Keys.D0 && code <= (int)Keys.D9) return ((char)code).ToString();
        switch ((Keys)code)
        {
            case Keys.OemSemicolon: return ";";
            case Keys.Oemcomma: return ",";
            case Keys.OemPeriod: return ".";
            case Keys.OemQuestion: return "/";
            case Keys.OemQuotes: return "'";
            case Keys.OemMinus: return "-";
            case Keys.Oemplus: return "=";
            case Keys.OemPipe: return "\\";
            case Keys.Oemtilde: return "`";
            default: return ((Keys)code).ToString();
        }
    }

    private static void ValidateKeys(int[] keys)
    {
        if (keys.Length != 4) throw new ArgumentException("Choose four lane keys.");
        for (int i = 0; i < keys.Length; i++)
        {
            if (!CanBind(keys[i])) throw new ArgumentException("Unsupported or reserved key: " + KeyLabel(keys[i]));
            if (Array.IndexOf(keys, keys[i]) != i) throw new ArgumentException("Choose four different keys.");
        }
    }

    public static int[] LoadKeys()
    {
        try
        {
            if (File.Exists(BindingPath))
            {
                int[] keys = Array.ConvertAll(File.ReadAllLines(BindingPath), int.Parse);
                ValidateKeys(keys);
                return keys;
            }
        }
        catch (Exception error)
        {
            Console.Error.WriteLine("Using D F J K. Could not read saved keys: " + error.Message);
        }
        return (int[])DefaultKeys.Clone();
    }

    private static void SaveKeys(int[] keys)
    {
        ValidateKeys(keys);
        string directory = Path.GetDirectoryName(BindingPath);
        Directory.CreateDirectory(directory);
        string temp = Path.Combine(directory, Path.GetRandomFileName());
        try
        {
            File.WriteAllLines(temp, Array.ConvertAll(keys, key => key.ToString()));
            if (File.Exists(BindingPath)) File.Replace(temp, BindingPath, null);
            else File.Move(temp, BindingPath);
        }
        finally { File.Delete(temp); }
    }

    private sealed class BindingDialog : Form
    {
        public readonly int[] Bindings;
        private readonly Button[] lanes = new Button[4];
        private readonly Label hint;
        private int listening = -1;

        public BindingDialog(int[] keys, Color[] colors)
        {
            Bindings = (int[])keys.Clone();
            Text = "RoBeats Autoplayer";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            StartPosition = FormStartPosition.CenterScreen;
            MinimizeBox = MaximizeBox = false;
            TopMost = true;
            AutoScaleMode = AutoScaleMode.Dpi;
            AutoScaleDimensions = new SizeF(96, 96);
            ClientSize = new Size(468, 254);
            BackColor = Color.FromArgb(16, 22, 35);
            ForeColor = Color.White;
            Font = new Font("Segoe UI", 10);
            Controls.Add(new Label { Text = "Lane keys", AutoSize = true, Left = 19, Top = 14,
                Font = new Font("Segoe UI", 16, FontStyle.Bold) });
            Controls.Add(new Label { Text = "Match your RoBeats keys from left to right.", AutoSize = true,
                Left = 21, Top = 51, ForeColor = Color.LightSteelBlue });
            for (int i = 0; i < 4; i++)
            {
                int index = i;
                int x = 24 + 107 * i;
                Controls.Add(new Panel { BackColor = colors[i], Bounds = new Rectangle(x, 85, 99, 4) });
                lanes[i] = AddButton("", x, 89, 99, 52);
                lanes[i].AccessibleName = "Lane " + (i + 1);
                lanes[i].Click += delegate { SelectLane(index); };
            }
            hint = new Label { Left = 21, Top = 151, Size = new Size(432, 44), ForeColor = Color.LightSteelBlue };
            Controls.Add(hint);
            Button reset = AddButton("Reset to DFJK", 24, 199, 126, 34);
            reset.Click += delegate { DefaultKeys.CopyTo(Bindings, 0); SelectLane(-1); };
            Button cancel = AddButton("Cancel", 258, 199, 86, 34);
            cancel.DialogResult = DialogResult.Cancel;
            CancelButton = cancel;
            Button save = AddButton("Save", 354, 199, 90, 34);
            save.BackColor = Color.FromArgb(42, 94, 184);
            save.Click += delegate
            {
                try { SaveKeys(Bindings); DialogResult = DialogResult.OK; }
                catch (Exception error) { hint.Text = "Save failed. " + error.Message; }
            };
            SelectLane(-1);
        }

        private Button AddButton(string text, int x, int y, int width, int height)
        {
            var button = new Button { Text = text, Bounds = new Rectangle(x, y, width, height),
                FlatStyle = FlatStyle.Flat, BackColor = Color.FromArgb(36, 47, 68) };
            button.FlatAppearance.BorderSize = 0;
            Controls.Add(button);
            return button;
        }

        private void SelectLane(int index)
        {
            listening = index;
            for (int i = 0; i < 4; i++)
                lanes[i].Text = i == index ? "Press key" : KeyLabel(Bindings[i]);
            hint.Text = index < 0 ? "Select a lane, then press a key. Reusing a key swaps lanes." :
                "Press a key for lane " + (index + 1) + " or Esc to stop listening.";
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (listening < 0) return base.ProcessCmdKey(ref msg, keyData);
            if (keyData == Keys.Escape) { SelectLane(-1); return true; }
            int code = (int)keyData;
            if (!CanBind(code))
            {
                hint.Text = "Choose a single key. F2, F4-F9, Esc and brackets are reserved.";
                return true;
            }
            int other = Array.IndexOf(Bindings, code);
            if (other >= 0) Bindings[other] = Bindings[listening];
            Bindings[listening] = code;
            SelectLane(-1);
            return true;
        }
    }

    private sealed class GameOverlay : Form
    {
        private const int DesignWidth = 282;
        private const int DesignHeight = 164;
        private readonly string[] keyNames = new string[4];
        private readonly Color[] laneColors;
        private readonly Font titleFont = new Font("Segoe UI", 15, FontStyle.Bold, GraphicsUnit.Pixel);
        private readonly Font labelFont = new Font("Segoe UI", 12, FontStyle.Regular, GraphicsUnit.Pixel);
        private readonly Font keyFont = new Font("Segoe UI", 16, FontStyle.Bold, GraphicsUnit.Pixel);
        private readonly SolidBrush textBrush = new SolidBrush(Color.FromArgb(242, 246, 255));
        private readonly SolidBrush mutedBrush = new SolidBrush(Color.FromArgb(169, 185, 211));
        private readonly SolidBrush cardBrush = new SolidBrush(Color.FromArgb(32, 42, 62));
        private readonly Pen rule = new Pen(Color.FromArgb(61, 76, 103));
        private string status = "CALIBRATE";
        private int timing;
        private int pressed, held, alternateColors;
        private bool running;

        public GameOverlay(int[] keys, Color[] colors)
        {
            laneColors = colors;
            SetKeys(keys);
            FormBorderStyle = FormBorderStyle.None;
            AutoScaleMode = AutoScaleMode.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            ClientSize = new Size(DesignWidth, DesignHeight);
            BackColor = Color.FromArgb(16, 22, 35);
            Opacity = 0.94;
            DoubleBuffered = true;
        }

        public void SetKeys(int[] keys)
        {
            for (int i = 0; i < keys.Length; i++) keyNames[i] = KeyLabel(keys[i]);
            Invalidate();
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams parameters = base.CreateParams;
                // WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_TRANSPARENT.
                parameters.ExStyle |= 0x08000000 | 0x80 | 0x20;
                return parameters;
            }
        }

        public void UpdateOverlay(IntPtr target, int chartLeft, string nextStatus, bool active,
            int offset, Lane[] lanes, long now)
        {
            ClientRect client;
            var origin = new Point();
            if (target == IntPtr.Zero || !GetClientRect(target, out client) ||
                !ClientToScreen(target, ref origin))
            {
                if (Visible) Hide();
                return;
            }

            int chartStart = chartLeft != 0 ? chartLeft - origin.X :
                client.Right / 2 - (int)(client.Bottom * 0.272);
            int width = Math.Min(DesignWidth, chartStart - 28);
            if (width < 180)
            {
                if (Visible) Hide();
                return;
            }
            int height = (int)Math.Round(DesignHeight * width / (double)DesignWidth);
            var bounds = new Rectangle(origin.X + 14, origin.Y + Math.Max(0, client.Bottom - height - 18),
                width, height);
            if (Bounds != bounds) Bounds = bounds;

            int nextPressed = 0, nextHeld = 0, nextColors = 0;
            if (active)
                for (int i = 0; i < lanes.Length; i++)
                {
                    if (lanes[i].Down || lanes[i].FlashUntil > now) nextPressed |= 1 << i;
                    if (lanes[i].Holding) nextHeld |= 1 << i;
                    if (lanes[i].AlternateColor) nextColors |= 1 << i;
                }

            if (status != nextStatus || timing != offset || pressed != nextPressed ||
                held != nextHeld || alternateColors != nextColors || running != active)
            {
                status = nextStatus;
                timing = offset;
                pressed = nextPressed;
                held = nextHeld;
                alternateColors = nextColors;
                running = active;
                Invalidate();
            }
            if (!Visible) Show();
        }

        protected override void OnPaint(PaintEventArgs args)
        {
            Graphics g = args.Graphics;
            g.ScaleTransform(ClientSize.Width / (float)DesignWidth, ClientSize.Height / (float)DesignHeight);
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            g.DrawRectangle(rule, 0, 0, DesignWidth - 1, DesignHeight - 1);
            g.DrawString("RoBeats Autoplayer", titleFont, textBrush, 13, 11);

            using (var dot = new SolidBrush(running ? Color.FromArgb(96, 233, 173) : Color.FromArgb(247, 197, 118)))
                g.FillEllipse(dot, 15, 42, 7, 7);
            g.DrawString(status, labelFont, textBrush, 28, 37);
            string timingText = string.Format("{0:+0;-0;0} px", timing);
            g.DrawString(timingText, labelFont, mutedBrush, 266 - g.MeasureString(timingText, labelFont).Width, 37);

            for (int i = 0; i < keyNames.Length; i++)
            {
                int x = 14 + i * 65;
                bool lit = (pressed & (1 << i)) != 0;
                Color color = laneColors[(alternateColors & (1 << i)) != 0 ? 3 - i : i];
                using (var accent = new SolidBrush(color))
                using (var glow = new SolidBrush(Color.FromArgb(80, color)))
                {
                    g.FillRectangle(cardBrush, x, 61, 59, 44);
                    if (lit) g.FillRectangle(glow, x, 61, 59, 44);
                    g.FillRectangle(accent, x, 61, 59, lit ? 4 : 2);
                }
                string key = keyNames[i];
                Font font = key.Length > 4 ? labelFont : keyFont;
                using (var format = new StringFormat { Alignment = StringAlignment.Center,
                    FormatFlags = StringFormatFlags.NoWrap, Trimming = StringTrimming.EllipsisCharacter })
                    g.DrawString(key, font, textBrush, new RectangleF(x, 68, 59, 21), format);
                if ((held & (1 << i)) != 0) g.DrawString("Hold", labelFont, textBrush, x + 15, 87);
            }

            g.DrawLine(rule, 14, 115, 267, 115);
            g.DrawString("F5  Calibrate     F8  Start / Stop     F9  Quit", labelFont, mutedBrush, 13, 122);
            g.DrawString("F2  Keys     F4  Hide     [ / ]  Timing", labelFont, mutedBrush, 13, 140);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                titleFont.Dispose();
                labelFont.Dispose();
                keyFont.Dispose();
                textBrush.Dispose();
                mutedBrush.Dispose();
                cardBrush.Dispose();
                rule.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    private static bool IsRobloxWindow(IntPtr window)
    {
        int processId;
        if (GetWindowThreadProcessId(window, out processId) == 0) return false;
        try
        {
            using (Process process = Process.GetProcessById(processId))
                return process.ProcessName.StartsWith("Roblox", StringComparison.OrdinalIgnoreCase);
        }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    private static bool Pressed(int key, ref bool previous)
    {
        bool current = GetAsyncKeyState(key) < 0;
        bool pressed = current && !previous;
        previous = current;
        return pressed;
    }

    private static void KeyEvent(int key, bool down)
    {
        uint scan = MapVirtualKey((uint)key, 4);
        var input = new Input { Type = 1 };
        input.Data.Keyboard.ScanCode = (ushort)(scan & 255);
        input.Data.Keyboard.Flags = 8 | ((scan >> 8) == 0xE0 ? 1u : 0u) | (down ? 0u : 2u);
        if (scan == 0 || SendInput(1, new[] { input }, Marshal.SizeOf(typeof(Input))) != 1)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Windows did not accept the keyboard input.");
    }

    private static void Release(Lane lane, bool preview)
    {
        if (lane.Down && !preview) KeyEvent(lane.Key, false);
        lane.Down = lane.Holding = false;
    }

    private static void ReleaseAll(Lane[] lanes, bool preview)
    {
        foreach (Lane lane in lanes)
        {
            if (lane.Down && !preview)
            {
                try { KeyEvent(lane.Key, false); }
                catch (Win32Exception error) { Console.Error.WriteLine(error.Message); }
            }
            lane.Down = lane.Holding = lane.WasWide = false;
            lane.TrackingHold = lane.StripBelow = false;
            lane.AlternateColor = false;
            lane.Pending.Clear();
            lane.FirstTop = lane.PreviousTop = -1;
            lane.LastBarDue = -1000;
            lane.FlashUntil = 0;
        }
    }

    private static bool Matches(byte[] pixels, int pixel, double target,
        double minBrightness, double minSaturation, double hueTolerance = 23)
    {
        int blue = pixels[pixel], green = pixels[pixel + 1], red = pixels[pixel + 2];
        int max = Math.Max(red, Math.Max(green, blue));
        int delta = max - Math.Min(red, Math.Min(green, blue));
        if (max < minBrightness * 255 || delta == 0 || delta < minSaturation * max) return false;

        double hue;
        if (red == max) hue = 60.0 * (green - blue) / delta;
        else if (green == max) hue = 120.0 + 60.0 * (blue - red) / delta;
        else hue = 240.0 + 60.0 * (red - green) / delta;
        if (hue < 0) hue += 360;
        double distance = Math.Abs(hue - target);
        return Math.Min(distance, 360 - distance) <= hueTolerance;
    }

    private static bool IsWide(byte[] pixels, int row, int stride, Lane lane,
        double pitch, double barWidth, double brightness)
    {
        // Both edges must belong to the same color.
        return IsWideColor(pixels, row, stride, lane, pitch, barWidth, brightness, lane.Hue) ||
            (lane.AlternateHue >= 0 &&
             IsWideColor(pixels, row, stride, lane, pitch, barWidth, brightness, lane.AlternateHue));
    }

    private static bool IsWideColor(byte[] pixels, int row, int stride, Lane lane,
        double pitch, double barWidth, double brightness, double hue)
    {
        int radius = (int)(pitch * 0.47);
        int minSpan = (int)Math.Ceiling(pitch * barWidth);
        int first = radius + 1, last = -radius - 1, leftEdgePixels = 0, rightEdgePixels = 0;
        int shoulderStart = Math.Max(1, minSpan / 2 - (int)(pitch * 0.04));
        int step = pitch >= 60 ? 2 : 1;
        for (int dx = shoulderStart; dx <= radius; dx += step)
        {
            if (Matches(pixels, row * stride + (lane.X - dx) * 4, hue, brightness, 0.38))
            {
                first = -dx;
                leftEdgePixels++;
            }
            if (Matches(pixels, row * stride + (lane.X + dx) * 4, hue, brightness, 0.38))
            {
                last = dx;
                rightEdgePixels++;
            }
            if (last - first + step >= minSpan && leftEdgePixels >= 2 && rightEdgePixels >= 2)
                return true;
        }
        return false;
    }

    private static bool HasBody(byte[] pixels, int row, int stride, Lane lane,
        double pitch, double brightness)
    {
        return HasBodyColor(pixels, row, stride, lane, pitch, brightness, lane.Hue) ||
            (lane.AlternateHue >= 0 &&
             HasBodyColor(pixels, row, stride, lane, pitch, brightness, lane.AlternateHue));
    }

    private static bool HasBodyColor(byte[] pixels, int row, int stride, Lane lane,
        double pitch, double brightness, double hue)
    {
        int step = Math.Max(2, (int)(pitch * 0.13));
        int center = row * stride + lane.X * 4;
        int outer = (int)(pitch * 0.43) * 4;
        int matching = 0;
        for (int sample = -2; sample <= 2; sample++)
        {
            int pixel = center + sample * step * 4;
            if (!Matches(pixels, pixel, hue, brightness * 0.60, 0.26, 35)) continue;
            // The stage can share the lane hue. The translucent strip changes
            // the middle of the lane while leaving the outer margins exposed.
            int contrast = 0;
            for (int channel = 0; channel < 3; channel++)
            {
                int background = (pixels[center - outer + channel] + pixels[center + outer + channel]) / 2;
                contrast += Math.Abs(pixels[pixel + channel] - background);
            }
            if (contrast >= 40) matching++;
        }
        return matching >= 3;
    }

    // Follow the top of the nearest bar through the clear region above the judgments.
    private static int FindBar(byte[] pixels, int stride, Lane lane, double pitch,
        double barWidth, double brightness)
    {
        int separation = (int)Math.Ceiling(pitch * 0.10);
        int step = Math.Max(1, (int)Math.Round(pitch * 0.018));
        int lower = -1;
        for (int row = HitRow; row >= 0; row -= step)
        {
            if (IsWide(pixels, row, stride, lane, pitch, barWidth, brightness))
            {
                if (lower < 0) lower = row;
                continue;
            }
            if (lower >= 0 && lower - row >= separation) return row + step;
            lower = -1;
        }
        return -1;
    }

    private static bool HasStrip(byte[] pixels, int stride, Lane lane, double pitch,
        double barWidth, double brightness, int startRow)
    {
        // A hold continues above the head as a translucent, narrower strip.
        // Read several rows so one covered pixel or the thin receptor cannot sustain a hold.
        int step = Math.Max(1, (int)Math.Round(pitch * 0.02));
        int top = Math.Max(0, startRow - (int)Math.Ceiling(pitch * 0.40));
        int stripRows = 0;
        for (int row = startRow; row >= top; row -= step)
        {
            if (HasBody(pixels, row, stride, lane, pitch, brightness) &&
                !IsWide(pixels, row, stride, lane, pitch, barWidth, brightness))
            {
                if (++stripRows >= 5) return true;
            }
            else stripRows = 0;
        }
        return false;
    }

    private static bool HasStripBelow(byte[] pixels, int stride, Lane lane, double pitch,
        double barWidth, double brightness, int top)
    {
        // In downscroll the trailing bar has the translucent strip below it.
        // Inspect it while the whole bar is visible, before it crosses the scan line.
        int start = top + (int)Math.Ceiling(pitch * 0.34);
        int step = Math.Max(1, (int)Math.Round(pitch * 0.02));
        int end = Math.Min(FrameHeight - 1, top + (int)Math.Round(pitch * 0.47));
        int matches = 0;
        for (int row = start; row <= end; row += step)
        {
            if (HasBody(pixels, row, stride, lane, pitch, brightness) &&
                !IsWide(pixels, row, stride, lane, pitch, barWidth, brightness))
                matches++;
        }
        return matches >= 3;
    }

    private static void Dispatch(Lane lane, int index, long now, int tapMs, bool preview)
    {
        while (lane.Pending.Count > 0 && lane.Pending.Peek().Due <= now)
        {
            NoteEvent note = lane.Pending.Dequeue();
            Release(lane, preview);
            if (preview) Console.WriteLine("Lane {0} {1}", index + 1, note.Action);
            if (note.Action == NoteAction.Release) continue;
            lane.AlternateColor = note.AlternateColor;
            lane.Holding = note.Action == NoteAction.Hold;
            if (!preview) KeyEvent(lane.Key, true);
            lane.Down = true;
            lane.FlashUntil = now + 95;
            lane.ReleaseAt = now + tapMs;
        }
        if (lane.Down && !lane.Holding && now >= lane.ReleaseAt) Release(lane, preview);
    }

    private static void UpdateLane(byte[] pixels, int stride, Lane lane, int index,
        double pitch, double barWidth, double brightness, long now,
        int tapMs, bool preview, bool tapOnly)
    {
        int top = FindBar(pixels, stride, lane, pitch, barWidth, brightness);
        if (top < 0 || lane.PreviousTop < 0 || top < lane.PreviousTop - pitch * 0.1)
        {
            lane.FirstTop = top;
            lane.FirstSeenAt = now;
            lane.WasWide = false;
            lane.StripBelow = false;
        }
        lane.PreviousTop = top;
        if (top >= 0 && !tapOnly && !lane.WasWide && !lane.StripBelow)
            lane.StripBelow = HasStripBelow(pixels, stride, lane, pitch, barWidth, brightness, top);

        if (top >= HitRow - Math.Min(84, pitch * 0.42) && !lane.WasWide)
        {
            lane.WasWide = true;
            long target = lane.Timing == null ? now : lane.Timing.Project(lane, top, now, pitch);
            // A briefly obscured bar can be detected twice. Compare predicted hit
            // times per lane so simultaneous notes on other lanes are independent.
            if (target - lane.LastBarDue >= 18)
            {
                lane.LastBarDue = target;
                long due = target + (lane.Timing == null ? 0 : lane.Timing.ChordShiftMs);
                bool startsHold = !tapOnly && !lane.StripBelow &&
                    HasStrip(pixels, stride, lane, pitch, barWidth, brightness, top);
                if (lane.StripBelow || (lane.TrackingHold && !startsHold))
                {
                    // A tail seen after a pause or a missed head needs no key press.
                    if (lane.TrackingHold)
                        lane.Pending.Enqueue(new NoteEvent { Action = NoteAction.Release, Due = due });
                    lane.TrackingHold = false;
                }
                else if (!lane.TrackingHold)
                {
                    lane.TrackingHold = startsHold;
                    lane.Pending.Enqueue(new NoteEvent {
                        Action = startsHold ? NoteAction.Hold : NoteAction.Tap, Due = due,
                        AlternateColor = lane.AlternateHue >= 0 &&
                            IsWideColor(pixels, top, stride, lane, pitch, barWidth, brightness, lane.AlternateHue)
                    });
                }
            }
        }
        if (lane.TrackingHold)
        {
            if (lane.WasWide || lane.StripBelow || HasStrip(pixels, stride, lane, pitch, barWidth, brightness, HitRow))
                lane.BodySeenAt = now;
            else if (now - lane.BodySeenAt >= 40)
            {
                lane.TrackingHold = false;
                long delay = lane.Timing == null ? 0 : lane.Timing.Delay(HitRow, pitch);
                lane.Pending.Enqueue(new NoteEvent { Action = NoteAction.Release, Due = now + delay });
            }
        }
        Dispatch(lane, index, now, tapMs, preview);
    }

    private static void ReadPixels(Bitmap image, byte[] pixels)
    {
        BitmapData data = image.LockBits(new Rectangle(0, 0, image.Width, image.Height),
            ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
        try
        {
            int stride = image.Width * 4;
            if (data.Stride == stride)
                Marshal.Copy(data.Scan0, pixels, 0, pixels.Length);
            else
                for (int row = 0; row < image.Height; row++)
                    Marshal.Copy(IntPtr.Add(data.Scan0, row * data.Stride), pixels, row * stride, stride);
        }
        finally { image.UnlockBits(data); }
    }

    private static bool ReceptorPixel(byte[] pixels, int pixel, Lane lane)
    {
        return Matches(pixels, pixel, lane.Hue, 0.33, 0.32) ||
            (lane.AlternateHue >= 0 && Matches(pixels, pixel, lane.AlternateHue, 0.33, 0.32));
    }

    private static int ReceptorSupport(byte[] pixels, int stride, int row, int center,
        double pitch, Lane[] lanes)
    {
        int margin = (int)Math.Round(pitch * 0.44);
        int above = (int)Math.Round(pitch * 0.10) * stride;
        int votes = 0;
        for (int i = 0; i < 4; i++)
        {
            int x = center + (int)Math.Round((i - 1.5) * pitch);
            for (int side = -1; side <= 1; side += 2)
            {
                int pixel = row * stride + (x + side * margin) * 4;
                // The ends of the thin line remain visible through score text.
                if (ReceptorPixel(pixels, pixel, lanes[i]) &&
                    !ReceptorPixel(pixels, pixel - above, lanes[i]) &&
                    !ReceptorPixel(pixels, pixel + above, lanes[i]))
                    votes++;
            }
        }
        return votes;
    }

    private static bool FindReceptors(IntPtr window, Lane[] lanes, out Point left, out Point right)
    {
        left = right = new Point();
        ClientRect client;
        var origin = new Point();
        if (!GetClientRect(window, out client) || !ClientToScreen(window, ref origin)) return false;

        double pitch = client.Bottom * 0.136;
        int scanWidth = (int)Math.Ceiling(pitch * 4.6);
        int scanHeight = (int)Math.Ceiling(client.Bottom * 0.15);
        if (pitch < 24 || scanWidth > client.Right) return false;

        int scanX = origin.X + (client.Right - scanWidth) / 2;
        int scanY = origin.Y + (int)(client.Bottom * 0.81);
        var pixels = new byte[scanWidth * scanHeight * 4];
        using (var bitmap = new Bitmap(scanWidth, scanHeight, PixelFormat.Format32bppRgb))
        {
            using (var graphics = Graphics.FromImage(bitmap))
                graphics.CopyFromScreen(scanX, scanY, 0, 0, bitmap.Size);
            ReadPixels(bitmap, pixels);
        }
        int stride = scanWidth * 4;
        int center = scanWidth / 2;
        double expectedRow = origin.Y + client.Bottom * 0.885 - scanY;
        int best = FindReceptorBand(pixels, stride, scanHeight, center, pitch, expectedRow, lanes);
        if (best == -1) return false;

        int halfSpan = (int)Math.Round(1.5 * pitch);
        left = new Point { X = scanX + center - halfSpan, Y = scanY + best };
        right = new Point { X = scanX + center + halfSpan, Y = scanY + best };
        return true;
    }

    private static int FindReceptorBand(byte[] pixels, int stride, int height, int center,
        double pitch, double expectedRow, Lane[] lanes)
    {
        int best = -1, runStart = -1;
        int pad = (int)Math.Ceiling(pitch * 0.10);
        for (int row = pad; row <= height - pad; row++)
        {
            if (row < height - pad && ReceptorSupport(pixels, stride, row, center, pitch, lanes) >= 4)
            {
                if (runStart == -1) runStart = row;
                continue;
            }
            if (runStart == -1) continue;
            int thickness = row - runStart;
            int midpoint = (runStart + row - 1) / 2;
            if (thickness >= 3 && thickness <= pitch * 0.13 &&
                (best == -1 || Math.Abs(midpoint - expectedRow) < Math.Abs(best - expectedRow)))
                best = midpoint;
            runStart = -1;
        }
        return best;
    }

    private static void PaintTestRows(byte[] pixels, int stride, int x, int radius, int start, int end,
        int channel = 2)
    {
        for (int row = start; row <= end; row++)
            for (int col = x - radius; col <= x + radius; col++)
                pixels[row * stride + col * 4 + channel] = 255;
    }

    public static void Test()
    {
        const int stride = 144 * 4;
        const int pitch = 144;
        const double barWidth = 0.86;
        var pixels = new byte[stride * FrameHeight];
        var lane = new Lane { X = 72, Hue = 0 };
        UpdateLane(pixels, stride, lane, 0, pitch, barWidth, 0.42, 0, 22, true, false);
        if (lane.Down) throw new Exception("Empty detection region triggered a note.");
        PaintTestRows(pixels, stride, lane.X, 70, HitRow - 43, HitRow + 2);
        for (int row = HitRow; row <= HitRow + 2; row++)
            Array.Clear(pixels, row * stride + (lane.X - 52) * 4, 105 * 4);
        UpdateLane(pixels, stride, lane, 0, pitch, barWidth, 0.42, 10, 22, true, false);
        if (!lane.Down || lane.Holding) throw new Exception("Tap was misclassified.");
        Array.Clear(pixels, 0, pixels.Length);
        UpdateLane(pixels, stride, lane, 0, pitch, barWidth, 0.42, 33, 22, true, false);
        if (lane.Down) throw new Exception("Tap did not release.");
        PaintTestRows(pixels, stride, lane.X, 54, 10, HitRow - 44);
        PaintTestRows(pixels, stride, lane.X, 70, HitRow - 43, HitRow + 2);
        UpdateLane(pixels, stride, lane, 0, pitch, barWidth, 0.42, 40, 22, true, false);
        if (!lane.Holding) throw new Exception("Hold start was missed.");
        Array.Clear(pixels, 0, pixels.Length);
        PaintTestRows(pixels, stride, lane.X, 54, 10, HitRow + 2);
        for (int row = HitRow - 25; row <= HitRow + 2; row++)
            Array.Clear(pixels, row * stride, stride);
        UpdateLane(pixels, stride, lane, 0, pitch, barWidth, 0.42, 75, 22, true, false);
        if (!lane.Down || lane.WasWide) throw new Exception("Hold body did not stay distinct from its cap.");
        Array.Clear(pixels, 0, pixels.Length);
        PaintTestRows(pixels, stride, lane.X, 70, HitRow - 43, HitRow + 2);
        UpdateLane(pixels, stride, lane, 0, pitch, barWidth, 0.42, 100, 22, true, false);
        if (lane.Down || lane.ReleaseAt != 62) throw new Exception("Hold did not release at its end bar.");
        Array.Clear(pixels, 0, pixels.Length);
        UpdateLane(pixels, stride, lane, 0, pitch, barWidth, 0.42, 108, 22, true, false);
        PaintTestRows(pixels, stride, lane.X, 70, HitRow - 43, HitRow + 2);
        UpdateLane(pixels, stride, lane, 0, pitch, barWidth, 0.42, 120, 22, true, false);
        if (!lane.Down || lane.Holding) throw new Exception("Tap following a hold was lost.");
        Array.Clear(pixels, 0, pixels.Length);
        PaintTestRows(pixels, stride, lane.X, 70, HitRow - 6, HitRow + 3);
        UpdateLane(pixels, stride, lane, 0, pitch, barWidth, 0.42, 146, 22, true, false);
        if (lane.Down || lane.WasWide) throw new Exception("Idle receptor triggered a note.");
        lane.Hue = 240;
        for (int pixel = 0; pixel < pixels.Length; pixel += 4)
        {
            pixels[pixel] = 80;
            pixels[pixel + 1] = 54;
            pixels[pixel + 2] = 49;
        }
        for (int row = HitRow - 43; row <= HitRow; row++)
            for (int x = 0; x < pitch; x++)
                pixels[row * stride + x * 4] = 255;
        UpdateLane(pixels, stride, lane, 2, pitch, barWidth, 0.42, 180, 22, true, false);
        if (!lane.Down || lane.Holding) throw new Exception("Blue stage was mistaken for a hold.");
        if (Marshal.SizeOf(typeof(Input)) != (IntPtr.Size == 8 ? 40 : 28))
            throw new Exception("Unexpected Windows INPUT structure size.");

        const int receiverStride = 660 * 4;
        var scan = new byte[receiverStride * 150];
        Color[] colors = { Color.Red, Color.Lime, Color.Blue, Color.FromArgb(163, 80, 162) };
        Lane[] lanes = CreateLanes(new[] { 68, 70, 74, 75 }, colors);
        for (int i = 0; i < lanes.Length; i++)
        {
            int center = 330 + (int)((i - 1.5) * pitch);
            for (int row = 20; row <= 92; row++)
            {
                if (row > 65 && row < 83) continue;
                for (int col = center - 71; col <= center + 71; col++)
                {
                    int pixel = row * receiverStride + col * 4;
                    scan[pixel] = colors[i].B;
                    scan[pixel + 1] = colors[i].G;
                    scan[pixel + 2] = colors[i].R;
                }
            }
        }
        for (int row = 83; row <= 92; row++)
            for (int i = 0; i < 4; i++)
            {
                int center = 330 + (int)((i - 1.5) * pitch);
                Array.Clear(scan, row * receiverStride + (center - 58) * 4, 116 * 4);
            }
        if (FindReceptorBand(scan, receiverStride, 150, 330, pitch, 45, lanes) != 87)
            throw new Exception("Calibration did not distinguish the receptor line from a chord.");
        for (int row = 83; row <= 92; row++)
            for (int x = 330 - pitch; x < 330 + pitch; x++)
            {
                int pixel = row * receiverStride + x * 4;
                byte green = scan[pixel + 1];
                scan[pixel + 1] = scan[pixel];
                scan[pixel] = green;
            }
        if (FindReceptorBand(scan, receiverStride, 150, 330, pitch, 45, lanes) != 87)
            throw new Exception("Calibration missed the swapped middle colors.");
        for (int i = 1; i <= 2; i++)
        {
            Lane middle = lanes[i];
            middle.X = 72;
            int normalChannel = i == 1 ? 1 : 0; // BGRA byte order
            int feverChannel = 1 - normalChannel;
            Array.Clear(pixels, 0, pixels.Length);
            PaintTestRows(pixels, stride, middle.X, 54, 10, HitRow - 44, feverChannel);
            PaintTestRows(pixels, stride, middle.X, 70, HitRow - 43, HitRow, feverChannel);
            UpdateLane(pixels, stride, middle, i, pitch, barWidth, 0.42, 0, 22, true, false);
            if (!middle.Holding || !middle.AlternateColor)
                throw new Exception("Fever hold was missed.");
            Array.Clear(pixels, 0, pixels.Length);
            PaintTestRows(pixels, stride, middle.X, 54, 10, HitRow, normalChannel);
            UpdateLane(pixels, stride, middle, i, pitch, barWidth, 0.42, 60, 22, true, false);
            if (!middle.Holding) throw new Exception("Hold dropped during a color change.");
            Array.Clear(pixels, 0, pixels.Length);
            PaintTestRows(pixels, stride, middle.X, 70, HitRow - 43, HitRow, normalChannel);
            UpdateLane(pixels, stride, middle, i, pitch, barWidth, 0.42, 100, 22, true, false);
            if (middle.Down) throw new Exception("Hold did not release after the color switch.");
        }
        lane.Pending.Enqueue(new NoteEvent { Action = NoteAction.Tap, Due = 250 });
        ReleaseAll(new[] { lane }, true);
        Dispatch(lane, 2, 260, 22, true);
        if (lane.Down) throw new Exception("A queued note was sent after stop.");

        // Resuming between a hold head and its tail must not turn the tail into a tap.
        lane.Hue = 0;
        Array.Clear(pixels, 0, pixels.Length);
        PaintTestRows(pixels, stride, lane.X, 70, 71, 116);
        PaintTestRows(pixels, stride, lane.X, 54, 117, HitRow + 2);
        UpdateLane(pixels, stride, lane, 0, pitch, barWidth, 0.42, 300, 22, true, false);
        if (lane.Down) throw new Exception("A trailing bar pressed a key after resume.");
        Array.Clear(pixels, 0, pixels.Length);
        UpdateLane(pixels, stride, lane, 0, pitch, barWidth, 0.42, 320, 22, true, false);
        PaintTestRows(pixels, stride, lane.X, 70, 75, 120);
        UpdateLane(pixels, stride, lane, 0, pitch, barWidth, 0.42, 350, 22, true, false);
        Array.Clear(pixels, 0, pixels.Length);
        UpdateLane(pixels, stride, lane, 0, pitch, barWidth, 0.42, 355, 22, true, false);
        PaintTestRows(pixels, stride, lane.X, 70, 85, 130);
        UpdateLane(pixels, stride, lane, 0, pitch, barWidth, 0.42, 360, 22, true, false);
        if (!lane.Down || lane.ReleaseAt != 372) throw new Exception("A single tap was triggered twice.");

        var timing = new ScrollTiming { LookAhead = 69 };
        for (int i = 0; i < lanes.Length; i++)
        {
            lanes[i] = new Lane { X = 72, Timing = timing, FirstSeenAt = 350, FirstTop = 20 + i };
            lanes[i].PreviousTop = 60;
            UpdateLane(pixels, stride, lanes[i], i, pitch, barWidth, 0.42, 400, 22, true, false);
            if (lanes[i].Pending.Count != 1 || lanes[i].Pending.Peek().Due != lanes[0].Pending.Peek().Due)
                throw new Exception("Chord deadlines were split across lanes.");
        }
        ReleaseAll(lanes, true);
        Console.WriteLine("Detector, calibration, and INPUT layout checks passed.");
    }

    public static void Run(int[] keys, Color[] colors, int offset, double barWidth,
        double brightness, int tapMs, bool preview, bool tapOnly, bool noOverlay,
        int variationMs = DefaultVariationMs)
    {
        ValidateKeys(keys);
        if (variationMs < 0 || variationMs > 8)
            throw new ArgumentOutOfRangeException("variationMs", "Use a timing variation from 0 to 8 ms.");
        IntPtr previousDpi = SetThreadDpiAwarenessContext(new IntPtr(-4));
        IntPtr game = IntPtr.Zero;
        Lane[] lanes = CreateLanes(keys, colors);

        Point left = new Point();
        double pitch = 0;
        int screenX = 0, receptorY = 0;
        Bitmap image = null;
        Graphics graphics = null;
        GameOverlay overlay = null;
        byte[] pixels = null;
        bool active = false, f6 = false, f7 = false, f8 = false, f9 = false;
        bool earlier = false, later = false, f5 = false, f4 = false, f2 = false;
        var timing = new ScrollTiming { Offset = offset, VariationMs = variationMs };
        long calibrationUntil = 0;
        bool preciseTimer = false;
        bool showOverlay = !noOverlay, calibrationFailed = false, robloxFocused = false;
        IntPtr lastOverlayFocus = IntPtr.Zero;
        long nextOverlayRefresh = 0;
        var clock = Stopwatch.StartNew();
        exiting = false;
        ConsoleCancelEventHandler cancel = delegate(object sender, ConsoleCancelEventArgs args)
        {
            args.Cancel = true;
            exiting = true;
        };
        Console.CancelKeyPress += cancel;
        Console.WriteLine("F5: auto-calibrate | F8: start/stop | Esc: pause | F9: quit");
        Console.WriteLine("Lane keys: {0} | F2: edit keys with Roblox focused", string.Join(" ", Array.ConvertAll(keys, KeyLabel)));
        if (!noOverlay) Console.WriteLine("F4: show/hide the game overlay.");
        Console.WriteLine("Manual calibration: F6 at first receptor, F7 at fourth receptor.");
        Console.WriteLine("While running: [ hits earlier, ] hits later (4 pixels per press).");
        Console.WriteLine("Timing variation: +/-{0} ms per note or chord.", variationMs);
        if (preview) Console.WriteLine("Preview mode prints detections without sending keys.");

        try
        {
            if (!noOverlay) overlay = new GameOverlay(keys, colors);
            while (!exiting && !Pressed(0x78, ref f9))
            {
                IntPtr focused = GetForegroundWindow();
                if (overlay != null && Pressed(0x73, ref f4)) showOverlay = !showOverlay;
                bool menu = GetAsyncKeyState((int)Keys.Escape) < 0;
                if (active && (focused != game || menu))
                {
                    ReleaseAll(lanes, preview);
                    active = false;
                    timing.Speed = 0;
                    Console.WriteLine("Paused. Return to the chart and press F8.");
                }
                if (Pressed((int)Keys.F2, ref f2) && IsRobloxWindow(focused))
                {
                    ReleaseAll(lanes, preview);
                    active = false;
                    timing.Speed = 0;
                    calibrationUntil = 0;
                    if (preciseTimer) { timeEndPeriod(1); preciseTimer = false; }
                    if (overlay != null) overlay.Hide();
                    using (var editor = new BindingDialog(keys, colors))
                    {
                        if (editor.ShowDialog() == DialogResult.OK)
                        {
                            keys = editor.Bindings;
                            for (int i = 0; i < lanes.Length; i++) lanes[i].Key = keys[i];
                            if (overlay != null) overlay.SetKeys(keys);
                            Console.WriteLine("Saved lane keys: {0}", string.Join(" ", Array.ConvertAll(keys, KeyLabel)));
                        }
                    }
                    Console.WriteLine("Return to the chart. Press F5 to calibrate or F8 to resume.");
                    continue;
                }
                if (Pressed(0x75, ref f6))
                {
                    ReleaseAll(lanes, preview);
                    active = false;
                    calibrationUntil = 0;
                    pitch = 0;
                    calibrationFailed = false;
                    game = focused;
                    GetCursorPos(out left);
                    Console.WriteLine("First receptor saved. Point at the fourth receptor and press F7.");
                }
                if (Pressed(0x74, ref f5))
                {
                    calibrationUntil = clock.ElapsedMilliseconds + 750;
                    game = focused;
                    calibrationFailed = false;
                }
                if (game != focused) calibrationUntil = 0;
                bool auto = calibrationUntil > 0;
                bool manual = Pressed(0x76, ref f7) && game != IntPtr.Zero && focused == game;
                if (auto || manual)
                {
                    ReleaseAll(lanes, preview);
                    active = false;
                    Point right;
                    if (auto)
                    {
                        if (!FindReceptors(focused, lanes, out left, out right))
                        {
                            pitch = 0;
                            if (clock.ElapsedMilliseconds < calibrationUntil)
                            {
                                Thread.Sleep(12);
                                continue;
                            }
                            calibrationUntil = 0;
                            calibrationFailed = true;
                            Console.WriteLine("Receptor line not found. Retry F5 with the chart visible, or use F6/F7.");
                            continue;
                        }
                        calibrationUntil = 0;
                        game = focused;
                    }
                    else GetCursorPos(out right);
                    pitch = (right.X - left.X) / 3.0;
                    if (pitch < 24 || Math.Abs(right.Y - left.Y) > 40)
                    {
                        pitch = 0;
                        calibrationFailed = true;
                        Console.WriteLine("Mark two receptor centers on the same row, left to right.");
                        continue;
                    }
                    calibrationFailed = false;
                    timing.LookAhead = (int)Math.Round(pitch * 0.48);
                    timing.Speed = 0;
                    screenX = left.X - (int)Math.Ceiling(pitch * 0.48);
                    receptorY = (left.Y + right.Y) / 2;
                    int width = right.X - screenX + (int)Math.Ceiling(pitch * 0.48) + 1;
                    for (int i = 0; i < 4; i++)
                    {
                        lanes[i].X = (int)Math.Round(left.X - screenX + i * pitch);
                        lanes[i].Timing = timing;
                    }
                    if (graphics != null) graphics.Dispose();
                    if (image != null) image.Dispose();
                    image = new Bitmap(width, FrameHeight, PixelFormat.Format32bppRgb);
                    graphics = Graphics.FromImage(image);
                    pixels = new byte[width * FrameHeight * 4];
                    Console.WriteLine("Calibrated ({0}, {1}) to ({2}, {3}). Scan line Y={4}. Press F8 to start.",
                        left.X, left.Y, right.X, right.Y, receptorY - timing.LookAhead);
                }
                if (Pressed(0x77, ref f8) && !menu)
                {
                    if (pitch == 0 || focused != game)
                        Console.WriteLine("Calibrate inside the game before starting.");
                    else
                    {
                        ReleaseAll(lanes, preview);
                        active = !active;
                        timing.Speed = 0;
                        Console.WriteLine(active ? "Running." : "Stopped.");
                    }
                }
                int adjustment = (Pressed(0xDD, ref later) ? 4 : 0) - (Pressed(0xDB, ref earlier) ? 4 : 0);
                if (active && !preciseTimer) preciseTimer = timeBeginPeriod(1) == 0;
                if (!active && preciseTimer)
                {
                    timeEndPeriod(1);
                    preciseTimer = false;
                }
                if (active)
                {
                    if (adjustment != 0)
                    {
                        offset = Math.Max(-150, Math.Min(100, offset + adjustment));
                        timing.Offset = offset;
                        Console.WriteLine("Hit offset: {0:+0;-0;0} px", offset);
                    }
                    long beforeCapture = clock.ElapsedMilliseconds;
                    for (int i = 0; i < lanes.Length; i++)
                        Dispatch(lanes[i], i, beforeCapture, tapMs, preview);
                    graphics.CopyFromScreen(screenX, receptorY - timing.LookAhead - HitRow, 0, 0, image.Size);
                    ReadPixels(image, pixels);
                    if (GetForegroundWindow() == game && GetAsyncKeyState((int)Keys.Escape) >= 0)
                    {
                        long now = clock.ElapsedMilliseconds;
                        for (int i = 0; i < 4; i++)
                        {
                            UpdateLane(pixels, image.Width * 4, lanes[i], i, pitch,
                                barWidth, brightness, now, tapMs, preview, tapOnly);
                        }
                    }
                }
                if (overlay != null && clock.ElapsedMilliseconds >= nextOverlayRefresh)
                {
                    long now = clock.ElapsedMilliseconds;
                    nextOverlayRefresh = now + 32;
                    if (focused != lastOverlayFocus)
                    {
                        robloxFocused = IsRobloxWindow(focused);
                        lastOverlayFocus = focused;
                    }
                    IntPtr target = showOverlay && (focused == game || robloxFocused) ? focused : IntPtr.Zero;
                    string status = active ? (preview ? "PREVIEW" : "RUNNING") :
                        pitch > 0 ? "READY" : calibrationFailed ? "LINE NOT FOUND" : "CALIBRATE";
                    overlay.UpdateOverlay(target, pitch > 0 && focused == game ? screenX : 0,
                        status, active, offset, lanes, now);
                    Application.DoEvents();
                }
                Thread.Sleep(active ? 1 : 12);
            }
        }
        finally
        {
            if (preciseTimer) timeEndPeriod(1);
            ReleaseAll(lanes, preview);
            if (overlay != null) overlay.Dispose();
            if (graphics != null) graphics.Dispose();
            if (image != null) image.Dispose();
            Console.CancelKeyPress -= cancel;
            if (previousDpi != IntPtr.Zero) SetThreadDpiAwarenessContext(previousDpi);
        }
    }
}

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        int[] keys = null;
        Color[] colors = { Color.Red, Color.Lime, Color.Blue, Color.FromArgb(163, 80, 162) };
        int hitOffset = 0, tapMs = 22, variationMs = RoBeatsPlayer.DefaultVariationMs;
        double barWidth = 0.86, brightness = 0.42;
        bool preview = false, tapOnly = false, noOverlay = false, selfTest = false;
        try
        {
            for (int i = 0; i < args.Length; i++)
            {
                switch (args[i].TrimStart('-').ToLowerInvariant())
                {
                    case "keys":
                        keys = ParseKeys(OptionValue(args, ref i));
                        break;
                    case "colors":
                        colors = Array.ConvertAll(FourValues(OptionValue(args, ref i)), ColorTranslator.FromHtml);
                        break;
                    case "hitoffset":
                        hitOffset = (int)Number(OptionValue(args, ref i), -150, 100, true);
                        break;
                    case "barwidth":
                        barWidth = Number(OptionValue(args, ref i), 0.15, 0.90, false);
                        break;
                    case "minbrightness":
                        brightness = Number(OptionValue(args, ref i), 0.05, 0.95, false);
                        break;
                    case "tapms":
                        tapMs = (int)Number(OptionValue(args, ref i), 8, 90, true);
                        break;
                    case "variationms":
                        variationMs = (int)Number(OptionValue(args, ref i), 0, 8, true);
                        break;
                    case "preview":
                        preview = true;
                        break;
                    case "taponly":
                        tapOnly = true;
                        break;
                    case "nooverlay":
                        noOverlay = true;
                        break;
                    case "selftest":
                        selfTest = true;
                        break;
                    case "help":
                    case "h":
                        Console.WriteLine("RoBeats-Autoplayer.exe [--preview] [--nooverlay] [--taponly] [--selftest]");
                        Console.WriteLine("  --keys D,F,J,K           Override saved lane keys for this run (F2 to edit)");
                        Console.WriteLine("  --colors Red,Lime,Blue,#A350A2");
                        Console.WriteLine("  --hitoffset 0            Pixels from the center of the receptor");
                        Console.WriteLine("  --barwidth 0.86          Minimum note width as a fraction of the lane");
                        Console.WriteLine("  --minbrightness 0.42    Minimum brightness for a note head");
                        Console.WriteLine("  --tapms 22               Tap duration in milliseconds");
                        Console.WriteLine("  --variationms 6          Maximum timing shift in ms (0-8, 0 disables)");
                        return 0;
                    default:
                        throw new ArgumentException("Unknown option '" + args[i] + "'. Use --help for options.");
                }
            }
            if (selfTest) RoBeatsPlayer.Test();
            else RoBeatsPlayer.Run(keys ?? RoBeatsPlayer.LoadKeys(), colors, hitOffset, barWidth, brightness, tapMs,
                preview, tapOnly, noOverlay, variationMs);
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.Message);
            return 1;
        }
    }

    private static string OptionValue(string[] args, ref int index)
    {
        string option = args[index++];
        if (index >= args.Length) throw new ArgumentException("Missing value for " + option + ".");
        return args[index];
    }

    private static string[] FourValues(string value)
    {
        string[] values = value.Split(',');
        if (values.Length != 4) throw new ArgumentException("Enter four comma-separated values in left-to-right order.");
        return Array.ConvertAll(values, item => item.Trim());
    }

    private static int[] ParseKeys(string value)
    {
        string[] names = FourValues(value);
        int[] keys = new int[names.Length];
        for (int i = 0; i < names.Length; i++)
        {
            Keys key;
            if (names[i].Length == 1 && char.IsDigit(names[i][0])) names[i] = "D" + names[i];
            if (!Enum.TryParse(names[i], true, out key) || (int)key < 1 || (int)key > 254)
                throw new ArgumentException("Invalid key '" + names[i] + "'. Use names such as D or Left.");
            if (Array.IndexOf(keys, (int)key, 0, i) >= 0)
                throw new ArgumentException("Each lane must have a different key.");
            keys[i] = (int)key;
        }
        return keys;
    }

    private static double Number(string text, double low, double high, bool integer)
    {
        var style = integer ? System.Globalization.NumberStyles.Integer : System.Globalization.NumberStyles.Float;
        double value;
        if (!double.TryParse(text, style, System.Globalization.CultureInfo.InvariantCulture, out value) ||
            double.IsNaN(value) || value < low || value > high)
            throw new ArgumentException(string.Format("'{0}' must be between {1} and {2}.", text, low, high));
        return value;
    }
}

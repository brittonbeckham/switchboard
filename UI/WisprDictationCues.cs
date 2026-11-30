using System.Drawing.Drawing2D;
using System.Media;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Switchboard.Core;
using Switchboard.Util;

namespace Switchboard.UI;

/// <summary>
/// Extra "Wispr is listening" cues shown alongside the caret ring: a short chime
/// when dictation starts, a faint tick every 30 seconds while it runs, and a
/// small badge in the bottom-left corner of the taskbar on every monitor.
/// </summary>
internal sealed class WisprDictationCues : IDisposable
{
    private const int TickIntervalMs = 30_000;

    private readonly SoundPlayer _startSound = new(Tone([(660, 70), (990, 90)], 0.22));
    private readonly SoundPlayer _tickSound = new(Tone([(1320, 45)], 0.05));
    private readonly System.Windows.Forms.Timer _tick = new() { Interval = TickIntervalMs };
    private readonly System.Windows.Forms.Timer _refresh = new() { Interval = 1000 };
    private readonly System.Windows.Forms.Timer _animate = new() { Interval = 50 };
    private readonly List<TaskbarBadge> _badges = [];
    private const int BarCount = 11;
    private static readonly float[] Silent = new float[BarCount];
    private AudioControl.MicSpectrum? _mic;
    private float[] _bands = Silent;
    private DateTime _startedAt;
    private bool _active;

    public WisprDictationCues()
    {
        _tick.Tick += (_, _) => _tickSound.Play();
        _refresh.Tick += (_, _) => RefreshBadges();
        _animate.Tick += (_, _) => Animate();
        SystemEvents.DisplaySettingsChanged += OnDisplaysChanged;
    }

    public void SetActive(bool active)
    {
        if (active == _active) return;
        _active = active;
        if (active)
        {
            _startedAt = DateTime.Now;
            _startSound.Play();
            try { _mic = new AudioControl.MicSpectrum(BarCount); }
            catch (Exception ex) { _mic = null; Log.Info($"Wispr EQ: mic capture unavailable ({ex.Message})"); }
            _tick.Start();
            _refresh.Start();
            _animate.Start();
            ShowBadges();
        }
        else
        {
            _tick.Stop();
            _refresh.Stop();
            _animate.Stop();
            CloseBadges();
            _mic?.Dispose();
            _mic = null;
            _bands = Silent;
        }
    }

    /// <summary>Pulls fresh mic bands and repaints the badges.</summary>
    private void Animate()
    {
        _bands = _mic?.Read() ?? Silent;
        foreach (var b in _badges) b.Invalidate();
    }

    private void OnDisplaysChanged(object? sender, EventArgs e)
    {
        if (!_active) return;
        CloseBadges();
        ShowBadges();
    }

    private void ShowBadges()
    {
        foreach (var screen in Screen.AllScreens)
        {
            var badge = new TaskbarBadge(screen, () => _bands);
            _badges.Add(badge);
            badge.ShowBadge(Elapsed());
        }
    }

    private void RefreshBadges()
    {
        foreach (var b in _badges) b.Update(Elapsed());
    }

    private void CloseBadges()
    {
        foreach (var b in _badges) b.Dispose();
        _badges.Clear();
    }

    private string Elapsed()
    {
        var t = DateTime.Now - _startedAt;
        return $"{(int)t.TotalMinutes}:{t.Seconds:00}";
    }

    public void Dispose()
    {
        SystemEvents.DisplaySettingsChanged -= OnDisplaysChanged;
        _tick.Dispose();
        _refresh.Dispose();
        _animate.Dispose();
        CloseBadges();
        _mic?.Dispose();
        _startSound.Dispose();
        _tickSound.Dispose();
    }

    /// <summary>Builds a 16-bit mono WAV of back-to-back sine tones with short fades.</summary>
    private static MemoryStream Tone((int Hz, int Ms)[] notes, double volume)
    {
        const int rate = 44100;
        var samples = new List<short>();
        foreach (var (hz, ms) in notes)
        {
            var n = rate * ms / 1000;
            var fade = Math.Min(n / 4, rate * 8 / 1000);
            for (var i = 0; i < n; i++)
            {
                var env = Math.Min(1.0, Math.Min(i, n - 1 - i) / (double)Math.Max(1, fade));
                samples.Add((short)(Math.Sin(2 * Math.PI * hz * i / rate) * env * volume * short.MaxValue));
            }
        }

        var ms2 = new MemoryStream();
        using (var w = new BinaryWriter(ms2, System.Text.Encoding.ASCII, leaveOpen: true))
        {
            var dataBytes = samples.Count * 2;
            w.Write("RIFF"u8); w.Write(36 + dataBytes); w.Write("WAVE"u8);
            w.Write("fmt "u8); w.Write(16); w.Write((short)1); w.Write((short)1);
            w.Write(rate); w.Write(rate * 2); w.Write((short)2); w.Write((short)16);
            w.Write("data"u8); w.Write(dataBytes);
            foreach (var s in samples) w.Write(s);
        }
        ms2.Position = 0;
        return ms2;
    }

    /// <summary>
    /// A click-through pill pinned to the left end of one monitor's taskbar
    /// (or the bottom-left corner when that monitor has no visible taskbar).
    /// </summary>
    private sealed class TaskbarBadge : Form
    {
        private readonly Screen _screen;
        private readonly Func<float[]> _bands;
        private string _text = "";

        public TaskbarBadge(Screen screen, Func<float[]> bands)
        {
            _screen = screen;
            _bands = bands;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            BackColor = Color.FromArgb(28, 30, 36);
            Font = new Font("Segoe UI Semibold", 9f);
            DoubleBuffered = true;
        }

        protected override bool ShowWithoutActivation => true;

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                // WS_EX_TOPMOST | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE
                cp.ExStyle |= 0x8 | 0x20 | 0x80 | 0x8000000;
                return cp;
            }
        }

        public void ShowBadge(string elapsed)
        {
            _text = elapsed;
            Show();
            Place();
        }

        public void Update(string elapsed)
        {
            _text = elapsed;
            Place();
            Invalidate();
        }

        /// <summary>Sizes and positions the pill, and re-asserts topmost so it
        /// stays above the taskbar after the taskbar is clicked.</summary>
        private void Place()
        {
            var scale = DeviceDpi / 96f;
            var w = (int)(206 * scale);
            var h = (int)(30 * scale);
            var b = _screen.Bounds;
            var wa = _screen.WorkingArea;
            var barHeight = b.Bottom - wa.Bottom;
            var margin = (int)(8 * scale);
            var x = b.Left + margin;
            var y = barHeight >= h
                ? wa.Bottom + (barHeight - h) / 2
                : b.Bottom - h - margin;
            SetWindowPos(Handle, HwndTopmost, x, y, w, h, SwpNoActivate | SwpShowWindow);
            using var path = Pill(new Rectangle(0, 0, w, h));
            Region = new Region(path);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            var scale = DeviceDpi / 96f;
            var dot = (int)(9 * scale);
            var pad = (int)(12 * scale);
            using (var red = new SolidBrush(Color.FromArgb(255, 72, 72)))
                g.FillEllipse(red, pad, (Height - dot) / 2, dot, dot);
            var textRect = new Rectangle(pad + dot + (int)(8 * scale), 0, Width, Height);
            TextRenderer.DrawText(g, $"Wispr  {_text}", Font, textRect, Color.FromArgb(245, 246, 250),
                TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.NoPadding);
            DrawEqualizer(g, scale, pad);
        }

        /// <summary>Voice-EQ bars at the right end of the pill: one per mic
        /// frequency band, low pitch on the left, high on the right.</summary>
        private void DrawEqualizer(Graphics g, float scale, int rightPad)
        {
            var bands = _bands();
            var barW = Math.Max(2, (int)(3 * scale));
            var gap = Math.Max(2, (int)(2.5f * scale));
            var maxH = Height * 0.56f;
            var minH = Math.Max(2f, 3 * scale);
            var x = Width - rightPad - bands.Length * barW - (bands.Length - 1) * gap;
            using var brush = new SolidBrush(Color.FromArgb(230, 120, 200, 255));
            for (var i = 0; i < bands.Length; i++)
            {
                var h = minH + Math.Clamp(bands[i], 0, 1) * (maxH - minH);
                var rect = new RectangleF(x + i * (barW + gap), (Height - h) / 2f, barW, h);
                using var bar = new GraphicsPath();
                var rad = barW;
                bar.AddArc(rect.X, rect.Y, rad, rad, 180, 180);
                bar.AddArc(rect.X, rect.Bottom - rad, rad, rad, 0, 180);
                bar.CloseFigure();
                g.FillPath(brush, bar);
            }
        }

        private static GraphicsPath Pill(Rectangle r)
        {
            var path = new GraphicsPath();
            var d = r.Height;
            path.AddArc(r.X, r.Y, d, d, 90, 180);
            path.AddArc(r.Right - d, r.Y, d, d, 270, 180);
            path.CloseFigure();
            return path;
        }

        private static readonly IntPtr HwndTopmost = new(-1);
        private const uint SwpNoActivate = 0x10;
        private const uint SwpShowWindow = 0x40;

        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
    }
}

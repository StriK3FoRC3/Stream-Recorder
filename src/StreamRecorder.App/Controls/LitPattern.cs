using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using StreamRecorder.App.Services;

namespace StreamRecorder.App.Controls;

/// <summary>
/// The lit "bubble" pattern behind the face of an active control: a few round soft drops (a metaball field) in Color 1 to Color 2.
/// It is a port of OVR Space Control's LitPattern (same seeds, drop layout, kernel, threshold search, soft edge, tone curve, colour table,
/// wander and breathe waves). A still pattern is drawn at full size (as OVR does at time 0); a moving one is drawn small
/// (1/4 of the size, as OVR does) and scaled up smoothly.
///
/// Cost rules:
///  - An instance allocates nothing until it is loaded, visible, has a size and its window is not minimized. It lets everything go again when that stops.
///  - Animation is optional (<see cref="Animated"/>, off by default). Off: the pattern is rendered once as a still image (time 0), again only when
///    the size, the accent colours or the dimming change. There is no clock, no timer and no render subscription then.
///  - On: one DispatcherTimer (15 steps per second, OVR's 66 ms step) draws only the instances that are visible; it stops when none is.
/// </summary>
public sealed class LitPattern : FrameworkElement
{
    /// <summary>How much of the pattern is blended toward <see cref="DimColor"/>, 0 to 1 (for faces that carry text and controls).</summary>
    public static readonly DependencyProperty DimProperty = DependencyProperty.Register(
        nameof(Dim), typeof(double), typeof(LitPattern), new PropertyMetadata(0.0, (d, _) => ((LitPattern)d).OnLookChanged()));

    public static readonly DependencyProperty DimColorProperty = DependencyProperty.Register(
        nameof(DimColor), typeof(Color), typeof(LitPattern), new PropertyMetadata(Colors.Black, (d, _) => ((LitPattern)d).OnLookChanged()));

    /// <summary>Corner radius of the clip, the same as the face behind it.</summary>
    public static readonly DependencyProperty RadiusProperty = DependencyProperty.Register(
        nameof(Radius), typeof(double), typeof(LitPattern), new PropertyMetadata(0.0, (d, _) => ((LitPattern)d).UpdateClip()));

    /// <summary>Text the seed comes from (OVR seeds by the label of a tile). Without it each instance gets its own seed.</summary>
    public static readonly DependencyProperty PatternKeyProperty = DependencyProperty.Register(
        nameof(PatternKey), typeof(string), typeof(LitPattern), new PropertyMetadata(null, (d, _) => ((LitPattern)d).OnSeedChanged()));

    public double Dim { get => (double)GetValue(DimProperty); set => SetValue(DimProperty, value); }
    public Color DimColor { get => (Color)GetValue(DimColorProperty); set => SetValue(DimColorProperty, value); }
    public double Radius { get => (double)GetValue(RadiusProperty); set => SetValue(RadiusProperty, value); }
    public string? PatternKey { get => (string?)GetValue(PatternKeyProperty); set => SetValue(PatternKeyProperty, value); }

    // ---- OVR constants ----

    private const int Reduction = 4;            // moving (and here also still) maps are computed at 1/4 size per axis
    private const int MinReducedSide = 16;     // reduce only when the smaller side has at least this many pixels
    private const double Reach = 1.9;          // kernel reach in radii
    private const double EdgeShare = 0.30;     // blur half width = EdgeShare * size
    private const double EdgeFloor = 0.5;      // minimum half width = EdgeFloor * threshold
    private const int HistogramBins = 1024;
    private const int MaxDrops = 4;            // 3 plus the optional extra one
    private const double Tau = Math.PI * 2;
    private const double TimeScale = 1.5;      // OVR: 100 % speed is 1.5 times real time
    private const int StepMs = 100;            // 10 pictures a second (OVR uses 66 ms with a GPU; WPF software rendering costs about 7 ms of CPU per picture here)
    private const int BusyFaces = 4;           // above this many moving faces the step becomes BusyStepMs
    private const int BusyStepMs = 250;        // 4 pictures a second
    private const int ToneCacheLimit = 128;
    private const int ToneCacheBytes = 8 * 1024 * 1024;      // total size of the cached full-size still tone maps
    private const int MaxCachedToneBytes = 1024 * 1024;      // a single map bigger than this is not cached
    private static int s_toneCacheBytes;

    // ---- shared state (UI thread only) ----

    private static int s_instances;
    private static readonly HashSet<LitPattern> s_loaded = new();
    private static readonly List<LitPattern> s_active = [];
    private static bool s_animated;
    private static DispatcherTimer? s_timer;
    private static long s_lastTick;
    private static double s_time;

    // scratch buffers shared by every instance: no allocation per frame
    private static float[] s_field = [];
    private static float[] s_raw = [];
    private static byte[] s_tones = [];
    private static uint[] s_pixels = [];
    private static readonly int[] s_hist = new int[HistogramBins + 1];
    private static readonly Bubble[] s_drops = new Bubble[MaxDrops];
    private static readonly Dictionary<(int Seed, int W, int H), byte[]> s_toneCache = new();

    /// <summary>True while the patterns move. Off by default; set from the "Animated bubbles" setting.</summary>
    public static bool Animated => s_animated;

    /// <summary>Turns the movement on or off at once for every pattern that is shown.</summary>
    public static void SetAnimated(bool on)
    {
        if (s_animated == on) return;
        s_animated = on;
        foreach (var pattern in s_loaded.ToArray()) pattern.UpdateState();
        UpdateTimer();
    }

    /// <summary>The accent colours changed: patterns that are shown are coloured again.</summary>
    public static void ThemeChanged()
    {
        foreach (var pattern in s_loaded.ToArray()) pattern.UpdateState();
    }

    private static void UpdateTimer()
    {
        var needed = s_animated && s_active.Count > 0;
        if (needed)
        {
            s_timer ??= CreateTimer();
            // many faces at once (the Settings page): fewer pictures a second, so the software-rendering cost stays bounded
            var interval = TimeSpan.FromMilliseconds(s_active.Count > BusyFaces ? BusyStepMs : StepMs);
            if (s_timer.Interval != interval) s_timer.Interval = interval;
            if (!s_timer.IsEnabled)
            {
                s_lastTick = Stopwatch.GetTimestamp();
                s_timer.Start();
            }
        }
        else if (s_timer is { IsEnabled: true })
        {
            s_timer.Stop();
        }
    }

    private static DispatcherTimer CreateTimer()
    {
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(StepMs) };
        timer.Tick += (_, _) =>
        {
            var now = Stopwatch.GetTimestamp();
            var elapsed = (now - s_lastTick) / (double)Stopwatch.Frequency;
            s_lastTick = now;
            s_time += Math.Min(elapsed, 0.25) * TimeScale;   // a stalled UI thread must not make the drops jump
            for (var i = 0; i < s_active.Count; i++) s_active[i].RenderMoving(s_time);
        };
        return timer;
    }

    // ---- instance state ----

    private readonly int _number = Interlocked.Increment(ref s_instances);
    private Window? _window;
    private bool _isActive;                 // in s_active (the timer draws it)
    private ImageSource? _image;
    private WriteableBitmap? _writable;     // moving mode
    private int _imageW, _imageH;           // size of the image in pixels
    private uint[]? _lut;
    private int _lutVersion = -1;
    private int _stillVersion = -1;         // palette version of the still image
    private int _stillW, _stillH;
    private bool _stale = true;
    private int _seed;
    private bool _seedKnown;
    private int _seedVariant;

    public LitPattern()
    {
        IsHitTestVisible = false;
        Focusable = false;
        SnapsToDevicePixels = true;
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.Linear);
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        IsVisibleChanged += (_, _) => UpdateState();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        s_loaded.Add(this);
        _window = Window.GetWindow(this);
        if (_window is not null) _window.StateChanged += OnWindowStateChanged;
        UpdateState();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        s_loaded.Remove(this);
        if (_window is not null) _window.StateChanged -= OnWindowStateChanged;
        _window = null;
        Release();
    }

    private void OnWindowStateChanged(object? sender, EventArgs e) => UpdateState();

    protected override Size MeasureOverride(Size availableSize) => new(
        double.IsInfinity(availableSize.Width) ? 0 : availableSize.Width,
        double.IsInfinity(availableSize.Height) ? 0 : availableSize.Height);

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        UpdateClip();
        UpdateState();
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        UpdateState();
    }

    private void UpdateClip()
    {
        if (ActualWidth <= 0 || ActualHeight <= 0)
        {
            Clip = null;
            return;
        }
        var radius = Math.Min(Radius, Math.Min(ActualWidth, ActualHeight) / 2);
        var clip = new RectangleGeometry(new Rect(0, 0, ActualWidth, ActualHeight), radius, radius);
        clip.Freeze();
        Clip = clip;
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        if (_image is { } image) drawingContext.DrawImage(image, new Rect(0, 0, ActualWidth, ActualHeight));
    }

    private void OnLookChanged()
    {
        _lutVersion = -1;
        _stale = true;
        if (IsLoaded) UpdateState();
    }

    private void OnSeedChanged()
    {
        _seedKnown = false;
        _stale = true;
        if (IsLoaded) UpdateState();
    }

    // ---- state: when does this instance hold a picture, and what moves it ----

    /// <summary>True when a picture is worth having right now.</summary>
    private bool CanDraw => IsLoaded && IsVisible && ActualWidth >= 1 && ActualHeight >= 1 && _window is not { WindowState: WindowState.Minimized };

    private void UpdateState()
    {
        if (!CanDraw)
        {
            Release();
            return;
        }

        if (s_animated)
        {
            if (!_isActive)
            {
                _isActive = true;
                s_active.Add(this);
                UpdateTimer();
            }
            RenderMoving(s_time);   // the first picture at once; after that the timer takes over
        }
        else
        {
            if (_isActive)
            {
                _isActive = false;
                s_active.Remove(this);
                UpdateTimer();
            }
            RenderStill();
        }
    }

    /// <summary>Lets the bitmap, the colour table and the timer registration go (inactive, hidden, minimized, unloaded).</summary>
    private void Release()
    {
        if (_isActive)
        {
            _isActive = false;
            s_active.Remove(this);
            UpdateTimer();
        }
        var had = _image is not null;
        _image = null;
        _writable = null;
        _lut = null;
        _lutVersion = -1;
        _imageW = _imageH = 0;
        _stillVersion = -1;
        _stale = true;
        if (had && IsLoaded) InvalidateVisual();   // the retained drawing must not keep the old bitmap alive
    }

    // ---- drawing ----

    private (int W, int H) PixelSize()
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        return (Math.Max(1, (int)Math.Ceiling(ActualWidth * dpi.DpiScaleX)), Math.Max(1, (int)Math.Ceiling(ActualHeight * dpi.DpiScaleY)));
    }

    private int Seed()
    {
        var key = PatternKey ?? ("lit#" + _number);
        var variant = PatternSeed.Variant(key);
        if (!_seedKnown || _seedVariant != variant)
        {
            _seed = PatternSeed.Seed(key, variant);
            _seedVariant = variant;
            _seedKnown = true;
        }
        return _seed;
    }

    /// <summary>OVR LitPattern.Reroll: the key is lit anew, so it gets its next pattern (instant swap). The tone maps of the old seed are dropped.</summary>
    internal void Reroll()
    {
        var oldSeed = Seed();
        PatternSeed.Reroll(PatternKey ?? ("lit#" + _number));
        foreach (var entry in s_toneCache.Where(pair => pair.Key.Seed == oldSeed).ToList())
        {
            s_toneCache.Remove(entry.Key);
            s_toneCacheBytes -= entry.Value.Length;
        }
        OnSeedChanged();
    }

    /// <summary>Still mode: tone map at time 0 (cached per seed and size), coloured into a frozen bitmap. Only when something changed.</summary>
    private void RenderStill()
    {
        var (w, h) = PixelSize();
        var version = ThemeService.Version;
        if (!_stale && _image is not null && _writable is null && _stillW == w && _stillH == h && _stillVersion == version) return;

        _writable = null;
        var seed = Seed();
        // OVR draws the time-0 pattern at full size (never reduced, never scaled); only moving patterns use the 1/4 map.
        int mw = w, mh = h;
        if (!s_toneCache.TryGetValue((seed, w, h), out var tones))
        {
            var span = Tones(seed, w, h, 0, true, out var cw, out var ch);
            tones = span[..(cw * ch)].ToArray();
            if (tones.Length <= MaxCachedToneBytes)   // big faces are cheap to redo and expensive to keep
            {
                if (s_toneCache.Count >= ToneCacheLimit || s_toneCacheBytes + tones.Length > ToneCacheBytes)
                {
                    s_toneCache.Clear();   // OVR clears everything at its limit too
                    s_toneCacheBytes = 0;
                }
                s_toneCache[(seed, w, h)] = tones;
                s_toneCacheBytes += tones.Length;
            }
        }

        EnsureLut();
        var pixels = Pixels(mw * mh);
        var lut = _lut!;
        for (var i = 0; i < mw * mh; i++) pixels[i] = lut[tones[i]];
        var bitmap = BitmapSource.Create(mw, mh, 96, 96, PixelFormats.Pbgra32, null, pixels, mw * 4);
        bitmap.Freeze();
        _image = bitmap;
        _imageW = mw;
        _imageH = mh;
        _stillW = w;
        _stillH = h;
        _stillVersion = version;
        _stale = false;
        InvalidateVisual();
    }

    /// <summary>Moving mode: tone map at the given time into the reused bitmap.</summary>
    private void RenderMoving(double seconds)
    {
        if (!CanDraw) return;
        var (w, h) = PixelSize();
        ReducedSize(w, h, false, out var mw, out var mh);
        if (_writable is null || _imageW != mw || _imageH != mh)
        {
            _writable = new WriteableBitmap(mw, mh, 96, 96, PixelFormats.Pbgra32, null);
            _image = _writable;
            _imageW = mw;
            _imageH = mh;
            InvalidateVisual();
        }
        EnsureLut();
        var tones = Tones(Seed(), w, h, seconds, false, out var cw, out var ch);
        var pixels = Pixels(cw * ch);
        var lut = _lut!;
        for (var i = 0; i < cw * ch; i++) pixels[i] = lut[tones[i]];
        _writable.WritePixels(new Int32Rect(0, 0, cw, ch), pixels, cw * 4, 0);
    }

    private static uint[] Pixels(int count)
    {
        if (s_pixels.Length < count) s_pixels = new uint[count];
        return s_pixels;
    }

    private static void ReducedSize(int w, int h, bool full, out int mw, out int mh)
    {
        var factor = !full && Math.Min(w, h) >= MinReducedSide ? Reduction : 1;
        mw = (w + factor - 1) / factor;
        mh = (h + factor - 1) / factor;
    }

    // ---- colour table: 256 colours from the lit start to the lit end, blended toward the dim colour when the face carries content ----

    private void EnsureLut()
    {
        var version = ThemeService.Version;
        if (_lut is not null && _lutVersion == version) return;
        _lut ??= new uint[256];
        _lutVersion = version;
        var palette = ThemeService.Palette;
        var dim = Math.Clamp(Dim, 0, 1);
        var dimColor = DimColor;
        Color a = palette.LitStart, b = palette.LitEnd;
        for (var i = 0; i < 256; i++)
        {
            var color = Color.FromRgb(Mix(a.R, b.R, i), Mix(a.G, b.G, i), Mix(a.B, b.B, i));
            if (dim > 0) color = ThemeService.Blend(color, dimColor, dim);
            _lut[i] = 0xFF000000u | (uint)(color.R << 16) | (uint)(color.G << 8) | color.B;
        }
    }

    /// <summary>round(a + (b - a) * (i / 255)), kept between a and b (OVR colour table).</summary>
    private static byte Mix(byte a, byte b, int i)
    {
        var v = (int)Math.Round(a + (b - a) * (i / 255f));
        return (byte)Math.Clamp(v, Math.Min(a, b), Math.Max(a, b));
    }

    // ---- OVR LitPattern: seeds are in PatternSeed (FNV-1a of the key with the per-start salt (0 in screenshots), plus the press variant) ----

    // xorshift32 (13, 17, 5); a draw is the low 24 bits of the new state divided by 2^24
    private static double Draw(ref uint s)
    {
        s ^= s << 13;
        s ^= s >> 17;
        s ^= s << 5;
        return (s & 0xFFFFFF) / 16777216.0;
    }

    private struct Bubble
    {
        public double X, Y, R;
    }

    // ---- OVR LitPattern: tone map ----

    /// <summary>
    /// The tone map (one byte per pixel) of the pattern at <paramref name="seconds"/> (0 = still). Returns a scratch buffer
    /// (valid until the next call) of <paramref name="mapW"/> x <paramref name="mapH"/> bytes.
    /// </summary>
    private static Span<byte> Tones(int seed, int w, int h, double seconds, bool full, out int mapW, out int mapH)
    {
        var count = Drops(seed, w, h, out var cover);
        var size = Math.Sqrt((double)w * h);
        if (seconds != 0) Wander(count, seed, seconds, size);

        ReducedSize(w, h, full, out mapW, out mapH);
        double factor = !full && Math.Min(w, h) >= MinReducedSide ? Reduction : 1;
        if (factor > 1)
        {
            for (var i = 0; i < count; i++)
            {
                s_drops[i].X /= factor;
                s_drops[i].Y /= factor;
                s_drops[i].R /= factor;
            }
            size /= factor;
        }
        return ToneMap(count, cover, mapW, mapH, size);
    }

    /// <summary>The drops of a seed and size: a row for wide tiles, a jittered grid otherwise. Returns how many (1 to 4) and the share of the area they cover.</summary>
    private static int Drops(int seed, int w, int h, out double cover)
    {
        uint s;
        unchecked { s = (uint)seed * 2654435761u + 0x9E3779B9u; }
        if (s == 0) s = 0x9E3779B9u;
        for (var i = 0; i < 4; i++) Draw(ref s);

        var wide = w >= h;
        double along = wide ? w : h, across = wide ? h : w;
        var ratio = along / across;
        var count = Math.Clamp((int)Math.Round(ratio * 0.2), 1, 3) + (Draw(ref s) < 0.5 ? 0 : 1);
        cover = 0.42 + 0.13 * Draw(ref s);
        var columns = Math.Clamp((int)Math.Round(Math.Sqrt(count * ratio)), 1, count);
        var rows = (count + columns - 1) / columns;
        var size = Math.Sqrt((double)w * h);

        for (var i = 0; i < count; i++)
        {
            var col = i % columns;
            var row = i / columns;
            var a = (col + (row & 1) * 0.5 + 0.2 + 0.6 * Draw(ref s)) / (columns + (rows > 1 ? 0.5 : 0)) * along;
            double c;
            if (rows == 1) c = across * (i % 2 == 0 ? 0.12 + 0.3 * Draw(ref s) : 0.58 + 0.3 * Draw(ref s));
            else c = (row + 0.2 + 0.6 * Draw(ref s)) / rows * across;
            var radius = size * (0.55 + 0.30 * Draw(ref s));
            s_drops[i] = wide ? new Bubble { X = a, Y = c, R = radius } : new Bubble { X = c, Y = a, R = radius };
        }
        return count;
    }

    /// <summary>Moves the drops on smooth sine paths and lets their radius breathe; every wave is 0 at time 0.</summary>
    private static void Wander(int count, int seed, double t, double size)
    {
        for (var i = 0; i < count; i++)
        {
            uint s;
            unchecked { s = (uint)seed * 2246822519u + (uint)(i + 1) * 3266489917u + 0x27D4EB2Fu; }
            if (s == 0) s = 0x27D4EB2Fu;
            for (var k = 0; k < 4; k++) Draw(ref s);

            var dx = Wave(ref s, t, size * (0.14 + 0.05 * Draw(ref s)), 20 + 12 * Draw(ref s));
            dx += Wave(ref s, t, size * (0.05 + 0.03 * Draw(ref s)), 12 + 8 * Draw(ref s));
            var dy = Wave(ref s, t, size * (0.14 + 0.05 * Draw(ref s)), 20 + 12 * Draw(ref s));
            dy += Wave(ref s, t, size * (0.05 + 0.03 * Draw(ref s)), 12 + 8 * Draw(ref s));
            var breathe = 1 + Wave(ref s, t, 0.05, 28 + 16 * Draw(ref s));

            s_drops[i].X += dx;
            s_drops[i].Y += dy;
            s_drops[i].R *= breathe;
        }
    }

    // The two draws in the caller's argument list come first (amplitude, period), then the phase here.
    private static double Wave(ref uint s, double t, double amplitude, double period)
    {
        var phase = Tau * Draw(ref s);
        return amplitude * (Math.Sin(Tau * t / period + phase) - Math.Sin(phase));
    }

    /// <summary>
    /// Field of the drops, the threshold that makes them cover the wanted share of the area, a soft edge whose width follows the
    /// slope of the field, a spread that uses the full range, and the smoothstep tone.
    /// </summary>
    private static Span<byte> ToneMap(int count, double cover, int w, int h, double size)
    {
        var n = w * h;
        if (s_field.Length < n) { s_field = new float[n]; s_raw = new float[n]; s_tones = new byte[n]; }
        var field = s_field;
        var raw = s_raw;
        var tones = s_tones;
        Array.Clear(field, 0, n);

        // field: every drop adds (1 - q)^3 with q = squared distance over squared reach, at pixel centres
        for (var k = 0; k < count; k++)
        {
            var drop = s_drops[k];
            var reach = drop.R * Reach;
            var reach2 = reach * reach;
            if (reach2 <= 0) continue;
            var x0 = Math.Max(0, (int)Math.Floor(drop.X - reach));
            var x1 = Math.Min(w - 1, (int)Math.Ceiling(drop.X + reach));
            var y0 = Math.Max(0, (int)Math.Floor(drop.Y - reach));
            var y1 = Math.Min(h - 1, (int)Math.Ceiling(drop.Y + reach));
            for (var y = y0; y <= y1; y++)
            {
                var dy = y + 0.5 - drop.Y;
                var row = y * w;
                for (var x = x0; x <= x1; x++)
                {
                    var dx = x + 0.5 - drop.X;
                    var q = (dx * dx + dy * dy) / reach2;
                    if (q >= 1) continue;
                    var v = 1 - q;
                    field[row + x] += (float)(v * v * v);
                }
            }
        }

        var max = 0.001f;
        for (var i = 0; i < n; i++) if (field[i] > max) max = field[i];

        // threshold: the field value above which the wanted share of the pixels lies
        var hist = s_hist;
        Array.Clear(hist, 0, hist.Length);
        for (var i = 0; i < n; i++) hist[Math.Min(HistogramBins, (int)(field[i] / max * HistogramBins))]++;
        var target = (int)(cover * n);
        var above = 0;
        var bin = HistogramBins;
        while (bin > 0 && above + hist[bin] < target)
        {
            above += hist[bin];
            bin--;
        }
        var threshold = Math.Max((float)bin / HistogramBins * max, 0.02f);

        // soft edge: half width follows the slope of the field
        var blur = (float)(EdgeShare * size);
        var floor = (float)(EdgeFloor * threshold);
        float low = float.MaxValue, high = float.MinValue;
        for (var y = 0; y < h; y++)
        {
            var yu = Math.Max(y - 1, 0) * w;
            var yd = Math.Min(y + 1, h - 1) * w;
            var row = y * w;
            for (var x = 0; x < w; x++)
            {
                var gx = (field[row + Math.Min(x + 1, w - 1)] - field[row + Math.Max(x - 1, 0)]) / 2;
                var gy = (field[yd + x] - field[yu + x]) / 2;
                var half = Math.Max(MathF.Sqrt(gx * gx + gy * gy) * blur, floor);
                var value = Math.Clamp((field[row + x] - (threshold - half)) / (2 * half), 0f, 1f);
                raw[row + x] = value;
                if (value < low) low = value;
                if (value > high) high = value;
            }
        }

        // spread: use the full range, then the smoothstep tone
        var margin = Math.Min(0.5f - low, high - 0.5f);
        var spread = margin >= 0.5f ? 1f : 0.5f / Math.Max(margin, 0.05f);
        for (var i = 0; i < n; i++)
        {
            var t = Math.Clamp(0.5f + (raw[i] - 0.5f) * spread, 0f, 1f);
            tones[i] = (byte)MathF.Round(t * t * (3 - 2 * t) * 255f);
        }
        return tones.AsSpan(0, n);
    }
}

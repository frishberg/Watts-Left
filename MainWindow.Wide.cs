using System.Globalization;
using System.Numerics;
using System.Text;
using Microsoft.UI.Composition;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.Graphics;
using ShapePath = Microsoft.UI.Xaml.Shapes.Path;

namespace BatteryChecker;

/// <summary>
/// The screen-filling view. The little window is a glance; this is the same readout with room to breathe: a huge
/// charge, IN / OUT / NET as cards, the details as tiles, and four big charts. The compact view is untouched and is
/// still what the app opens as. A button in the title bar (or F11) grows the window to fill the screen and back.
///
/// The change is a hand-off, not a stretch: the window grows (or shrinks) on its own curve while the content of the
/// view being left fades out and the content of the view being entered rises in, one piece after another, once the
/// window is nearly its final size, so nothing is ever laid out half-way between the two.
/// </summary>
public sealed partial class MainWindow
{
    private bool _expanded;               // the screen-filling layout is showing
    private bool _resizing;               // the window is moving between the two
    private bool _wideBusy;               // a graphs or stats toggle is animating in the big view
    private RectInt32 _compactRect;       // where the small window was, to go back to
    private int _compactClientHeight;
    private string? _lastState;           // the state line as Show() last built it, for the wide copy
    private bool _lastCharging;
    private string? _wideState;

    private sealed record ChartKit(Canvas Chart, Rectangle Hair, TextBlock Scale, Polyline Line, Polygon? Area, TextBlock Stats);
    private ChartKit[] _compactKits = [];

    /// <summary>One chart of the big view: the shapes it is drawn with, how to read a sample for it, and what it is showing right now.</summary>
    private sealed class WideChart
    {
        public required Canvas Chart; public required ShapePath Grid, Area, Line;
        public required Ellipse Halo, Dot, HoverDot; public required Rectangle Hair;
        public required TextBlock YTop, Value, Span, Stats, Empty;
        public required Func<(DateTime At, double Percent, double Watts, double Volts, double Draw), double?> Pick;
        public required Func<double, string> Format;
        public required string Unit, StatFormat;
        public bool DropZeros;                         // watts charts leave the zeros out of low / average / high (time on battery, time unplugged)
        public string Live = "—", SpanText = "";
        public bool Hovering;
        public readonly List<(double X, double Y, DateTime At, double V)> Pts = new();
    }
    private WideChart[] _wide = [];

    /// <summary>The bar the little guy dances on: the charge bar of whichever view is showing.</summary>
    private Border Bar => _expanded ? WBarTrack : BarTrack;

    private UIElement[] WideItems => [WPercentBlock, WBarTrack, WInCard, WOutCard, WNetCard, WDetails, WChargeBox, WInBox, WOutBox, WVoltsBox];
    private UIElement[] WideBoxes => [WChargeBox, WInBox, WOutBox, WVoltsBox];

    private CompositionEasingFunction? _glide;
    private CompositionEasingFunction Glide => _glide ??= Compositor.CreateCubicBezierEasingFunction(new Vector2(0.22f, 1f), new Vector2(0.36f, 1f));

    private void InitWide()
    {
        _compactKits =
        [
            new(ChargeChart, ChargeHair, ChargeSpan, ChargeLine, ChargeArea, ChargeStats),
            new(InChart, InHair, InScale, InLine, InArea, InStats),
            new(OutChart, OutHair, OutScale, OutLine, OutArea, OutStats),
            new(VoltsChart, VoltsHair, VoltsScale, VoltsLine, null, VoltsStats),
        ];
        _wide =
        [
            new WideChart { Chart = WChargeChart, Grid = WChargeGrid, Area = WChargeArea, Line = WChargeLine, Halo = WChargeHalo, Dot = WChargeDot, HoverDot = WChargeHoverDot, Hair = WChargeHair,
                YTop = WChargeYTop, Value = WChargeValue, Span = WChargeSpan, Stats = WChargeStats, Empty = WChargeEmpty,
                Pick = s => s.Percent, Format = v => $"{v:0}%", Unit = "%", StatFormat = "0" },
            new WideChart { Chart = WInChart, Grid = WInGrid, Area = WInArea, Line = WInLine, Halo = WInHalo, Dot = WInDot, HoverDot = WInHoverDot, Hair = WInHair,
                YTop = WInYTop, Value = WInValue, Span = WInSpan, Stats = WInStats, Empty = WInEmpty,
                Pick = s => Math.Max(0, s.Draw + s.Watts), Format = v => $"{v:0.0} W", Unit = "W", StatFormat = "0.0", DropZeros = true },
            new WideChart { Chart = WOutChart, Grid = WOutGrid, Area = WOutArea, Line = WOutLine, Halo = WOutHalo, Dot = WOutDot, HoverDot = WOutHoverDot, Hair = WOutHair,
                YTop = WOutYTop, Value = WOutValue, Span = WOutSpan, Stats = WOutStats, Empty = WOutEmpty,
                Pick = s => Math.Max(0, s.Draw), Format = v => $"{v:0.0} W", Unit = "W", StatFormat = "0.0", DropZeros = true },
            new WideChart { Chart = WVoltsChart, Grid = WVoltsGrid, Area = WVoltsArea, Line = WVoltsLine, Halo = WVoltsHalo, Dot = WVoltsDot, HoverDot = WVoltsHoverDot, Hair = WVoltsHair,
                YTop = WVoltsYTop, Value = WVoltsValue, Span = WVoltsSpan, Stats = WVoltsStats, Empty = WVoltsEmpty,
                Pick = s => s.Volts > 0 ? s.Volts : null, Format = v => $"{v:0.00} V", Unit = "V", StatFormat = "0.00" },
        ];

        CaptionButton(ExpandButton, ExpandDisc, ToggleExpanded);

        // plain-words cards on the same things as the small view
        _cards.Attach(WPercentBlock, CardPercent);
        _cards.Attach(WStateRow, CardTime);
        _cards.Attach(WInCard, CardIn);
        _cards.Attach(WOutCard, CardOut);
        _cards.Attach(WNetCard, CardNet);
        _cards.Attach(WStoredTile, CardStored);
        _cards.Attach(WVoltageTile, CardVoltage);
        _cards.Attach(WHealthTile, CardHealth);

        // the wide charge bar glides like the small one
        var barVisual = ElementCompositionPreview.GetElementVisual(WBarFill);
        var glide = Compositor.CreateVector3KeyFrameAnimation();
        glide.Target = "Scale";
        glide.InsertExpressionKeyFrame(1f, "this.FinalValue", Enter);
        glide.Duration = TimeSpan.FromMilliseconds(400);
        var implicitAnimations = Compositor.CreateImplicitAnimationCollection();
        implicitAnimations["Scale"] = glide;
        barVisual.ImplicitAnimations = implicitAnimations;
        barVisual.Scale = new Vector3(0, 1, 1);

        foreach (var e in WideItems.Append(WidePage).Append(WPercentText).Append(WStateRow).Append(CompactPage).Append(WideLeft).Concat(_wide.Select(c => (UIElement)c.Stats)))
            ElementCompositionPreview.SetIsTranslationEnabled(e, true);

        // hovering a chart scrubs it: the big number becomes the value under the pointer and the corner shows its time
        foreach (var c in _wide)
        {
            var chart = c;
            chart.Chart.PointerMoved += (_, e) =>
            {
                if (chart.Pts.Count == 0) return;
                double x = e.GetCurrentPoint(chart.Chart).Position.X;
                var best = chart.Pts[0];
                foreach (var p in chart.Pts) if (Math.Abs(p.X - x) < Math.Abs(best.X - x)) best = p;
                Canvas.SetLeft(chart.Hair, best.X - 0.5);
                Canvas.SetLeft(chart.HoverDot, best.X - 6); Canvas.SetTop(chart.HoverDot, best.Y - 6);
                chart.Hair.Opacity = 0.35; chart.HoverDot.Opacity = 1;
                chart.Value.Text = chart.Format(best.V);
                chart.Span.Text = best.At.ToLocalTime().ToString("t");
                chart.Hovering = true;
            };
            chart.Chart.PointerExited += (_, _) =>
            {
                chart.Hair.Opacity = 0; chart.HoverDot.Opacity = 0;
                chart.Hovering = false;
                chart.Value.Text = chart.Live;
                chart.Span.Text = chart.SpanText;
            };
        }

        // sizes follow the window: type grows with the room, charts are redrawn to their new shape (once per layout)
        bool drawQueued = false;
        void Redraw()
        {
            if (drawQueued || !_expanded) return;
            drawQueued = true;
            DispatcherQueue.TryEnqueue(() => { drawQueued = false; if (_expanded) DrawWide(); });
        }
        WidePage.SizeChanged += (_, _) => ApplyWideSizes();
        foreach (var c in _wide)
        {
            var chart = c;
            chart.Chart.SizeChanged += (_, e) => { chart.Hair.Height = e.NewSize.Height; Redraw(); };
        }
    }

    /// <summary>Type that scales with the room. Everything else in the wide view is fluid (stars and fills).</summary>
    private void ApplyWideSizes()
    {
        double h = WidePage.ActualHeight, leftW = LeftColumnWidth();
        if (h <= 0 || leftW <= 0) return;
        double pct = Math.Clamp(Math.Min(h * 0.25, leftW / 2.5), 96, 280);
        WPercentText.FontSize = pct;
        WPercentText.Margin = new Thickness(-pct * 0.035, 0, 0, -pct * 0.08);
        WStateText.FontSize = Math.Clamp(pct * 0.13, 17, 28);
        double col = (leftW - 28) / 3;
        double num = Math.Clamp(Math.Min((col - 44) / 3.9, h * 0.075), 22, 64);
        WInText.FontSize = WOutText.FontSize = WNetText.FontSize = num;
        double detail = Math.Clamp(num * 0.36, 14, 22);
        WStoredText.FontSize = WVoltageText.FontSize = WHealthText.FontSize = detail;
        WBarTrack.Height = Math.Clamp(h * 0.014, 8, 16);
        WBarTrack.CornerRadius = new CornerRadius(WBarTrack.Height / 2);
        WBarFill.RadiusX = WBarFill.RadiusY = WBarTrack.Height / 2;
        WStateText.Inlines.Clear();
        _wideState = null;   // rebuilt at the new size by MirrorWide
        MirrorWide();
    }

    /// <summary>How wide the left column is when the charts are beside it (and kept when they are away, so nothing resizes).</summary>
    private double LeftColumnWidth() => Math.Max(300, (Root.ActualWidth - 88 - 36) * 5 / 12);

    /// <summary>
    /// Show() keeps the small view's text current whether or not it is on screen; the wide view copies it. Same words,
    /// same numbers, same bright-or-faint, so the two views can never disagree.
    /// </summary>
    private void MirrorWide()
    {
        WPercentText.Text = PercentText.Text;
        WInText.Text = InText.Text; WInText.Foreground = InText.Foreground; WInSub.Text = InSub.Text;
        WOutText.Text = OutText.Text; WOutText.Foreground = OutText.Foreground; WOutSub.Text = OutSub.Text;
        WNetText.Text = NetText.Text; WNetText.Foreground = NetText.Foreground; WNetSub.Text = NetSub.Text;
        WStoredText.Text = StoredText.Text;
        WVoltageText.Text = VoltageText.Text;
        WHealthText.Text = HealthText.Text;
        // the big number on each chart is the live one, unless you are scrubbing that chart
        string[] live = [PercentText.Text, InText.Text, OutText.Text, VoltageText.Text];
        for (int i = 0; i < _wide.Length; i++)
        {
            _wide[i].Live = live[i];
            if (!_wide[i].Hovering) _wide[i].Value.Text = live[i];
        }
        if (_lastState is { } state && state != _wideState)
        {
            _wideState = state;
            int dot = state.IndexOf(" · ");
            WStateText.Inlines.Clear();
            WStateText.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = dot < 0 ? state : state[..dot] });
            if (_lastCharging)
                WStateText.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = "  ", FontFamily = BoltFont, FontSize = WStateText.FontSize * 0.8 });
            if (dot >= 0)
                WStateText.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = " " + state[(dot + 1)..] });
        }
        if (_reading is { } r)
            ElementCompositionPreview.GetElementVisual(WBarFill).Scale = new Vector3((float)(r.Percent / 100), 1, 1);
    }

    // ------------------------------------------------------------ the charts

    private static string F(double v) => v.ToString("0.#", CultureInfo.InvariantCulture);

    /// <summary>
    /// A smooth curve through the points that can never loop back or overshoot: a monotone cubic (Fritsch-Carlson), whose
    /// handles stay inside each segment's own time span. The points must run strictly left to right.
    /// </summary>
    private static string Curve(List<(double X, double Y)> p)
    {
        var sb = new StringBuilder();
        sb.Append('M').Append(F(p[0].X)).Append(',').Append(F(p[0].Y));
        int n = p.Count;
        if (n == 1) return sb.ToString();
        var d = new double[n - 1]; var m = new double[n];
        for (int i = 0; i < n - 1; i++) d[i] = (p[i + 1].Y - p[i].Y) / (p[i + 1].X - p[i].X);
        m[0] = d[0]; m[n - 1] = d[n - 2];
        for (int i = 1; i < n - 1; i++) m[i] = d[i - 1] * d[i] <= 0 ? 0 : (d[i - 1] + d[i]) / 2;
        for (int i = 0; i < n - 1; i++)
        {
            if (d[i] == 0) { m[i] = 0; m[i + 1] = 0; continue; }
            double al = m[i] / d[i], be = m[i + 1] / d[i], h = al * al + be * be;
            if (h > 9) { double t = 3 / Math.Sqrt(h); m[i] = t * al * d[i]; m[i + 1] = t * be * d[i]; }
        }
        for (int i = 0; i < n - 1; i++)
        {
            double dx = (p[i + 1].X - p[i].X) / 3;
            sb.Append(" C").Append(F(p[i].X + dx)).Append(',').Append(F(p[i].Y + m[i] * dx))
              .Append(' ').Append(F(p[i + 1].X - dx)).Append(',').Append(F(p[i + 1].Y - m[i + 1] * dx))
              .Append(' ').Append(F(p[i + 1].X)).Append(',').Append(F(p[i + 1].Y));
        }
        return sb.ToString();
    }

    /// <summary>A centred moving average over about 1 point in 70 (so a full half hour is smoothed over 5 readings, a short history not at all).</summary>
    private static double[] SmoothForDisplay(double[] v)
    {
        int radius = Math.Clamp(v.Length / 140, 0, 3);
        if (radius == 0) return v;
        var o = new double[v.Length];
        for (int i = 0; i < v.Length; i++)
        {
            int r = Math.Min(radius, Math.Min(i, v.Length - 1 - i));   // narrower near the ends; none at the very end
            double sum = 0;
            for (int k = i - r; k <= i + r; k++) sum += v[k];
            o[i] = sum / (2 * r + 1);
        }
        return o;
    }

    private static Microsoft.UI.Xaml.Media.Geometry Geo(string data) =>
        (Microsoft.UI.Xaml.Media.Geometry)Microsoft.UI.Xaml.Markup.XamlBindingHelper.ConvertValue(typeof(Microsoft.UI.Xaml.Media.Geometry), data);

    /// <summary>
    /// The four big charts. Each is its own scale: charge 0 to 100, the watts charts from zero to the next ten above their
    /// peak, voltage hugging its data in half-volt steps. The line is a smooth curve with a faint grid behind it, a
    /// pulsing dot where it is now, labels at the top and bottom of the scale, and a calm note until there is data to draw.
    /// </summary>
    private void DrawWide()
    {
        var now = DateTime.UtcNow;
        for (int idx = 0; idx < _wide.Length; idx++)
        {
            var c = _wide[idx];
            double w = c.Chart.ActualWidth, h = c.Chart.ActualHeight;
            if (w < 40 || h < 60) continue;
            // the readings inside the window, oldest first, one per instant
            var series = new List<(DateTime At, double V)>();
            foreach (var s in _history.OrderBy(x => x.At))
            {
                if (now - s.At > HistorySpan || c.Pick(s) is not { } v) continue;
                if (series.Count > 0 && s.At <= series[^1].At) series[^1] = (series[^1].At, v); else series.Add((s.At, v));
            }
            c.Pts.Clear();
            if (series.Count < 2)
            {
                c.Empty.Visibility = Visibility.Visible;
                c.Line.Data = null; c.Area.Data = null; c.Grid.Data = null;
                c.Dot.Visibility = Visibility.Collapsed; c.Halo.Visibility = Visibility.Collapsed;
                c.YTop.Text = c.Stats.Text = c.SpanText = "";
                if (!c.Hovering) c.Span.Text = "";
                continue;
            }
            c.Empty.Visibility = Visibility.Collapsed;
            c.Dot.Visibility = Visibility.Visible; c.Halo.Visibility = Visibility.Visible;
            c.Dot.Opacity = 1;

            double lo, hi; string hiText;
            switch (idx)
            {
                case 0: lo = 0; hi = 100; hiText = "100%"; break;
                case 3:
                    lo = Math.Floor(series.Min(x => x.V) * 2) / 2; hi = Math.Ceiling(series.Max(x => x.V) * 2) / 2;
                    if (hi - lo < 0.5) hi = lo + 0.5;
                    hiText = $"{hi:0.0} V"; break;
                default:
                    lo = 0; hi = Math.Ceiling(Math.Max(5, series.Max(x => x.V)) / 10) * 10; hiText = $"{hi:0} W"; break;
            }

            // The plot: room above for the top label and a little on the right for the dot. The bottom of the scale sits just
            // above the card's bottom edge (so the line is never cut in half there) and the fill runs on down to the edge itself.
            double top = 30, bottom = h - 12, xr = w - 14;
            // The newest reading is always the right-hand end of the line (and the dot); the oldest sits where its age puts it.
            var newest = series[^1].At;
            double span = Math.Clamp((newest - series[0].At).TotalSeconds, 10, HistorySpan.TotalSeconds);
            double X(DateTime at) => Math.Clamp(xr - (newest - at).TotalSeconds / span * xr, 0, xr);
            double Y(double v) => bottom - (v - lo) / (hi - lo) * (bottom - top);

            // What is drawn is the readings, gently smoothed (narrowing to nothing at the very end, so the newest is the real
            // one); what you see on hover is the real reading. The curve itself is fed one averaged point per ~3 px, which is
            // all a line this size can show, and which keeps it a clean left-to-right stroke whatever the sampling was.
            double[] drawn = SmoothForDisplay(series.Select(x => x.V).ToArray());
            var pts = new List<(double X, double Y)>();
            double sx = 0, sy = 0; int cnt = 0, bucket = -1;
            void Flush() { if (cnt > 0) pts.Add((sx / cnt, sy / cnt)); sx = sy = 0; cnt = 0; }
            for (int i = 0; i < series.Count - 1; i++)
            {
                double px = X(series[i].At); int bk = (int)(px / 3);
                if (bk != bucket) { Flush(); bucket = bk; }
                sx += px; sy += Y(drawn[i]); cnt++;
            }
            Flush();
            double lx = X(series[^1].At);
            while (pts.Count > 0 && pts[^1].X > lx - 2) pts.RemoveAt(pts.Count - 1);   // the real newest reading owns the end
            pts.Add((lx, Y(drawn[^1])));
            for (int i = 0; i < series.Count; i++) c.Pts.Add((X(series[i].At), Y(drawn[i]), series[i].At, series[i].V));

            string line = Curve(pts);
            c.Line.Data = Geo(line);
            // the fill runs down to the inset's bottom edge; where it meets the left corner it follows the inset's curve (radius 12)
            double x0 = pts[0].X, rc = x0 <= 0.5 ? 12 : 0;
            c.Area.Data = Geo(line + $" L{F(pts[^1].X)},{F(h)} L{F(x0 + rc)},{F(h)}" + (rc > 0 ? $" Q{F(x0)},{F(h)} {F(x0)},{F(h - rc)}" : "") + " Z");
            c.Grid.Data = Geo($"M0,{F(top)} L{F(w)},{F(top)} M0,{F((top + bottom) / 2)} L{F(w)},{F((top + bottom) / 2)}");
            c.YTop.Text = hiText;
            Canvas.SetTop(c.YTop, top - 22);
            var last = pts[^1];
            Canvas.SetLeft(c.Dot, last.X - 4.5); Canvas.SetTop(c.Dot, last.Y - 4.5);
            Canvas.SetLeft(c.Halo, last.X - 11); Canvas.SetTop(c.Halo, last.Y - 11);

            double minutes = (now - series[0].At).TotalMinutes;
            c.SpanText = minutes < 1.5 ? "last minute" : $"last {Math.Round(minutes):0} min";
            if (!c.Hovering) c.Span.Text = c.SpanText;
            var stat = c.DropZeros ? series.Where(x => x.V > 0).Select(x => x.V) : series.Select(x => x.V);
            c.Stats.Text = StatsLine(stat, c.Unit, c.StatFormat);
        }
    }

    /// <summary>The dot where each line is now breathes: a soft ring that swells and fades, once every couple of seconds.</summary>
    private void StartPulses()
    {
        foreach (var c in _wide)
        {
            var v = ElementCompositionPreview.GetElementVisual(c.Halo);
            v.CenterPoint = new Vector3(11, 11, 0);
            var scale = Compositor.CreateVector3KeyFrameAnimation();
            scale.InsertKeyFrame(0f, new Vector3(0.45f, 0.45f, 1));
            scale.InsertKeyFrame(1f, new Vector3(1.5f, 1.5f, 1), Enter);
            scale.Duration = TimeSpan.FromMilliseconds(2400); scale.IterationBehavior = AnimationIterationBehavior.Forever;
            var fade = Compositor.CreateScalarKeyFrameAnimation();
            fade.InsertKeyFrame(0f, 0.9f); fade.InsertKeyFrame(1f, 0f, Enter);
            fade.Duration = TimeSpan.FromMilliseconds(2400); fade.IterationBehavior = AnimationIterationBehavior.Forever;
            v.StartAnimation("Scale", scale); v.StartAnimation("Opacity", fade);
        }
    }

    private void StopPulses()
    {
        foreach (var c in _wide)
        {
            var v = ElementCompositionPreview.GetElementVisual(c.Halo);
            v.StopAnimation("Scale"); v.StopAnimation("Opacity");
        }
    }

    // ------------------------------------------------------------ settings in the big view

    private bool _wideGraphsApplied = true;
    private bool? _wideGraphsWanted;

    /// <summary>Lay the page out for charts on (numbers left, charts right) or off (the numbers alone, centred), with no animation.</summary>
    private void ApplyWideColumns(bool graphs)
    {
        _wideGraphsApplied = graphs;
        double leftW = LeftColumnWidth();
        WidePage.ColumnSpacing = graphs ? 36 : 0;
        WidePage.ColumnDefinitions[0].Width = graphs ? new GridLength(5, GridUnitType.Star) : new GridLength(1, GridUnitType.Star);
        WidePage.ColumnDefinitions[1].Width = graphs ? new GridLength(7, GridUnitType.Star) : new GridLength(0);
        WideLeft.HorizontalAlignment = graphs ? HorizontalAlignment.Stretch : HorizontalAlignment.Center;
        WideLeft.Width = graphs ? double.NaN : leftW;   // the same width either way, so the type never changes size
        WideCharts.Visibility = graphs ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// Hiding the charts: they sink away one after another while the numbers glide to the middle; showing them is the same
    /// move in reverse. The layout changes at once and the column is moved back to where it was, then eased across, so it
    /// slides instead of jumping.
    /// </summary>
    private async Task WideGraphsAsync(bool on)
    {
        if (_wideBusy) { _wideGraphsWanted = on; return; }
        if (on == _wideGraphsApplied) return;
        _wideBusy = true;
        try
        {
            ReleaseDancer();
            var boxes = WideBoxes;
            if (!on)
            {
                for (int i = 0; i < boxes.Length; i++) Sink(boxes[i], i * 45);
                await Task.Delay(150);
                FlipLeft(() => ApplyWideColumns(false), 640);
                await Task.Delay(660);
            }
            else
            {
                foreach (var b in boxes) ElementCompositionPreview.GetElementVisual(b).Opacity = 0;
                FlipLeft(() => ApplyWideColumns(true), 640);
                DrawWide();
                for (int i = 0; i < boxes.Length; i++) Rise(boxes[i], 200 + i * 70);
                await Task.Delay(900);
            }
            SeatDancer();
        }
        finally
        {
            _wideBusy = false;
            if (_wideGraphsWanted is { } next) { _wideGraphsWanted = null; _ = WideGraphsAsync(next); }
        }
    }

    /// <summary>The "low · avg · high" lines under the charts fade and drift in or out. Their room is always kept, so nothing else moves.</summary>
    private Task WideStatsAsync(bool on) =>
        Task.WhenAll(_wide.Select(c => PlayOn(ElementCompositionPreview.GetElementVisual(c.Stats), 280,
            ("Opacity", on ? 0f : 1f, on ? 1f : 0f), ("Translation.Y", on ? 6f : 0f, on ? 0f : 6f))));

    /// <summary>Make a layout change to the left column and ease it from where it was to where it is now.</summary>
    private void FlipLeft(Action change, int ms)
    {
        double Left() => WideLeft.TransformToVisual(WidePage).TransformPoint(new Windows.Foundation.Point(0, 0)).X;
        double before = Left();
        change();
        WidePage.UpdateLayout();
        double after = Left();
        var v = ElementCompositionPreview.GetElementVisual(WideLeft);
        v.StopAnimation("Translation.X");
        v.Properties.InsertVector3("Translation", new Vector3((float)(before - after), 0, 0));
        var a = Compositor.CreateScalarKeyFrameAnimation();
        a.InsertKeyFrame(1f, 0f, Glide);
        a.Duration = TimeSpan.FromMilliseconds(ms);
        v.StartAnimation("Translation.X", a);
    }

    // ------------------------------------------------------------ the change

    private OverlappedPresenter? _overlapped;

    /// <summary>
    /// A click on the big/small button, or on closing the settings, always wins: if he was mid-fall, mid-climb or on his way
    /// home, that stops where it is. If the toggle was off he is gone; if it was on he is seated on the bar again afterwards.
    /// </summary>
    private void SettleDancer()
    {
        if (_held) return;
        if (!(Busy || _exiting || _pendingParty is not null)) return;
        _sequence?.Cancel(); _sequence = null;
        _dancing = false; _onGround = false; _climbing = false; _exiting = false;
        HideLadder();
        bool want = _pendingParty ?? Settings.PartyMode;
        _pendingParty = null;
        Settings.PartyMode = want;
        if (!want) { Dancer.Visibility = Visibility.Collapsed; PassthroughFor(); }
    }

    /// <summary>Fix the window's content at a size (in pixels), pinned to the top-left, so resizing the window does not re-lay it out.</summary>
    private void PinRoot(int widthPx, int heightPx)
    {
        double scale = Root.XamlRoot?.RasterizationScale ?? 1;
        Root.HorizontalAlignment = HorizontalAlignment.Left; Root.VerticalAlignment = VerticalAlignment.Top;
        Root.Width = widthPx / scale; Root.Height = heightPx / scale;
        Root.UpdateLayout();
    }

    private void UnpinRoot()
    {
        Root.Width = double.NaN; Root.Height = double.NaN;
        Root.HorizontalAlignment = HorizontalAlignment.Stretch; Root.VerticalAlignment = VerticalAlignment.Stretch;
    }
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool ShowWindow(nint hwnd, int cmd);

    private async void ToggleExpanded()
    {
        if (_resizing || _wideBusy) return;   // only while the last change is still playing (well under a second)
        _resizing = true;
        try
        {
            SettleDancer();   // whatever he was doing stops: this click wins
            if (_expanded) await CollapseAsync(); else await ExpandAsync();
            if (Settings.PartyMode && !Out) SetParty(true, animate: false);   // he was cut off before he got out: he is out now
        }
        catch (Exception ex)
        {
            Log("expand/collapse failed: " + ex.GetType().Name + ": " + ex.Message);
            // land somewhere sane: whichever view is showing stays, the window takes that view's size
            try { SettleWindow(); } catch { }
        }
        finally
        {
            _resizing = false;
            UpdateRegions();
        }
    }

    private async Task ExpandAsync()
    {
        if (_settingsOpen) CloseSettings();
        var pos = AppWindow.Position; var size = AppWindow.Size;
        _compactRect = new RectInt32(pos.X, pos.Y, size.Width, size.Height);
        _compactClientHeight = _heightPx;
        ReleaseDancer();
        UpdateRegions();   // no dragging while it changes

        // Exactly what Chrome's maximize button does: the window keeps its sizing frame and Windows maximizes it,
        // so the system's own smooth maximize animation runs (the window grows to the work area, taskbar stays).
        _overlapped ??= AppWindow.Presenter as OverlappedPresenter;
        if (_overlapped is null) return;
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest).WorkArea;
        PinRoot(area.Width, area.Height);   // the big view is laid out once, at its final size, while the window grows
        ShowWide();
        ElementCompositionPreview.GetElementVisual(WidePage).Opacity = 1;
        _overlapped.IsResizable = true; _overlapped.IsMaximizable = true;
        _overlapped.Maximize();
        await WaitState(OverlappedPresenterState.Maximized);
        UnpinRoot();
        WidePage.UpdateLayout(); ApplyWideSizes(); DrawWide();
        SeatDancer();
    }

    private async Task WaitState(OverlappedPresenterState want)
    {
        for (int i = 0; i < 100 && _overlapped!.State != want; i++) await Task.Delay(10);
        await Task.Delay(120);   // let the system's animation finish
    }

    private async Task CollapseAsync()
    {
        if (_settingsOpen) CloseSettings();
        ReleaseDancer();
        UpdateRegions();

        // the small view's settings may have changed while the big one was up: bring it up to date before it returns
        Graphs.Visibility = Settings.ShowGraphs ? Visibility.Visible : Visibility.Collapsed;
        foreach (var line in new[] { ChargeStats, InStats, OutStats, VoltsStats })
        { line.Visibility = Settings.ShowStats ? Visibility.Visible : Visibility.Collapsed; line.Height = StatsLineDip; }
        int clientNow = Px(DesignHeight);
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest).WorkArea;
        int w = _compactRect.Width, h = _compactRect.Height + (clientNow - _compactClientHeight);
        int x = Math.Clamp(_compactRect.X, area.X, Math.Max(area.X, area.X + area.Width - w));
        int y = Math.Clamp(_compactRect.Y, area.Y, Math.Max(area.Y, area.Y + area.Height - h));

        // the system's restore animation, back to the small window; the small view is laid out at its size first
        PinRoot(w, h);
        ShowCompact();
        ElementCompositionPreview.GetElementVisual(CompactPage).Opacity = 1;
        _overlapped!.Restore();
        await WaitState(OverlappedPresenterState.Restored);
        _overlapped.IsResizable = false; _overlapped.IsMaximizable = false;
        RoundCorners(true);
        if (AppWindow.Size.Width != w || AppWindow.Size.Height != h || AppWindow.Position.X != x || AppWindow.Position.Y != y)
            AppWindow.MoveAndResize(new RectInt32(x, y, w, h));
        UnpinRoot();
        _heightPx = clientNow;
        SeatDancer();
    }

    private void ShowWide()
    {
        _expanded = true;
        foreach (var e in WideItems) ElementCompositionPreview.GetElementVisual(e).Opacity = 1;
        ElementCompositionPreview.GetElementVisual(WidePage).Opacity = 0;   // the page as a whole fades in once the window has landed
        CompactPage.Visibility = Visibility.Collapsed;
        WidePage.Visibility = Visibility.Visible;
        ExpandGlyph.Visibility = Visibility.Collapsed; CollapseGlyph.Visibility = Visibility.Visible;
        ToolTipService.SetToolTip(ExpandButton, "Back to the small window");
        WidePage.UpdateLayout();
        // the same settings as the small view: charts on or off; the stats lines always keep their room, and just fade
        ApplyWideColumns(Settings.ShowGraphs);
        foreach (var c in _wide)
        {
            c.Stats.Visibility = Visibility.Visible; c.Stats.Height = double.NaN;
            var sv = ElementCompositionPreview.GetElementVisual(c.Stats);
            sv.Opacity = Settings.ShowStats ? 1 : 0; sv.Properties.InsertVector3("Translation", Vector3.Zero);
        }
        ElementCompositionPreview.GetElementVisual(WideLeft).Properties.InsertVector3("Translation", Vector3.Zero);
        WidePage.UpdateLayout();
        ApplyWideSizes();
        DrawWide();
        StartPulses();
    }

    private void ShowCompact()
    {
        _expanded = false;
        StopPulses();
        WidePage.Visibility = Visibility.Collapsed;
        CompactPage.Visibility = Visibility.Visible;
        ExpandGlyph.Visibility = Visibility.Visible; CollapseGlyph.Visibility = Visibility.Collapsed;
        ToolTipService.SetToolTip(ExpandButton, "Fill the screen");
        if (Settings.ShowGraphs) DrawGraphs();
        Rise(CompactPage, 0, 8f, 200);
    }

    /// <summary>Last resort after an error mid-change: make the window the size of the view that is showing.</summary>
    private void SettleWindow()
    {
        if (_expanded)
        {
            if (_overlapped is not null && _overlapped.State != OverlappedPresenterState.Maximized) _overlapped.Maximize();
        }
        else
        {
            if (_overlapped is not null && _overlapped.State != OverlappedPresenterState.Restored) _overlapped.Restore();
            RoundCorners(true);
            AppWindow.MoveAndResize(new RectInt32(_compactRect.X, _compactRect.Y, _compactRect.Width, _compactRect.Height + (Px(DesignHeight) - _compactClientHeight)));
            _heightPx = Px(DesignHeight);
        }
    }

    // ------------------------------------------------------------ him

    /// <summary>He steps aside while the room is rebuilt: whatever he was doing stops and he fades out.</summary>
    private void ReleaseDancer()
    {
        if (!Out || _held) return;
        Begin();
        HideLadder();
        PassthroughFor();
        _ = Play(140, (Body, "Opacity", Scalar(Smooth, (1, 0f))));
    }

    /// <summary>...and fades back in on the bar of the view that is showing now, where it is, and carries on dancing.</summary>
    private void SeatDancer()
    {
        if (!Settings.PartyMode || Dancer.Visibility != Visibility.Visible || _held) return;
        float x = (float)Math.Clamp(_x, FloorLeft(), FloorRight());
        _onGround = false;
        Stand(x);
        Body.Opacity = 0;
        _ = Play(240, (Body, "Opacity", Scalar(Enter, (1, 1f))));
        StartDancing();
    }

    // ------------------------------------------------------------ small tools

    private static RectInt32 Lerp(RectInt32 a, RectInt32 b, double t) => new(
        (int)Math.Round(a.X + (b.X - a.X) * t), (int)Math.Round(a.Y + (b.Y - a.Y) * t),
        (int)Math.Round(a.Width + (b.Width - a.Width) * t), (int)Math.Round(a.Height + (b.Height - a.Height) * t));

    /// <summary>
    /// Runs <paramref name="step"/> once per rendered frame with progress 0 to 1 over <paramref name="ms"/>, and logs how
    /// smooth it was. If the window stops rendering (hidden mid-change) it still finishes, a couple of seconds late.
    /// </summary>
    private Task Tween(int ms, Action<double> step)
    {
        var done = new TaskCompletionSource();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        long last = 0, worst = 0; int frames = 0;
        void Frame(object? sender, object e)
        {
            long now = clock.ElapsedMilliseconds;
            if (frames > 0) worst = Math.Max(worst, now - last);
            last = now; frames++;
            double t = Math.Min(1, now / (double)ms);
            try { step(t); }
            catch (Exception ex) { Log("tween step failed: " + ex.Message); t = 1; }
            if (t >= 1)
            {
                Microsoft.UI.Xaml.Media.CompositionTarget.Rendering -= Frame;
                Log($"tween {ms} ms: {frames} frames, slowest gap {worst} ms");
                done.TrySetResult();
            }
        }
        Microsoft.UI.Xaml.Media.CompositionTarget.Rendering += Frame;
        _ = Task.Delay(ms + 2500).ContinueWith(_ => DispatcherQueue.TryEnqueue(() =>
        {
            if (done.Task.IsCompleted) return;
            Microsoft.UI.Xaml.Media.CompositionTarget.Rendering -= Frame;
            Log("tween timed out");
            done.TrySetResult();
        }));
        return done.Task;
    }

    /// <summary>An element arrives: it starts invisible and a little low, then fades and rises into place.</summary>
    private void Rise(UIElement el, int delayMs, float from = 14f, int ms = 300)
    {
        var v = ElementCompositionPreview.GetElementVisual(el);
        v.StopAnimation("Opacity"); v.StopAnimation("Translation.Y");
        v.Opacity = 0;
        v.Properties.InsertVector3("Translation", new Vector3(0, from, 0));
        var fade = Scalar(Enter, (1, 1f));
        fade.Duration = TimeSpan.FromMilliseconds(ms); fade.DelayTime = TimeSpan.FromMilliseconds(delayMs);
        var rise = Scalar(Enter, (1, 0f));
        rise.Duration = TimeSpan.FromMilliseconds(ms); rise.DelayTime = TimeSpan.FromMilliseconds(delayMs);
        v.StartAnimation("Opacity", fade); v.StartAnimation("Translation.Y", rise);
    }

    /// <summary>An element leaves: it fades and sinks a little.</summary>
    private void Sink(UIElement el, int delayMs)
    {
        var v = ElementCompositionPreview.GetElementVisual(el);
        v.StopAnimation("Opacity"); v.StopAnimation("Translation.Y");
        var fade = Scalar(Exit, (1, 0f));
        fade.Duration = TimeSpan.FromMilliseconds(150); fade.DelayTime = TimeSpan.FromMilliseconds(delayMs);
        var sink = Scalar(Exit, (1, 12f));
        sink.Duration = TimeSpan.FromMilliseconds(150); sink.DelayTime = TimeSpan.FromMilliseconds(delayMs);
        v.StartAnimation("Opacity", fade); v.StartAnimation("Translation.Y", sink);
    }
}

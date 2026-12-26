using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace ServerPulseStudio.Controls;

public sealed class LiveTelemetryChart : FrameworkElement
{
    private const int MaxPoints = 90;

    private sealed class SeriesBuffer
    {
        public string Name = "";
        public string Unit = "";
        public Pen LinePen = null!;
        public Brush DotBrush = null!;
        public Brush? AreaFill;
        public readonly double[] Values = new double[MaxPoints];
        public int Count;
        public double LatestValue;
        public bool HasLatest;
    }

    private readonly List<SeriesBuffer> _series = new(3);

    private static readonly Brush PlotBgBrush = CreateFrozenBrush(Color.FromRgb(11, 17, 32));
    private static readonly Pen PlotBorderPen = CreateFrozenPen(Color.FromRgb(30, 41, 59), 1.0);
    private static readonly Pen GridPen = CreateFrozenDashedPen(Color.FromArgb(110, 51, 65, 85), 1.0);
    private static readonly Brush AxisTextBrush = CreateFrozenBrush(Color.FromRgb(100, 116, 139));
    private static readonly Brush LegendTextBrush = CreateFrozenBrush(Color.FromRgb(203, 213, 225));
    private static readonly Brush EmptyTextBrush = CreateFrozenBrush(Color.FromRgb(71, 85, 105));
    private static readonly Typeface UiTypeface = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
    private static readonly Typeface MonoTypeface = new(new FontFamily("Consolas"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);

    public string YAxisUnit { get; set; } = "";
    public string EmptyMessage { get; set; } = "Waiting for live telemetry...";
    public double MinYCeiling { get; set; } = 10.0;

    public LiveTelemetryChart()
    {
        SnapsToDevicePixels = true;
        UseLayoutRounding = true;
        ClipToBounds = true;
    }

    public void ConfigureSeries(int index, string name, Color color, bool fillArea = false, bool dashed = false, string unit = "")
    {
        while (_series.Count <= index)
        {
            _series.Add(new SeriesBuffer());
        }

        SeriesBuffer s = _series[index];
        s.Name = name;
        s.Unit = unit;
        s.DotBrush = CreateFrozenBrush(color);

        var pen = new Pen(s.DotBrush, fillArea ? 2.0 : 1.7)
        {
            LineJoin = PenLineJoin.Round,
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round
        };
        if (dashed)
        {
            pen.DashStyle = new DashStyle(new double[] { 3, 3 }, 0);
        }
        pen.Freeze();
        s.LinePen = pen;

        if (fillArea)
        {
            var grad = new LinearGradientBrush(
                Color.FromArgb(75, color.R, color.G, color.B),
                Color.FromArgb(4, color.R, color.G, color.B),
                new Point(0, 0),
                new Point(0, 1));
            grad.Freeze();
            s.AreaFill = grad;
        }
        else
        {
            s.AreaFill = null;
        }

        InvalidateVisual();
    }

    public void PushSample(double s0, double s1 = double.NaN, double s2 = double.NaN)
    {
        if (_series.Count > 0) PushSingle(_series[0], s0);
        if (_series.Count > 1 && !double.IsNaN(s1)) PushSingle(_series[1], s1);
        if (_series.Count > 2 && !double.IsNaN(s2)) PushSingle(_series[2], s2);
        InvalidateVisual();
    }

    private static void PushSingle(SeriesBuffer buf, double val)
    {
        double clean = double.IsNaN(val) || double.IsInfinity(val) || val < 0 ? 0 : val;
        if (buf.Count < MaxPoints)
        {
            buf.Values[buf.Count++] = clean;
        }
        else
        {
            Array.Copy(buf.Values, 1, buf.Values, 0, MaxPoints - 1);
            buf.Values[MaxPoints - 1] = clean;
        }
        buf.LatestValue = clean;
        buf.HasLatest = true;
    }

    public void Clear()
    {
        foreach (SeriesBuffer s in _series)
        {
            s.Count = 0;
            s.LatestValue = 0;
            s.HasLatest = false;
        }
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth;
        double h = ActualHeight;
        if (w < 40 || h < 40) return;

        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;

        var fullRect = new Rect(0, 0, w, h);
        dc.DrawRoundedRectangle(PlotBgBrush, PlotBorderPen, fullRect, 8, 8);

        // Plot margins (top holds inline legend, left holds Y-axis labels)
        const double padLeft = 52;
        const double padRight = 14;
        const double padTop = 28;
        const double padBottom = 14;

        double plotW = Math.Max(10, w - padLeft - padRight);
        double plotH = Math.Max(10, h - padTop - padBottom);

        // Draw top legend strip
        double legendX = 12;
        for (int i = 0; i < _series.Count; i++)
        {
            SeriesBuffer s = _series[i];
            if (string.IsNullOrEmpty(s.Name)) continue;

            dc.DrawEllipse(s.DotBrush, null, new Point(legendX + 4, 13), 4, 4);
            string unitStr = string.IsNullOrEmpty(s.Unit) ? YAxisUnit : s.Unit;
            string valStr = s.HasLatest ? $"{s.Name}: {FormatValue(s.LatestValue)}{unitStr}" : s.Name;

            var ft = new FormattedText(
                valStr,
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                UiTypeface,
                11.0,
                LegendTextBrush,
                dpi);

            dc.DrawText(ft, new Point(legendX + 12, 5));
            legendX += ft.Width + 24;
        }

        // Compute dynamic Y scale ceiling
        double maxVal = MinYCeiling;
        int maxCount = 0;
        for (int i = 0; i < _series.Count; i++)
        {
            SeriesBuffer s = _series[i];
            if (s.Count > maxCount) maxCount = s.Count;
            for (int j = 0; j < s.Count; j++)
            {
                if (s.Values[j] > maxVal) maxVal = s.Values[j];
            }
        }
        double niceMax = ComputeNiceCeiling(maxVal);

        // Draw 4 horizontal gridlines & Y-axis labels
        const int gridSteps = 3;
        for (int g = 0; g <= gridSteps; g++)
        {
            double frac = (double)g / gridSteps;
            double y = padTop + plotH - (frac * plotH);
            dc.DrawLine(GridPen, new Point(padLeft, y), new Point(padLeft + plotW, y));

            double labelVal = frac * niceMax;
            string labelText = FormatAxisNumber(labelVal);
            var yFt = new FormattedText(
                labelText,
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                MonoTypeface,
                10.0,
                AxisTextBrush,
                dpi);

            dc.DrawText(yFt, new Point(Math.Max(4, padLeft - yFt.Width - 6), y - (yFt.Height / 2)));
        }

        if (maxCount == 0)
        {
            var emptyFt = new FormattedText(
                EmptyMessage,
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                UiTypeface,
                12.0,
                EmptyTextBrush,
                dpi);
            dc.DrawText(emptyFt, new Point(padLeft + (plotW - emptyFt.Width) / 2, padTop + (plotH - emptyFt.Height) / 2));
            return;
        }

        double stepX = plotW / (MaxPoints - 1);

        // Render each series cleanly using frozen StreamGeometry
        for (int i = 0; i < _series.Count; i++)
        {
            SeriesBuffer s = _series[i];
            if (s.Count == 0) continue;

            int offsetSlots = MaxPoints - s.Count;
            Point lastPt = default;

            if (s.Count == 1)
            {
                double x = padLeft + (offsetSlots * stepX);
                double y = padTop + plotH - (Math.Clamp(s.Values[0] / niceMax, 0, 1) * plotH);
                lastPt = new Point(x, y);
                dc.DrawEllipse(s.DotBrush, null, lastPt, 3.5, 3.5);
                continue;
            }

            if (s.AreaFill is not null)
            {
                var areaGeo = new StreamGeometry();
                using (StreamGeometryContext ctx = areaGeo.Open())
                {
                    double firstX = padLeft + (offsetSlots * stepX);
                    double firstY = padTop + plotH - (Math.Clamp(s.Values[0] / niceMax, 0, 1) * plotH);
                    ctx.BeginFigure(new Point(firstX, padTop + plotH), isFilled: true, isClosed: true);
                    ctx.LineTo(new Point(firstX, firstY), isStroked: false, isSmoothJoin: false);

                    for (int j = 1; j < s.Count; j++)
                    {
                        double x = padLeft + ((offsetSlots + j) * stepX);
                        double y = padTop + plotH - (Math.Clamp(s.Values[j] / niceMax, 0, 1) * plotH);
                        ctx.LineTo(new Point(x, y), isStroked: false, isSmoothJoin: false);
                    }

                    double endX = padLeft + ((offsetSlots + s.Count - 1) * stepX);
                    ctx.LineTo(new Point(endX, padTop + plotH), isStroked: false, isSmoothJoin: false);
                }
                areaGeo.Freeze();
                dc.DrawGeometry(s.AreaFill, null, areaGeo);
            }

            var lineGeo = new StreamGeometry();
            using (StreamGeometryContext ctx = lineGeo.Open())
            {
                double firstX = padLeft + (offsetSlots * stepX);
                double firstY = padTop + plotH - (Math.Clamp(s.Values[0] / niceMax, 0, 1) * plotH);
                lastPt = new Point(firstX, firstY);
                ctx.BeginFigure(lastPt, isFilled: false, isClosed: false);

                for (int j = 1; j < s.Count; j++)
                {
                    double x = padLeft + ((offsetSlots + j) * stepX);
                    double y = padTop + plotH - (Math.Clamp(s.Values[j] / niceMax, 0, 1) * plotH);
                    lastPt = new Point(x, y);
                    ctx.LineTo(lastPt, isStroked: true, isSmoothJoin: true);
                }
            }
            lineGeo.Freeze();
            dc.DrawGeometry(null, s.LinePen, lineGeo);

            // Live pulse dot at latest sample
            dc.DrawEllipse(s.DotBrush, null, lastPt, 3.2, 3.2);
        }
    }

    private static double ComputeNiceCeiling(double raw)
    {
        if (raw <= 10) return 10;
        double exp = Math.Floor(Math.Log10(raw));
        double pow = Math.Pow(10, exp);
        double norm = raw / pow;
        double nice = norm switch
        {
            <= 1.2 => 1.2,
            <= 1.5 => 1.5,
            <= 2.0 => 2.0,
            <= 2.5 => 2.5,
            <= 3.0 => 3.0,
            <= 4.0 => 4.0,
            <= 5.0 => 5.0,
            <= 6.0 => 6.0,
            <= 8.0 => 8.0,
            _ => 10.0
        };
        return nice * pow;
    }

    private static string FormatAxisNumber(double val)
    {
        if (val == 0) return "0";
        if (val >= 1000) return $"{val / 1000.0:0.#}k";
        if (val >= 100) return $"{val:0}";
        return $"{val:0.#}";
    }

    private static string FormatValue(double val)
    {
        if (val >= 100) return $"{val:0}";
        return $"{val:0.0}";
    }

    private static SolidColorBrush CreateFrozenBrush(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private static Pen CreateFrozenPen(Color c, double thickness)
    {
        var p = new Pen(CreateFrozenBrush(c), thickness);
        p.Freeze();
        return p;
    }

    private static Pen CreateFrozenDashedPen(Color c, double thickness)
    {
        var p = new Pen(CreateFrozenBrush(c), thickness)
        {
            DashStyle = new DashStyle(new double[] { 4, 4 }, 0)
        };
        p.Freeze();
        return p;
    }
}

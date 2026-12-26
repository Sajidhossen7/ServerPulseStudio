using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using ServerPulseStudio.Services;

namespace ServerPulseStudio;

public partial class MainWindow : Window
{
    private readonly LoadTestEngine _loadEngine = new();
    private readonly PingMonitorService _pingService = new();
    private readonly DispatcherTimer _uiTimer;
    private readonly Queue<string> _logLines = new(45);

    private readonly Process _selfProcess = Process.GetCurrentProcess();
    private TimeSpan _prevProcCpuTime;
    private long _prevProcSampleTicks;
    private int _tickCounter;

    private bool _suppressUrlParse;
    private bool _wasLoadRunning;
    private bool _pingAutoStartedByLoad;
    private LoadTestSnapshot? _lastLoadSnap;
    private PingSample? _lastPingSample;

    // Cached frozen UI brushes for zero-allocation status updates
    private static readonly Brush BrushEmerald = Freeze(new SolidColorBrush(Color.FromRgb(16, 185, 129)));
    private static readonly Brush BrushCyan = Freeze(new SolidColorBrush(Color.FromRgb(56, 189, 248)));
    private static readonly Brush BrushAmber = Freeze(new SolidColorBrush(Color.FromRgb(245, 158, 11)));
    private static readonly Brush BrushRose = Freeze(new SolidColorBrush(Color.FromRgb(244, 63, 94)));
    private static readonly Brush BrushIndigo = Freeze(new SolidColorBrush(Color.FromRgb(99, 102, 241)));
    private static readonly Brush BrushViolet = Freeze(new SolidColorBrush(Color.FromRgb(167, 139, 250)));
    private static readonly Brush BrushMuted = Freeze(new SolidColorBrush(Color.FromRgb(100, 116, 139)));
    private static readonly Brush BrushSlate = Freeze(new SolidColorBrush(Color.FromRgb(203, 213, 225)));

    public MainWindow()
    {
        InitializeComponent();

        // Configure DirectX stream-geometry charts
        RpsChart.ConfigureSeries(0, "Actual Hits", Color.FromRgb(56, 189, 248), fillArea: true, unit: "/s");
        RpsChart.ConfigureSeries(1, "Errors", Color.FromRgb(244, 63, 94), fillArea: false, unit: "/s");

        LoadLatencyChart.ConfigureSeries(0, "Avg Latency", Color.FromRgb(16, 185, 129), fillArea: true, unit: "ms");
        LoadLatencyChart.ConfigureSeries(1, "p95 Latency", Color.FromRgb(245, 158, 11), fillArea: false, unit: "ms");

        PingChart.ConfigureSeries(0, "TCP Port", Color.FromRgb(56, 189, 248), fillArea: true, unit: "ms");
        PingChart.ConfigureSeries(1, "HTTP TTFB", Color.FromRgb(167, 139, 250), fillArea: false, unit: "ms");
        PingChart.ConfigureSeries(2, "ICMP Net", Color.FromRgb(16, 185, 129), fillArea: false, dashed: true, unit: "ms");

        _pingService.SampleReceived += OnPingSampleReceived;

        _prevProcCpuTime = _selfProcess.TotalProcessorTime;
        _prevProcSampleTicks = Stopwatch.GetTimestamp();

        // Calm 500ms UI telemetry refresh (2 Hz) keeps UI CPU < 0.5%
        _uiTimer = new DispatcherTimer(DispatcherPriority.Normal)
        {
            Interval = TimeSpan.FromMilliseconds(500)
        };
        _uiTimer.Tick += UiTimer_Tick;
        _uiTimer.Start();

        UpdateResolvedUrlPreview();
        Closing += MainWindow_Closing;
    }

    private static Brush Freeze(SolidColorBrush b)
    {
        b.Freeze();
        return b;
    }

    // ==================== URL & TARGET RESOLUTION ====================

    private void HostBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressUrlParse || HostBox is null) return;

        string raw = HostBox.Text.Trim();
        if (raw.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            raw.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            TryApplyFullUrl(raw);
            return;
        }

        UpdateResolvedUrlPreview();
    }

    private void TargetInputs_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressUrlParse) return;
        UpdateResolvedUrlPreview();
    }

    private void PasteFullUrl_Click(object sender, RoutedEventArgs e)
    {
        if (!Clipboard.ContainsText()) return;
        string clip = Clipboard.GetText().Trim();
        if (!TryApplyFullUrl(clip))
        {
            AppendLog($"[Info] Clipboard does not contain a valid HTTP/HTTPS URL.");
        }
    }

    private bool TryApplyFullUrl(string raw)
    {
        if (!Uri.TryCreate(raw, UriKind.Absolute, out Uri? uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return false;
        }

        _suppressUrlParse = true;
        try
        {
            if (uri.Scheme == Uri.UriSchemeHttps)
                ProtoHttpsRadio.IsChecked = true;
            else
                ProtoHttpRadio.IsChecked = true;

            HostBox.Text = uri.Host;
            PortBox.Text = uri.IsDefaultPort ? (uri.Scheme == Uri.UriSchemeHttps ? "443" : "80") : uri.Port.ToString();
            PathBox.Text = string.IsNullOrEmpty(uri.PathAndQuery) ? "/" : uri.PathAndQuery;
        }
        finally
        {
            _suppressUrlParse = false;
        }

        UpdateResolvedUrlPreview();
        AppendLog($"[Target] Parsed URL -> {ResolvedUrlPreview.Text}");
        return true;
    }

    private (string Scheme, string Host, int Port, string Path, string FullUrl) ResolveTarget()
    {
        bool isHttps = ProtoHttpsRadio?.IsChecked == true;
        string scheme = isHttps ? "https" : "http";
        int defaultPort = isHttps ? 443 : 80;

        string host = (HostBox?.Text ?? "").Trim();
        // Strip accidental trailing slash if user typed domain/path in host box
        int slashIdx = host.IndexOf('/');
        string extraPath = "";
        if (slashIdx > 0)
        {
            extraPath = host[slashIdx..];
            host = host[..slashIdx];
        }

        // Check if user typed host:port inside HostBox
        int colonIdx = host.LastIndexOf(':');
        int parsedInlinePort = -1;
        if (colonIdx > 0 && int.TryParse(host[(colonIdx + 1)..], out int inlineP) && inlineP is > 0 and <= 65535)
        {
            parsedInlinePort = inlineP;
            host = host[..colonIdx];
        }

        int port = defaultPort;
        string portRaw = (PortBox?.Text ?? "").Trim();
        if (parsedInlinePort > 0)
        {
            port = parsedInlinePort;
        }
        else if (!string.IsNullOrEmpty(portRaw) && int.TryParse(portRaw, out int p) && p is > 0 and <= 65535)
        {
            port = p;
        }

        string path = string.IsNullOrWhiteSpace(PathBox?.Text) ? "/" : PathBox.Text.Trim();
        if (!string.IsNullOrEmpty(extraPath) && path == "/") path = extraPath;
        if (!path.StartsWith('/')) path = "/" + path;

        bool omitPort = (isHttps && port == 443) || (!isHttps && port == 80);
        string fullUrl = omitPort
            ? $"{scheme}://{host}{path}"
            : $"{scheme}://{host}:{port}{path}";

        return (scheme, host, port, path, fullUrl);
    }

    private void UpdateResolvedUrlPreview()
    {
        if (ResolvedUrlPreview is null) return;
        var (_, host, port, _, fullUrl) = ResolveTarget();
        ResolvedUrlPreview.Text = string.IsNullOrWhiteSpace(host)
            ? "Enter valid Server IP or Domain..."
            : fullUrl;

        if (PingSectionTitle is not null && !string.IsNullOrWhiteSpace(host))
        {
            PingSectionTitle.Text = $"LIVE TARGET PORT PING & LATENCY GRAPH  ({host}:{port})";
        }
    }

    // ==================== PRESETS & MODE CONTROLS ====================

    private void LoadMode_Changed(object sender, RoutedEventArgs e)
    {
        if (StartRpsCol is null || StartRpsGap is null || TargetRpsLabel is null) return;
        bool isRamp = ModeRampRadio.IsChecked == true;
        StartRpsCol.Width = isRamp ? new GridLength(88) : new GridLength(0);
        StartRpsGap.Width = isRamp ? new GridLength(8) : new GridLength(0);
        TargetRpsLabel.Text = isRamp ? "Peak Hits / Sec (max 5000)" : "Target Hits / Sec (RPS — max 5000)";
    }

    private void RpsPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string val)
        {
            TargetRpsBox.Text = val;
        }
    }

    private void DurationPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string tag) return;
        if (tag.EndsWith('s'))
        {
            UnitSecRadio.IsChecked = true;
            DurationBox.Text = tag.TrimEnd('s');
        }
        else if (tag.EndsWith('m'))
        {
            UnitMinRadio.IsChecked = true;
            DurationBox.Text = tag.TrimEnd('m');
        }
    }

    // ==================== START / STOP LOAD TEST ====================

    private void StartStopLoad_Click(object sender, RoutedEventArgs e)
    {
        if (_loadEngine.IsRunning)
        {
            _loadEngine.Stop("Stopped by User");
            AppendLog("[Load] Stopping benchmark...");
            return;
        }

        var (_, host, port, _, fullUrl) = ResolveTarget();
        if (string.IsNullOrWhiteSpace(host) || !Uri.TryCreate(fullUrl, UriKind.Absolute, out _))
        {
            MessageBox.Show("Please enter a valid Server IP or Domain and Port.", "Invalid Target", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (!int.TryParse(TargetRpsBox.Text.Trim(), out int targetRps) || targetRps < 1)
        {
            MessageBox.Show("Target Hits/Sec (RPS) must be between 1 and 5000.", "Invalid RPS", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        targetRps = Math.Clamp(targetRps, 1, 5000);
        TargetRpsBox.Text = targetRps.ToString();

        int.TryParse(StartRpsBox.Text.Trim(), out int startRps);
        startRps = Math.Clamp(startRps <= 0 ? 20 : startRps, 1, targetRps);

        if (!double.TryParse(DurationBox.Text.Trim(), out double rawDur) || rawDur <= 0)
        {
            MessageBox.Show("Please enter a valid test duration.", "Invalid Duration", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        int durationSec = UnitMinRadio.IsChecked == true
            ? (int)Math.Round(rawDur * 60)
            : (int)Math.Round(rawDur);
        durationSec = Math.Clamp(durationSec, 5, 3600);

        long.TryParse(MaxHitsBox.Text.Trim(), out long maxHits);
        if (maxHits < 0) maxHits = 0;

        int.TryParse(WorkersBox.Text.Trim(), out int workers);
        workers = Math.Clamp(workers <= 0 ? 250 : workers, 1, 1000);
        WorkersBox.Text = workers.ToString();

        int.TryParse(TimeoutBox.Text.Trim(), out int timeoutSec);
        timeoutSec = Math.Clamp(timeoutSec <= 0 ? 10 : timeoutSec, 1, 60);
        TimeoutBox.Text = timeoutSec.ToString();

        string method = MethodHeadRadio.IsChecked == true ? "HEAD"
            : MethodPostRadio.IsChecked == true ? "POST"
            : "GET";

        var cfg = new LoadTestConfig
        {
            TargetUrl = fullUrl,
            HttpMethod = method,
            IsRampMode = ModeRampRadio.IsChecked == true,
            StartRps = startRps,
            TargetRps = targetRps,
            DurationSeconds = durationSec,
            MaxTotalHits = maxHits,
            MaxConcurrency = workers,
            TimeoutSeconds = timeoutSec,
            CacheBust = CacheBustCheck.IsChecked == true,
            DiscardBody = EcoGuardCheck.IsChecked == true,
            PcEcoGuard = EcoGuardCheck.IsChecked == true,
            AutoAbortOnHighErrors = AutoAbortCheck.IsChecked == true
        };

        RpsChart.Clear();
        LoadLatencyChart.Clear();

        // Auto-start Live Port Ping if checked and not already running
        if (AutoPingWithLoadCheck.IsChecked == true && !_pingService.IsRunning)
        {
            _pingAutoStartedByLoad = true;
            StartPingInternal();
        }
        else
        {
            _pingAutoStartedByLoad = false;
        }

        _loadEngine.Start(cfg);
        _wasLoadRunning = true;
        SetLoadUiState(isRunning: true);

        string modeDesc = cfg.IsRampMode ? $"Ramp {startRps}->{targetRps} hits/s" : $"Fixed {targetRps} hits/s";
        AppendLog($"[Load] Started {modeDesc} for {FormatClock(durationSec)} -> {host}:{port}");
    }

    private void SetLoadUiState(bool isRunning)
    {
        LoadInputsPanel.IsEnabled = !isRunning;
        TargetConfigPanel.IsEnabled = !isRunning;

        if (isRunning)
        {
            StartStopLoadBtn.Content = "■  STOP LOAD TEST";
            StartStopLoadBtn.Background = BrushRose;
        }
        else
        {
            StartStopLoadBtn.Content = "▶  START LOAD TEST";
            StartStopLoadBtn.Background = BrushEmerald;
        }
        UpdateHeaderStateBadge();
    }

    // ==================== START / STOP LIVE PORT PING ====================

    private void StartStopPing_Click(object sender, RoutedEventArgs e)
    {
        if (_pingService.IsRunning)
        {
            _pingAutoStartedByLoad = false;
            StopPingInternal();
        }
        else
        {
            _pingAutoStartedByLoad = false;
            StartPingInternal();
        }
    }

    private void StartPingInternal()
    {
        var (_, host, port, _, _) = ResolveTarget();
        if (string.IsNullOrWhiteSpace(host))
        {
            MessageBox.Show("Please enter a valid Server IP or Domain first.", "Invalid Host", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        int intervalMs = Ping500Radio.IsChecked == true ? 500
            : Ping2000Radio.IsChecked == true ? 2000
            : 1000;

        _pingService.Start(() =>
        {
            // Read current target state via Dispatcher snapshot safely
            return Dispatcher.Invoke(() =>
            {
                var (_, h, p, _, url) = ResolveTarget();
                bool includeHttp = HttpProbeInPingCheck.IsChecked == true;
                return (h, p, url, includeHttp, _loadEngine.IsRunning);
            });
        }, intervalMs);

        StartStopPingBtn.Content = "■  STOP LIVE PORT PING";
        StartStopPingBtn.Background = BrushRose;
        PingLiveDot.Fill = BrushEmerald;
        AppendLog($"[Ping] Live Port Ping started on {host}:{port} (every {intervalMs}ms)");
        UpdateHeaderStateBadge();
    }

    private void StopPingInternal()
    {
        _pingService.Stop();
        StartStopPingBtn.Content = "◉  START LIVE PORT PING";
        StartStopPingBtn.Background = BrushIndigo;
        PingLiveDot.Fill = BrushMuted;
        AppendLog("[Ping] Live Port Ping stopped.");
        UpdateHeaderStateBadge();
    }

    private void ResetPingBaseline_Click(object sender, RoutedEventArgs e)
    {
        _pingService.ResetStats();
        PingChart.Clear();
        PingImpactText.Text = "Baseline reset — collecting fresh port latency samples...";
        PingImpactText.Foreground = BrushSlate;
        AppendLog("[Ping] Latency baseline & ping chart reset.");
    }

    private void UpdateHeaderStateBadge()
    {
        bool loadOn = _loadEngine.IsRunning;
        bool pingOn = _pingService.IsRunning;

        if (loadOn && pingOn)
        {
            EngineStateDot.Fill = BrushEmerald;
            EngineStateText.Text = "LOAD TEST + LIVE PING";
            EngineStateText.Foreground = BrushEmerald;
        }
        else if (loadOn)
        {
            EngineStateDot.Fill = BrushCyan;
            EngineStateText.Text = "LOAD TEST RUNNING";
            EngineStateText.Foreground = BrushCyan;
        }
        else if (pingOn)
        {
            EngineStateDot.Fill = BrushViolet;
            EngineStateText.Text = "LIVE PORT PING ACTIVE";
            EngineStateText.Foreground = BrushViolet;
        }
        else
        {
            EngineStateDot.Fill = BrushMuted;
            EngineStateText.Text = "IDLE • READY";
            EngineStateText.Foreground = BrushSlate;
        }
    }

    // ==================== LIVE PING CALLBACK ====================

    private void OnPingSampleReceived(PingSample s)
    {
        Dispatcher.BeginInvoke(() =>
        {
            _lastPingSample = s;

            double tcpVal = s.TcpSuccess ? s.TcpMs : 0;
            double httpVal = s.HttpSuccess ? s.HttpMs : double.NaN;
            double icmpVal = s.IcmpSuccess ? s.IcmpMs : double.NaN;
            PingChart.PushSample(tcpVal, httpVal, icmpVal);

            if (s.TcpSuccess)
            {
                KpiPortPing.Text = $"{s.TcpMs:F1} ms";
                KpiPortPing.Foreground = s.TcpMs < 120 ? BrushEmerald : (s.TcpMs < 350 ? BrushAmber : BrushRose);

                string deltaSign = s.DeltaFromBaselineMs >= 0 ? "+" : "";
                KpiPingDeltaSub.Text = s.BaselineTcpMs > 0
                    ? $"Base {s.BaselineTcpMs:F0}ms ({deltaSign}{s.DeltaFromBaselineMs:F0}ms)"
                    : $"ICMP: {(s.IcmpSuccess ? $"{s.IcmpMs:F0}ms" : "N/A")}";
            }
            else
            {
                KpiPortPing.Text = "TIMEOUT";
                KpiPortPing.Foreground = BrushRose;
                KpiPingDeltaSub.Text = $"Loss: {s.LossPercent:F1}%";
            }

            PingStatsStrip.Text =
                $"Min: {s.MinTcpMs:F1}ms | Avg: {s.AvgTcpMs:F1}ms | Max: {s.MaxTcpMs:F1}ms | Jitter: {s.JitterMs:F1}ms | Loss: {s.LossPercent:F1}%";

            PingImpactText.Text = s.StatusSummary;
            if (!s.TcpSuccess || s.HttpStatus >= 500)
                PingImpactText.Foreground = BrushRose;
            else if (s.HttpStatus == 429 || s.DeltaFromBaselineMs > Math.Max(80, s.BaselineTcpMs * 1.5))
                PingImpactText.Foreground = BrushAmber;
            else
                PingImpactText.Foreground = BrushEmerald;

            string tcpStr = s.TcpSuccess ? $"{s.TcpMs:F1}ms" : "FAIL";
            string httpStr = s.HttpSuccess ? $" | HTTP={s.HttpMs:F1}ms({s.HttpStatus})" : "";
            string icmpStr = s.IcmpSuccess ? $" | ICMP={s.IcmpMs:F0}ms" : "";
            AppendLog($"[{s.Timestamp:HH:mm:ss}] :{s.Port} TCP={tcpStr}{httpStr}{icmpStr}");
        }, DispatcherPriority.Background);
    }

    // ==================== 500ms UI TELEMETRY TICK ====================

    private void UiTimer_Tick(object? sender, EventArgs e)
    {
        _tickCounter++;

        // Update Local PC Resource Footprint once every 1s (2 ticks)
        if (_tickCounter % 2 == 0)
        {
            UpdateLocalPcFootprint();
        }

        bool currentlyRunning = _loadEngine.IsRunning;
        if (!currentlyRunning && !_wasLoadRunning)
        {
            return;
        }

        LoadTestSnapshot snap = _loadEngine.CaptureSnapshot();
        _lastLoadSnap = snap;

        // Update KPI Cards
        KpiActualRps.Text = $"{snap.CurrentActualRps:F0} /s";
        KpiTargetRpsSub.Text = snap.IsRunning
            ? $"Target: {snap.CurrentTargetRps} /s"
            : $"Peak Avg: {snap.OverallAvgRps:F1} /s";

        KpiTotalHits.Text = snap.TotalCompleted.ToString("N0");
        KpiAvgRpsSub.Text = $"Avg: {snap.OverallAvgRps:F1} /s";

        double okPct = snap.TotalCompleted > 0
            ? (snap.Count2xx * 100.0) / snap.TotalCompleted
            : 100.0;
        KpiSuccessRate.Text = $"{okPct:F1}%";
        KpiSuccessRate.Foreground = okPct >= 98.0 ? BrushEmerald : (okPct >= 85.0 ? BrushAmber : BrushRose);
        Kpi2xxCountSub.Text = $"2xx OK: {snap.Count2xx:N0}";

        KpiP95Latency.Text = $"{snap.P95LatencyMs:F0} ms";
        KpiP95Latency.Foreground = snap.P95LatencyMs < 400 ? BrushEmerald : (snap.P95LatencyMs < 1200 ? BrushAmber : BrushRose);
        KpiP50P99Sub.Text = $"p50: {snap.P50LatencyMs:F0}ms • p99: {snap.P99LatencyMs:F0}ms";

        long totalErrs = snap.Count429 + snap.Count4xx + snap.Count5xx + snap.CountTimeoutOrNetErr;
        KpiErrorsCount.Text = totalErrs.ToString("N0");
        Kpi429And5xxSub.Text = $"429: {snap.Count429:N0} • 5xx: {snap.Count5xx:N0}";

        // Status breakdown grid
        Stat2xxText.Text = snap.Count2xx.ToString("N0");
        Stat3xxText.Text = snap.Count3xx.ToString("N0");
        Stat429Text.Text = snap.Count429.ToString("N0");
        Stat4xxText.Text = snap.Count4xx.ToString("N0");
        Stat5xxText.Text = snap.Count5xx.ToString("N0");
        StatNetErrText.Text = snap.CountTimeoutOrNetErr.ToString("N0");

        InFlightLabel.Text = $"In-Flight: {snap.InFlight}";
        MaxLatencyLabel.Text = $"Peak: {snap.MaxLatencyMs:F0} ms";
        DroppedBackpressureText.Text = snap.DroppedByBackpressure > 0
            ? $"Queue Drops: {snap.DroppedByBackpressure:N0} (Workers saturated)"
            : "Local Queue Drops: 0 (Healthy)";

        // Timer & Progress bar
        double totalDur = Math.Max(1, snap.TotalDurationSeconds);
        double pct = Math.Clamp(snap.ElapsedSeconds / totalDur, 0.0, 1.0);
        TimerClockText.Text = $"{FormatClock((int)snap.ElapsedSeconds)} / {FormatClock((int)totalDur)}";

        if (ProgressFillBar.Parent is FrameworkElement track)
        {
            ProgressFillBar.Width = track.ActualWidth * pct;
        }

        if (snap.IsRunning)
        {
            TimerStatusText.Text = $"Sending hits... ({pct * 100:F0}%)";
            RpsChart.PushSample(snap.CurrentActualRps, snap.CurrentErrorRps);
            double chartAvg = snap.WindowAvgLatencyMs > 0 ? snap.WindowAvgLatencyMs : snap.AvgLatencyMs;
            double chartP95 = snap.WindowP95LatencyMs > 0 ? snap.WindowP95LatencyMs : snap.P95LatencyMs;
            LoadLatencyChart.PushSample(chartAvg, chartP95);
        }

        UpdateLiveDiagnosis(snap, totalErrs);

        // Handle transition when Load Test finishes
        if (!currentlyRunning && _wasLoadRunning)
        {
            _wasLoadRunning = false;
            SetLoadUiState(isRunning: false);
            TimerStatusText.Text = string.IsNullOrEmpty(snap.StopReason) ? "Test Finished" : snap.StopReason;
            AppendLog($"[Load] Finished ({TimerStatusText.Text}) — Sent {snap.TotalCompleted:N0} hits, Avg {snap.OverallAvgRps:F1}/s, p95 {snap.P95LatencyMs:F0}ms");

            // Notice we intentionally leave Ping running for easy post-load recovery observation, or user can click stop
            if (_pingAutoStartedByLoad && _pingService.IsRunning)
            {
                AppendLog("[Ping] Keeping Port Ping active so you can observe post-load latency recovery.");
            }
        }
    }

    private void UpdateLiveDiagnosis(LoadTestSnapshot snap, long totalErrs)
    {
        if (snap.TotalCompleted < 5)
        {
            DiagnosisText.Text = "Diagnosis: Warming up connections and gathering initial server metrics...";
            DiagnosisText.Foreground = BrushSlate;
            return;
        }

        if (snap.CountTimeoutOrNetErr > snap.TotalCompleted * 0.5)
        {
            DiagnosisText.Text = "Diagnosis: CRITICAL — Over 50% connections timed out or failed! Server port blocked, overloaded, or wrong HTTP/HTTPS protocol.";
            DiagnosisText.Foreground = BrushRose;
        }
        else if (snap.Count5xx > 0 && snap.Count5xx >= totalErrs * 0.3)
        {
            DiagnosisText.Text = $"Diagnosis: SERVER BOTTLENECK FOUND — Server returning 5xx errors ({snap.Count5xx:N0}) around ~{snap.OverallAvgRps:F0} hits/s!";
            DiagnosisText.Foreground = BrushRose;
        }
        else if (snap.Count429 > 0)
        {
            DiagnosisText.Text = $"Diagnosis: RATE LIMITING DETECTED — Server/Firewall/WAF returned HTTP 429 ({snap.Count429:N0} blocked).";
            DiagnosisText.Foreground = BrushAmber;
        }
        else if (snap.Count4xx > snap.TotalCompleted * 0.2)
        {
            DiagnosisText.Text = $"Diagnosis: HTTP 4xx responses ({snap.Count4xx:N0}) — Check endpoint path (404/403) or WAF rules.";
            DiagnosisText.Foreground = BrushAmber;
        }
        else if (snap.P95LatencyMs > 1500)
        {
            DiagnosisText.Text = $"Diagnosis: HIGH LATENCY DEGRADATION — No hard crashes yet, but p95 response jumped to {snap.P95LatencyMs:F0}ms!";
            DiagnosisText.Foreground = BrushAmber;
        }
        else if (snap.DroppedByBackpressure > snap.TotalCompleted * 0.15)
        {
            DiagnosisText.Text = $"Diagnosis: All {WorkersBox.Text} workers busy waiting on slow server responses (increase Workers or server is saturating).";
            DiagnosisText.Foreground = BrushAmber;
        }
        else
        {
            DiagnosisText.Text = $"Diagnosis: HEALTHY — Site smoothly handling ~{(snap.IsRunning ? snap.CurrentActualRps : snap.OverallAvgRps):F0} hits/s (p95: {snap.P95LatencyMs:F0}ms, 2xx: {snap.Count2xx:N0}).";
            DiagnosisText.Foreground = BrushEmerald;
        }
    }

    private void UpdateLocalPcFootprint()
    {
        try
        {
            _selfProcess.Refresh();
            long nowTicks = Stopwatch.GetTimestamp();
            double wallSec = Stopwatch.GetElapsedTime(_prevProcSampleTicks, nowTicks).TotalSeconds;
            TimeSpan curCpu = _selfProcess.TotalProcessorTime;

            if (wallSec > 0.2)
            {
                double cpuDeltaSec = (curCpu - _prevProcCpuTime).TotalSeconds;
                double cpuPct = (cpuDeltaSec / (wallSec * Environment.ProcessorCount)) * 100.0;
                cpuPct = Math.Clamp(cpuPct, 0.0, 100.0);
                PcCpuText.Text = $"CPU {cpuPct:F1}%";
                PcCpuText.Foreground = cpuPct < 15.0 ? BrushEmerald : BrushAmber;
            }

            _prevProcCpuTime = curCpu;
            _prevProcSampleTicks = nowTicks;

            double ramMb = _selfProcess.WorkingSet64 / (1024.0 * 1024.0);
            PcRamText.Text = $"RAM {ramMb:F0} MB";
        }
        catch
        {
            // Ignore transient process query failures
        }
    }

    // ==================== REPORTING & RESET ====================

    private void AppendLog(string line)
    {
        if (_logLines.Count >= 40) _logLines.Dequeue();
        _logLines.Enqueue(line);
        LiveLogText.Text = string.Join(Environment.NewLine, _logLines);
        LogScrollViewer.ScrollToEnd();
    }

    private string BuildTextReport()
    {
        var (_, host, port, _, fullUrl) = ResolveTarget();
        var sb = new StringBuilder();
        sb.AppendLine("==================== SERVERPULSE STUDIO REPORT ====================");
        sb.AppendLine($"Generated At      : {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"Target Endpoint   : {fullUrl} ({host}:{port})");
        sb.AppendLine("-------------------------------------------------------------------");

        if (_lastLoadSnap is not null)
        {
            LoadTestSnapshot s = _lastLoadSnap;
            double okPct = s.TotalCompleted > 0 ? (s.Count2xx * 100.0) / s.TotalCompleted : 0;
            sb.AppendLine("[HTTP LOAD TEST SUMMARY]");
            sb.AppendLine($"  Status          : {(s.IsRunning ? "Running" : s.StopReason)}");
            sb.AppendLine($"  Elapsed Time    : {s.ElapsedSeconds:F1} sec");
            sb.AppendLine($"  Total Completed : {s.TotalCompleted:N0} hits  (Avg Rate: {s.OverallAvgRps:F1} hits/sec)");
            sb.AppendLine($"  2xx Success     : {s.Count2xx:N0} ({okPct:F2}%)");
            sb.AppendLine($"  3xx Redirect    : {s.Count3xx:N0}");
            sb.AppendLine($"  429 Rate Limit  : {s.Count429:N0}");
            sb.AppendLine($"  4xx Client Err  : {s.Count4xx:N0}");
            sb.AppendLine($"  5xx Server Err  : {s.Count5xx:N0}");
            sb.AppendLine($"  0 Timeout/Net   : {s.CountTimeoutOrNetErr:N0}");
            sb.AppendLine($"  Queue Drops     : {s.DroppedByBackpressure:N0}");
            sb.AppendLine($"  Latency (ms)    : avg={s.AvgLatencyMs:F1} | p50={s.P50LatencyMs:F1} | p95={s.P95LatencyMs:F1} | p99={s.P99LatencyMs:F1} | max={s.MaxLatencyMs:F1}");
        }
        else
        {
            sb.AppendLine("[HTTP LOAD TEST SUMMARY]");
            sb.AppendLine("  No load test executed yet.");
        }

        sb.AppendLine("-------------------------------------------------------------------");
        if (_lastPingSample is not null)
        {
            PingSample p = _lastPingSample;
            sb.AppendLine("[PORT & NETWORK PING SUMMARY]");
            sb.AppendLine($"  Latest TCP Port : {(p.TcpSuccess ? $"{p.TcpMs:F1} ms" : "TIMEOUT")}");
            sb.AppendLine($"  Latest HTTP TTFB: {(p.HttpSuccess ? $"{p.HttpMs:F1} ms (HTTP {p.HttpStatus})" : "N/A")}");
            sb.AppendLine($"  Latest ICMP     : {(p.IcmpSuccess ? $"{p.IcmpMs:F0} ms" : "Filtered/N/A")}");
            sb.AppendLine($"  Baseline TCP    : {p.BaselineTcpMs:F1} ms  (Delta: {p.DeltaFromBaselineMs:+0.0;-0.0;0.0} ms)");
            sb.AppendLine($"  Min / Avg / Max : {p.MinTcpMs:F1} ms / {p.AvgTcpMs:F1} ms / {p.MaxTcpMs:F1} ms");
            sb.AppendLine($"  Jitter / Loss   : {p.JitterMs:F1} ms / {p.LossPercent:F1}%");
        }
        else
        {
            sb.AppendLine("[PORT & NETWORK PING SUMMARY]");
            sb.AppendLine("  No ping samples collected yet.");
        }
        sb.AppendLine("===================================================================");
        return sb.ToString();
    }

    private void CopyReport_Click(object sender, RoutedEventArgs e)
    {
        Clipboard.SetText(BuildTextReport());
        AppendLog("[Report] Full benchmark & ping summary copied to clipboard.");
    }

    private void SaveReport_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new SaveFileDialog
        {
            Title = "Save Benchmark Report",
            Filter = "Text Report (*.txt)|*.txt",
            FileName = $"ServerPulse-Report-{DateTime.Now:yyyyMMdd-HHmmss}.txt"
        };
        if (dlg.ShowDialog() == true)
        {
            File.WriteAllText(dlg.FileName, BuildTextReport(), Encoding.UTF8);
            AppendLog($"[Report] Saved to {dlg.FileName}");
        }
    }

    private void ResetAll_Click(object sender, RoutedEventArgs e)
    {
        if (!_loadEngine.IsRunning)
        {
            _loadEngine.ResetMetrics();
            _lastLoadSnap = null;
            KpiActualRps.Text = "0 /s";
            KpiTotalHits.Text = "0";
            KpiSuccessRate.Text = "100.0%";
            KpiSuccessRate.Foreground = BrushEmerald;
            KpiP95Latency.Text = "0.0 ms";
            KpiP95Latency.Foreground = BrushAmber;
            KpiErrorsCount.Text = "0";
            Stat2xxText.Text = Stat3xxText.Text = Stat429Text.Text = Stat4xxText.Text = Stat5xxText.Text = StatNetErrText.Text = "0";
            ProgressFillBar.Width = 0;
            TimerStatusText.Text = "Ready to start benchmark";
        }
        _pingService.ResetStats();
        RpsChart.Clear();
        LoadLatencyChart.Clear();
        PingChart.Clear();
        AppendLog("[System] Charts and counters cleared.");
    }

    private static string FormatClock(int totalSeconds)
    {
        if (totalSeconds < 0) totalSeconds = 0;
        int mins = totalSeconds / 60;
        int secs = totalSeconds % 60;
        return $"{mins:D2}:{secs:D2}";
    }

    private void MainWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        _uiTimer.Stop();
        _pingService.Dispose();
        _loadEngine.Dispose();
    }
}

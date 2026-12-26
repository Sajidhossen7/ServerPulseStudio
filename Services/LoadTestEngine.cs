using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Text;

namespace ServerPulseStudio.Services;

public sealed class LoadTestConfig
{
    public string TargetUrl { get; init; } = "http://127.0.0.1:8080/";
    public string HttpMethod { get; init; } = "GET";
    public string PostBody { get; init; } = "";
    public bool IsRampMode { get; init; } = false;
    public int StartRps { get; init; } = 25;
    public int TargetRps { get; init; } = 300;
    public int DurationSeconds { get; init; } = 60;
    public long MaxTotalHits { get; init; } = 0; // 0 = unlimited until duration ends
    public int MaxConcurrency { get; init; } = 250;
    public int TimeoutSeconds { get; init; } = 10;
    public bool CacheBust { get; init; } = true;
    public bool DiscardBody { get; init; } = true;
    public bool AutoAbortOnHighErrors { get; init; } = true;
    public bool PcEcoGuard { get; init; } = true;
}

public sealed class LoadTestSnapshot
{
    public bool IsRunning { get; init; }
    public double ElapsedSeconds { get; init; }
    public double TotalDurationSeconds { get; init; }
    public int CurrentTargetRps { get; init; }
    public double CurrentActualRps { get; init; }
    public double CurrentErrorRps { get; init; }
    public double OverallAvgRps { get; init; }

    public long TotalSent { get; init; }
    public long TotalCompleted { get; init; }
    public int InFlight { get; init; }
    public long DroppedByBackpressure { get; init; }

    public long Count2xx { get; init; }
    public long Count3xx { get; init; }
    public long Count429 { get; init; }
    public long Count4xx { get; init; }
    public long Count5xx { get; init; }
    public long CountTimeoutOrNetErr { get; init; }

    public double AvgLatencyMs { get; init; }
    public double P50LatencyMs { get; init; }
    public double P95LatencyMs { get; init; }
    public double P99LatencyMs { get; init; }
    public double MaxLatencyMs { get; init; }

    public double WindowAvgLatencyMs { get; init; }
    public double WindowP95LatencyMs { get; init; }

    public string StopReason { get; init; } = "";
}

public sealed class LoadTestEngine : IDisposable
{
    private const int OverallRingSize = 4096;
    private const int OverallRingMask = OverallRingSize - 1;
    private const int WindowRingSize = 1024;
    private const int WindowRingMask = WindowRingSize - 1;

    private readonly double[] _overallLatencies = new double[OverallRingSize];
    private readonly double[] _windowLatencies = new double[WindowRingSize];
    private readonly double[] _sortScratchOverall = new double[OverallRingSize];
    private readonly double[] _sortScratchWindow = new double[WindowRingSize];

    private long _overallWriteIdx;
    private int _windowWriteCount;

    private long _totalSent;
    private long _totalCompleted;
    private int _inFlight;
    private long _droppedBackpressure;

    private long _c2xx;
    private long _c3xx;
    private long _c429;
    private long _c4xx;
    private long _c5xx;
    private long _cNetErr;

    private long _latencyMicrosSum;
    private long _maxLatencyMicros;

    // Delta tracking for per-window RPS calculation
    private long _prevCompleted;
    private long _prevErrors;
    private long _prevSampleTicks;

    private volatile int _currentTargetRps;
    private volatile bool _isRunning;
    private volatile string _stopReason = "";

    private long _runStartTicks;
    private double _lastElapsedSeconds;
    private LoadTestConfig _activeConfig = new();

    private CancellationTokenSource? _cts;
    private Task? _coordinatorTask;

    public bool IsRunning => _isRunning;

    public void ResetMetrics()
    {
        Interlocked.Exchange(ref _overallWriteIdx, 0);
        Interlocked.Exchange(ref _windowWriteCount, 0);
        Interlocked.Exchange(ref _totalSent, 0);
        Interlocked.Exchange(ref _totalCompleted, 0);
        Interlocked.Exchange(ref _inFlight, 0);
        Interlocked.Exchange(ref _droppedBackpressure, 0);
        Interlocked.Exchange(ref _c2xx, 0);
        Interlocked.Exchange(ref _c3xx, 0);
        Interlocked.Exchange(ref _c429, 0);
        Interlocked.Exchange(ref _c4xx, 0);
        Interlocked.Exchange(ref _c5xx, 0);
        Interlocked.Exchange(ref _cNetErr, 0);
        Interlocked.Exchange(ref _latencyMicrosSum, 0);
        Interlocked.Exchange(ref _maxLatencyMicros, 0);

        _prevCompleted = 0;
        _prevErrors = 0;
        _prevSampleTicks = Stopwatch.GetTimestamp();
        _currentTargetRps = 0;
        _lastElapsedSeconds = 0;
        _stopReason = "";
    }

    public void Start(LoadTestConfig config)
    {
        if (_isRunning) return;

        _activeConfig = config;
        ResetMetrics();

        _cts = new CancellationTokenSource();
        _runStartTicks = Stopwatch.GetTimestamp();
        _prevSampleTicks = _runStartTicks;
        _isRunning = true;
        _stopReason = "Running";

        _coordinatorTask = Task.Run(() => RunCoordinatorAsync(config, _cts.Token));
    }

    public void Stop(string reason = "Stopped by User")
    {
        if (!_isRunning) return;
        _stopReason = reason;
        try { _cts?.Cancel(); } catch { /* ignore */ }
    }

    private async Task RunCoordinatorAsync(LoadTestConfig cfg, CancellationToken ct)
    {
        int workers = Math.Clamp(cfg.MaxConcurrency, 1, 1000);
        int targetPeakRps = Math.Clamp(cfg.TargetRps, 1, 5000);
        int startRps = cfg.IsRampMode ? Math.Clamp(cfg.StartRps, 1, targetPeakRps) : targetPeakRps;
        int durationSec = Math.Clamp(cfg.DurationSeconds, 5, 3600);

        // Eco-Guard limits worker burst pool to what is actually needed for the target rate
        if (cfg.PcEcoGuard)
        {
            int sensibleCap = Math.Clamp(targetPeakRps * 2, 16, workers);
            workers = Math.Min(workers, sensibleCap);
        }

        using var handler = new SocketsHttpHandler
        {
            MaxConnectionsPerServer = workers,
            PooledConnectionLifetime = TimeSpan.FromMinutes(3),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(45),
            EnableMultipleHttp2Connections = true,
            UseCookies = false,
            UseProxy = false,
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = TimeSpan.FromSeconds(Math.Min(cfg.TimeoutSeconds, 8)),
            SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = static (_, _, _, _) => true
            }
        };

        using var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(Math.Clamp(cfg.TimeoutSeconds, 1, 60))
        };
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "ServerPulseStudio/1.0 (Performance-Benchmark)");
        if (cfg.CacheBust)
        {
            client.DefaultRequestHeaders.TryAddWithoutValidation("Cache-Control", "no-cache, no-store");
            client.DefaultRequestHeaders.TryAddWithoutValidation("Pragma", "no-cache");
        }

        using var rateGate = new SemaphoreSlim(0, workers * 4);
        using var workerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        CancellationToken wToken = workerCts.Token;

        string baseUrl = cfg.TargetUrl.Trim();
        string separator = baseUrl.Contains('?') ? "&_cb=" : "?_cb=";
        HttpMethod method = cfg.HttpMethod.ToUpperInvariant() switch
        {
            "HEAD" => HttpMethod.Head,
            "POST" => HttpMethod.Post,
            _ => HttpMethod.Get
        };
        byte[]? postBytes = method == HttpMethod.Post && !string.IsNullOrEmpty(cfg.PostBody)
            ? Encoding.UTF8.GetBytes(cfg.PostBody)
            : null;

        // Spawn fixed async worker pool (zero Task.Run per HTTP request!)
        var workerTasks = new Task[workers];
        long runStamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        for (int i = 0; i < workers; i++)
        {
            workerTasks[i] = WorkerLoopAsync(
                client, rateGate, baseUrl, separator, runStamp,
                method, postBytes, cfg.CacheBust, cfg.DiscardBody, wToken);
        }

        // High-precision 25ms drift-free token pacer
        double fractionalCredits = 0.0;
        long prevPacerTicks = Stopwatch.GetTimestamp();
        long scheduledTotal = 0;

        try
        {
            using var pacer = new PeriodicTimer(TimeSpan.FromMilliseconds(25));
            while (await pacer.WaitForNextTickAsync(wToken).ConfigureAwait(false))
            {
                long nowTicks = Stopwatch.GetTimestamp();
                double elapsedSec = Stopwatch.GetElapsedTime(_runStartTicks, nowTicks).TotalSeconds;
                double dt = Stopwatch.GetElapsedTime(prevPacerTicks, nowTicks).TotalSeconds;
                prevPacerTicks = nowTicks;
                _lastElapsedSeconds = elapsedSec;

                if (elapsedSec >= durationSec)
                {
                    _stopReason = "Duration Completed";
                    break;
                }

                // Auto-Abort guard if server error rate exceeds 25% after 15s warm-up
                if (cfg.AutoAbortOnHighErrors && elapsedSec >= 15.0)
                {
                    long done = Interlocked.Read(ref _totalCompleted);
                    if (done >= 60)
                    {
                        long ok = Interlocked.Read(ref _c2xx) + Interlocked.Read(ref _c3xx);
                        double errRatio = 1.0 - ((double)ok / done);
                        if (errRatio > 0.25)
                        {
                            _stopReason = $"Auto-Stopped: Error Rate {errRatio * 100:F1}% (>25%)";
                            break;
                        }
                    }
                }

                double progress = Math.Clamp(elapsedSec / durationSec, 0.0, 1.0);
                double desiredRps = cfg.IsRampMode
                    ? startRps + ((targetPeakRps - startRps) * progress)
                    : targetPeakRps;

                _currentTargetRps = (int)Math.Round(desiredRps);

                fractionalCredits += desiredRps * dt;
                int toSchedule = (int)fractionalCredits;
                if (toSchedule <= 0) continue;
                fractionalCredits -= toSchedule;

                // Enforce optional total hit limit
                if (cfg.MaxTotalHits > 0)
                {
                    long remainingHits = cfg.MaxTotalHits - scheduledTotal;
                    if (remainingHits <= 0)
                    {
                        _stopReason = $"Reached Target Hit Limit ({cfg.MaxTotalHits:N0})";
                        break;
                    }
                    if (toSchedule > remainingHits)
                    {
                        toSchedule = (int)remainingHits;
                    }
                }

                // Backpressure protection: never queue unbounded tokens if workers are saturated
                int maxQueue = workers * 2;
                int availableQueueSlots = Math.Max(0, maxQueue - rateGate.CurrentCount);
                int actualRelease = Math.Min(toSchedule, availableQueueSlots);
                int dropped = toSchedule - actualRelease;

                if (dropped > 0)
                {
                    Interlocked.Add(ref _droppedBackpressure, dropped);
                }

                if (actualRelease > 0)
                {
                    scheduledTotal += actualRelease;
                    rateGate.Release(actualRelease);
                }

                if (cfg.MaxTotalHits > 0 && scheduledTotal >= cfg.MaxTotalHits)
                {
                    // Wait briefly for in-flight requests to finish
                    var drainStart = Stopwatch.GetTimestamp();
                    while (Interlocked.CompareExchange(ref _inFlight, 0, 0) > 0 &&
                           Stopwatch.GetElapsedTime(drainStart).TotalSeconds < Math.Min(cfg.TimeoutSeconds, 5))
                    {
                        await Task.Delay(50, wToken).ConfigureAwait(false);
                    }
                    _stopReason = $"Reached Target Hit Limit ({cfg.MaxTotalHits:N0})";
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            if (_stopReason == "Running") _stopReason = "Stopped by User";
        }
        finally
        {
            _lastElapsedSeconds = Math.Min(
                Stopwatch.GetElapsedTime(_runStartTicks).TotalSeconds,
                durationSec);
            _currentTargetRps = 0;

            try { workerCts.Cancel(); } catch { /* ignore */ }
            try { await Task.WhenAll(workerTasks).ConfigureAwait(false); } catch { /* ignore */ }

            _isRunning = false;
        }
    }

    private async Task WorkerLoopAsync(
        HttpClient client,
        SemaphoreSlim rateGate,
        string baseUrl,
        string cbSeparator,
        long runStamp,
        HttpMethod method,
        byte[]? postBytes,
        bool cacheBust,
        bool discardBody,
        CancellationToken ct)
    {
        byte[] drainScratch = discardBody ? Array.Empty<byte>() : new byte[8192];

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await rateGate.WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            long seq = Interlocked.Increment(ref _totalSent);
            Interlocked.Increment(ref _inFlight);

            string reqUrl = cacheBust
                ? string.Concat(baseUrl, cbSeparator, runStamp.ToString(), "_", seq.ToString())
                : baseUrl;

            long t0 = Stopwatch.GetTimestamp();
            int statusCode = 0;

            try
            {
                using var req = new HttpRequestMessage(method, reqUrl);
                if (postBytes is not null)
                {
                    req.Content = new ByteArrayContent(postBytes);
                    req.Content.Headers.TryAddWithoutValidation("Content-Type", "application/json");
                }

                using HttpResponseMessage resp = await client
                    .SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct)
                    .ConfigureAwait(false);

                statusCode = (int)resp.StatusCode;

                // Fast zero-allocation drain to Stream.Null keeps TLS/TCP socket warm in keep-alive pool!
                if (method != HttpMethod.Head && resp.Content is not null)
                {
                    long? contentLen = resp.Content.Headers.ContentLength;
                    if (!discardBody || contentLen is null or <= 131072)
                    {
                        await using Stream bodyStream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                        if (discardBody)
                        {
                            await bodyStream.CopyToAsync(Stream.Null, 16384, ct).ConfigureAwait(false);
                        }
                        else
                        {
                            while (await bodyStream.ReadAsync(drainScratch, ct).ConfigureAwait(false) > 0) { }
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                Interlocked.Decrement(ref _inFlight);
                break;
            }
            catch
            {
                statusCode = 0; // Timeout, connection refused, SSL error, or reset
            }

            double latencyMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            Interlocked.Decrement(ref _inFlight);
            RecordResult(statusCode, latencyMs);
        }
    }

    private void RecordResult(int status, double latencyMs)
    {
        if (status == 0) Interlocked.Increment(ref _cNetErr);
        else if (status >= 200 && status < 300) Interlocked.Increment(ref _c2xx);
        else if (status >= 300 && status < 400) Interlocked.Increment(ref _c3xx);
        else if (status == 429) Interlocked.Increment(ref _c429);
        else if (status >= 400 && status < 500) Interlocked.Increment(ref _c4xx);
        else Interlocked.Increment(ref _c5xx);

        Interlocked.Increment(ref _totalCompleted);

        long micros = (long)(latencyMs * 1000.0);
        Interlocked.Add(ref _latencyMicrosSum, micros);

        // Lock-free atomic max update
        long currentMax = Interlocked.Read(ref _maxLatencyMicros);
        while (micros > currentMax)
        {
            long prev = Interlocked.CompareExchange(ref _maxLatencyMicros, micros, currentMax);
            if (prev == currentMax) break;
            currentMax = prev;
        }

        long oIdx = Interlocked.Increment(ref _overallWriteIdx) - 1;
        _overallLatencies[oIdx & OverallRingMask] = latencyMs;

        int wIdx = Interlocked.Increment(ref _windowWriteCount) - 1;
        _windowLatencies[wIdx & WindowRingMask] = latencyMs;
    }

    public LoadTestSnapshot CaptureSnapshot()
    {
        long nowTicks = Stopwatch.GetTimestamp();
        double dt = Math.Max(0.05, Stopwatch.GetElapsedTime(_prevSampleTicks, nowTicks).TotalSeconds);
        _prevSampleTicks = nowTicks;

        long completed = Interlocked.Read(ref _totalCompleted);
        long c2 = Interlocked.Read(ref _c2xx);
        long c3 = Interlocked.Read(ref _c3xx);
        long c429 = Interlocked.Read(ref _c429);
        long c4 = Interlocked.Read(ref _c4xx);
        long c5 = Interlocked.Read(ref _c5xx);
        long cNet = Interlocked.Read(ref _cNetErr);

        long totalErrors = c429 + c4 + c5 + cNet;

        long deltaCompleted = Math.Max(0, completed - _prevCompleted);
        long deltaErrors = Math.Max(0, totalErrors - _prevErrors);
        _prevCompleted = completed;
        _prevErrors = totalErrors;

        double actualRps = _isRunning ? deltaCompleted / dt : 0.0;
        double errRps = _isRunning ? deltaErrors / dt : 0.0;

        double elapsed = _isRunning
            ? Stopwatch.GetElapsedTime(_runStartTicks, nowTicks).TotalSeconds
            : _lastElapsedSeconds;

        double overallAvgRps = elapsed > 0.2 ? completed / elapsed : 0.0;
        double avgLatencyMs = completed > 0
            ? (Interlocked.Read(ref _latencyMicrosSum) / 1000.0) / completed
            : 0.0;
        double maxLatencyMs = Interlocked.Read(ref _maxLatencyMicros) / 1000.0;

        // Overall percentiles from ring buffer
        int overallSamples = (int)Math.Min(Interlocked.Read(ref _overallWriteIdx), OverallRingSize);
        double p50 = 0, p95 = 0, p99 = 0;
        if (overallSamples > 0)
        {
            Array.Copy(_overallLatencies, _sortScratchOverall, overallSamples);
            Array.Sort(_sortScratchOverall, 0, overallSamples);
            p50 = Percentile(_sortScratchOverall, overallSamples, 0.50);
            p95 = Percentile(_sortScratchOverall, overallSamples, 0.95);
            p99 = Percentile(_sortScratchOverall, overallSamples, 0.99);
        }

        // Window percentiles from recent 500ms buffer
        int rawWinCount = Interlocked.Exchange(ref _windowWriteCount, 0);
        int winSamples = Math.Min(rawWinCount, WindowRingSize);
        double winAvg = 0, winP95 = 0;
        if (winSamples > 0)
        {
            Array.Copy(_windowLatencies, _sortScratchWindow, winSamples);
            Array.Sort(_sortScratchWindow, 0, winSamples);
            double sum = 0;
            for (int i = 0; i < winSamples; i++) sum += _sortScratchWindow[i];
            winAvg = sum / winSamples;
            winP95 = Percentile(_sortScratchWindow, winSamples, 0.95);
        }

        return new LoadTestSnapshot
        {
            IsRunning = _isRunning,
            ElapsedSeconds = elapsed,
            TotalDurationSeconds = _activeConfig.DurationSeconds,
            CurrentTargetRps = _isRunning ? _currentTargetRps : 0,
            CurrentActualRps = actualRps,
            CurrentErrorRps = errRps,
            OverallAvgRps = overallAvgRps,
            TotalSent = Interlocked.Read(ref _totalSent),
            TotalCompleted = completed,
            InFlight = Math.Max(0, Interlocked.CompareExchange(ref _inFlight, 0, 0)),
            DroppedByBackpressure = Interlocked.Read(ref _droppedBackpressure),
            Count2xx = c2,
            Count3xx = c3,
            Count429 = c429,
            Count4xx = c4,
            Count5xx = c5,
            CountTimeoutOrNetErr = cNet,
            AvgLatencyMs = avgLatencyMs,
            P50LatencyMs = p50,
            P95LatencyMs = p95,
            P99LatencyMs = p99,
            MaxLatencyMs = maxLatencyMs,
            WindowAvgLatencyMs = winAvg,
            WindowP95LatencyMs = winP95,
            StopReason = _stopReason
        };
    }

    private static double Percentile(double[] sorted, int count, double p)
    {
        if (count <= 0) return 0;
        double idx = p * (count - 1);
        int lo = (int)Math.Floor(idx);
        int hi = (int)Math.Ceiling(idx);
        if (lo == hi) return sorted[lo];
        return sorted[lo] + ((sorted[hi] - sorted[lo]) * (idx - lo));
    }

    public void Dispose()
    {
        Stop("Disposed");
        _cts?.Dispose();
    }
}

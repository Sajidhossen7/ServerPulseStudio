using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;

namespace ServerPulseStudio.Services;

public sealed class PingSample
{
    public DateTime Timestamp { get; init; }
    public string Host { get; init; } = "";
    public int Port { get; init; }

    public bool TcpSuccess { get; init; }
    public double TcpMs { get; init; }

    public bool HttpSuccess { get; init; }
    public double HttpMs { get; init; }
    public int HttpStatus { get; init; }

    public bool IcmpSuccess { get; init; }
    public double IcmpMs { get; init; }

    public double MinTcpMs { get; init; }
    public double AvgTcpMs { get; init; }
    public double MaxTcpMs { get; init; }
    public double JitterMs { get; init; }
    public double LossPercent { get; init; }
    public double BaselineTcpMs { get; init; }
    public double DeltaFromBaselineMs { get; init; }
    public string StatusSummary { get; init; } = "";
}

public sealed class PingMonitorService : IDisposable
{
    private CancellationTokenSource? _cts;
    private Task? _loopTask;
    private volatile bool _isRunning;

    private long _totalProbes;
    private long _failedProbes;
    private long _successProbes;
    private double _sumTcpMs;
    private double _minTcpMs = double.MaxValue;
    private double _maxTcpMs;
    private double _prevTcpMs = -1;
    private double _jitterEma;

    private double _baselineSum;
    private int _baselineCount;
    private double _baselineTcpMs;

    public bool IsRunning => _isRunning;
    public event Action<PingSample>? SampleReceived;

    public void ResetStats()
    {
        _totalProbes = 0;
        _failedProbes = 0;
        _successProbes = 0;
        _sumTcpMs = 0;
        _minTcpMs = double.MaxValue;
        _maxTcpMs = 0;
        _prevTcpMs = -1;
        _jitterEma = 0;
        _baselineSum = 0;
        _baselineCount = 0;
        _baselineTcpMs = 0;
    }

    public void Start(
        Func<(string Host, int Port, string FullUrl, bool IncludeHttpProbe, bool IsLoadRunning)> targetProvider,
        int intervalMs = 1000)
    {
        if (_isRunning) return;

        _cts = new CancellationTokenSource();
        _isRunning = true;
        int clampedInterval = Math.Clamp(intervalMs, 300, 5000);

        _loopTask = Task.Run(() => RunLoopAsync(targetProvider, clampedInterval, _cts.Token));
    }

    public void Stop()
    {
        if (!_isRunning) return;
        try { _cts?.Cancel(); } catch { /* ignore */ }
        _isRunning = false;
    }

    private async Task RunLoopAsync(
        Func<(string Host, int Port, string FullUrl, bool IncludeHttpProbe, bool IsLoadRunning)> targetProvider,
        int intervalMs,
        CancellationToken ct)
    {
        using var handler = new SocketsHttpHandler
        {
            MaxConnectionsPerServer = 2,
            PooledConnectionLifetime = TimeSpan.FromSeconds(30),
            UseCookies = false,
            UseProxy = false,
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = TimeSpan.FromSeconds(3),
            SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = static (_, _, _, _) => true
            }
        };

        using var httpClient = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(4)
        };
        httpClient.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "ServerPulseStudio/1.0 (Latency-Probe)");
        httpClient.DefaultRequestHeaders.TryAddWithoutValidation("Cache-Control", "no-cache");

        try
        {
            // Fire immediate first sample, then tick at fixed interval
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(intervalMs));
            do
            {
                if (ct.IsCancellationRequested) break;

                var (host, port, fullUrl, includeHttp, isLoadRunning) = targetProvider();
                if (string.IsNullOrWhiteSpace(host) || port <= 0 || port > 65535)
                {
                    continue;
                }

                // Run TCP Port Handshake, HTTP TTFB Probe, and ICMP Network Ping concurrently
                Task<(bool Ok, double Ms)> tcpTask = ProbeTcpPortAsync(host, port, ct);
                Task<(bool Ok, double Ms, int Status)> httpTask = includeHttp
                    ? ProbeHttpTtfbAsync(httpClient, fullUrl, ct)
                    : Task.FromResult((false, 0.0, 0));
                Task<(bool Ok, double Ms)> icmpTask = ProbeIcmpAsync(host);

                await Task.WhenAll(tcpTask, httpTask, icmpTask).ConfigureAwait(false);

                var tcp = tcpTask.Result;
                var http = httpTask.Result;
                var icmp = icmpTask.Result;

                _totalProbes++;
                if (tcp.Ok)
                {
                    _successProbes++;
                    _sumTcpMs += tcp.Ms;
                    if (tcp.Ms < _minTcpMs) _minTcpMs = tcp.Ms;
                    if (tcp.Ms > _maxTcpMs) _maxTcpMs = tcp.Ms;

                    if (_prevTcpMs >= 0)
                    {
                        double diff = Math.Abs(tcp.Ms - _prevTcpMs);
                        _jitterEma = _jitterEma == 0 ? diff : (_jitterEma * 0.75) + (diff * 0.25);
                    }
                    _prevTcpMs = tcp.Ms;

                    // Capture idle baseline from first 5 clean samples (or while load is off and baseline not set)
                    if (!isLoadRunning && _baselineCount < 5)
                    {
                        _baselineSum += tcp.Ms;
                        _baselineCount++;
                        _baselineTcpMs = _baselineSum / _baselineCount;
                    }
                    else if (_baselineCount == 0)
                    {
                        // If started mid-load, seed initial reference
                        _baselineSum = tcp.Ms;
                        _baselineCount = 1;
                        _baselineTcpMs = tcp.Ms;
                    }
                }
                else
                {
                    _failedProbes++;
                }

                double avgTcp = _successProbes > 0 ? _sumTcpMs / _successProbes : 0;
                double minTcp = _successProbes > 0 && _minTcpMs < double.MaxValue ? _minTcpMs : 0;
                double lossPct = _totalProbes > 0 ? (_failedProbes * 100.0) / _totalProbes : 0;
                double currentRef = tcp.Ok ? tcp.Ms : 0;
                double delta = (_baselineTcpMs > 0 && tcp.Ok) ? (currentRef - _baselineTcpMs) : 0;

                string summary;
                if (!tcp.Ok)
                {
                    summary = $"Port :{port} TIMEOUT / UNREACHABLE";
                }
                else if (includeHttp && http.Status >= 500)
                {
                    summary = $"Port :{port} TCP {tcp.Ms:F1}ms, HTTP {http.Status} Server Error!";
                }
                else if (includeHttp && http.Status == 429)
                {
                    summary = $"Port :{port} Rate-Limited (HTTP 429) • TCP {tcp.Ms:F1}ms";
                }
                else if (delta > Math.Max(80, _baselineTcpMs * 1.5))
                {
                    summary = $"Latency Rising (+{delta:F0}ms above baseline)";
                }
                else
                {
                    summary = $"Healthy • Port :{port} responding normally";
                }

                var sample = new PingSample
                {
                    Timestamp = DateTime.Now,
                    Host = host,
                    Port = port,
                    TcpSuccess = tcp.Ok,
                    TcpMs = tcp.Ms,
                    HttpSuccess = http.Ok,
                    HttpMs = http.Ms,
                    HttpStatus = http.Status,
                    IcmpSuccess = icmp.Ok,
                    IcmpMs = icmp.Ms,
                    MinTcpMs = minTcp,
                    AvgTcpMs = avgTcp,
                    MaxTcpMs = _maxTcpMs,
                    JitterMs = _jitterEma,
                    LossPercent = lossPct,
                    BaselineTcpMs = _baselineTcpMs,
                    DeltaFromBaselineMs = delta,
                    StatusSummary = summary
                };

                SampleReceived?.Invoke(sample);

            } while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
            // Expected on stop
        }
        finally
        {
            _isRunning = false;
        }
    }

    private static async Task<(bool Ok, double Ms)> ProbeTcpPortAsync(string host, int port, CancellationToken ct)
    {
        using var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(3000);

        long t0 = Stopwatch.GetTimestamp();
        try
        {
            await socket.ConnectAsync(host, port, timeoutCts.Token).ConfigureAwait(false);
            double ms = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            try { socket.Shutdown(SocketShutdown.Both); } catch { /* ignore */ }
            return (true, ms);
        }
        catch
        {
            return (false, 0.0);
        }
    }

    private static async Task<(bool Ok, double Ms, int Status)> ProbeHttpTtfbAsync(
        HttpClient client, string fullUrl, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(3500);

        string sep = fullUrl.Contains('?') ? "&_ping=" : "?_ping=";
        string probeUrl = string.Concat(fullUrl, sep, Stopwatch.GetTimestamp().ToString());

        long t0 = Stopwatch.GetTimestamp();
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, probeUrl);
            using HttpResponseMessage resp = await client
                .SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token)
                .ConfigureAwait(false);

            double ms = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            int code = (int)resp.StatusCode;

            if (resp.Content is not null && (resp.Content.Headers.ContentLength is null or <= 65536))
            {
                await using Stream s = await resp.Content.ReadAsStreamAsync(timeoutCts.Token).ConfigureAwait(false);
                await s.CopyToAsync(Stream.Null, 8192, timeoutCts.Token).ConfigureAwait(false);
            }

            return (true, ms, code);
        }
        catch
        {
            return (false, 0.0, 0);
        }
    }

    private static async Task<(bool Ok, double Ms)> ProbeIcmpAsync(string host)
    {
        try
        {
            using var ping = new Ping();
            PingReply reply = await ping.SendPingAsync(host, 2000).ConfigureAwait(false);
            if (reply.Status == IPStatus.Success)
            {
                return (true, Math.Max(0.5, reply.RoundtripTime));
            }
        }
        catch
        {
            // Many servers or networks block ICMP; TCP & HTTP probes still work
        }
        return (false, 0.0);
    }

    public void Dispose()
    {
        Stop();
        _cts?.Dispose();
    }
}

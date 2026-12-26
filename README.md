# ServerPulse Studio

A low-overhead Windows desktop HTTP load benchmark and live multi-layer port ping analyzer built with C# and .NET 10 WPF.

[**Download Windows Release (v1.0.0)**](https://github.com/Sajidhossen7/ServerPulseStudio/releases/tag/v1.0.0) · [**View Source**](https://github.com/Sajidhossen7/ServerPulseStudio) · [**MIT License**](LICENSE)

![ServerPulse Studio live telemetry dashboard](assets/preview.png)

## What it does

- **Rate-Controlled HTTP Load Benchmarking** — Send constant-rate (`Fixed Hits/Sec`) or linear ramp-up (`Auto Ramp-Up`) HTTP traffic up to `5,000 RPS` using `GET`, `HEAD`, or `POST` requests with configurable duration (`5s`–`60m`), concurrency (`1`–`1,000` workers), timeout, and optional total hit cap.
- **Live Multi-Layer Port & Latency Monitoring** — Concurrently probes target **TCP port handshake** latency, **HTTP Time-to-First-Byte (TTFB)**, and **ICMP network ping** at `0.5s`, `1.0s`, or `2.0s` intervals, tracking idle baseline, baseline delta, min/avg/max, EMA jitter, and packet loss.
- **Zero-Dependency Real-Time Telemetry Charts** — Renders three synchronized 90-sample rolling graphs (Throughput vs Errors, Load Avg/p95 Latency, and Multi-Layer Port Ping) using custom WPF `StreamGeometry` controls refreshed at 2 Hz (`500ms`) for minimal local CPU and RAM impact.
- **Automated Bottleneck Diagnosis & Reporting** — Classifies HTTP responses (`2xx`, `3xx`, `429`, `4xx`, `5xx`, timeouts/network errors), computes live `p50`/`p95`/`p99`/`max` latency percentiles, monitors local PC CPU/RAM footprint, surfaces live diagnosis messages, and exports structured plain-text reports to the clipboard or `.txt`.
- **Safety & Resource Guards** — Includes **PC Eco-Guard & Zero-RAM Body Discard** (drains responses to `Stream.Null` to keep TLS/TCP sockets warm without buffering payloads), **Cache-Busting** (`?_cb=` unique query tokens), **Backpressure Queue Protection**, and **Auto-Stop on Crash** (halts automatically if error rate exceeds 25% after 15 seconds and 60+ completed hits).

## How it is made

ServerPulse Studio targets `net10.0-windows` with WPF and uses **zero third-party NuGet packages** — everything is built directly on the .NET 10 BCL (`SocketsHttpHandler`, `PeriodicTimer`, `Socket`, `Ping`, `Stopwatch`, and WPF `DrawingContext`).

The load engine ([`Services/LoadTestEngine.cs`](Services/LoadTestEngine.cs)) allocates a fixed pool of async workers gated by a `SemaphoreSlim` token bucket driven by a 25ms drift-free `PeriodicTimer` pacer rather than spawning a task per request. Telemetry counters use lock-free `Interlocked` operations alongside power-of-two ring buffers (`4,096` overall samples and `1,024` per-window samples) with reusable sort scratch buffers so percentile calculations stay allocation-free.

The port monitor ([`Services/PingMonitorService.cs`](Services/PingMonitorService.cs)) runs independently from the load generator so you can observe baseline latency before a test, impact during load, and post-load recovery after traffic stops. Charts ([`Controls/LiveTelemetryChart.cs`](Controls/LiveTelemetryChart.cs)) pre-freeze all brushes, pens, and gradient fills and draw directly via `OnRender` with frozen `StreamGeometry` paths.

An optional lightweight WinForms launcher ([`Launcher/Launcher.cs`](Launcher/Launcher.cs)) forwards execution to `app\ServerPulseStudio.Core.exe` (falling back to local `bin\Release` or `bin\Debug` builds) so packaged Windows releases can be launched from a single root executable with the application icon.

## Quick start (Prebuilt Windows Release)

1. Install the [.NET 10 Desktop Runtime (x64)](https://dotnet.microsoft.com/en-us/download/dotnet/10.0) on Windows.
2. Download and extract `ServerPulseStudio-v1.0.0-win-x64.zip` from [**GitHub Releases**](https://github.com/Sajidhossen7/ServerPulseStudio/releases/tag/v1.0.0).
3. Run `ServerPulseStudio.exe` (or `app\ServerPulseStudio.Core.exe` directly).

## Build and run locally from source

### Prerequisites

- Windows 10/11 (x64)
- [.NET 10 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/10.0) (`10.0.x`)

### Run directly

```powershell
git clone https://github.com/Sajidhossen7/ServerPulseStudio.git
cd ServerPulseStudio
dotnet run -c Release
```

### Build portable bundle (core + optional launcher)

```powershell
# Publish the WPF core executable into ./app
dotnet publish -c Release -o .\app

# Optional: compile the root ServerPulseStudio.exe launcher using built-in Windows csc.exe
C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe `
  /target:winexe /optimize+ /out:ServerPulseStudio.exe `
  /win32icon:app.ico /reference:System.Windows.Forms.dll `
  Launcher\Launcher.cs
```

### Runtime & network behavior

- **Default Target**: Pre-configured to `http://127.0.0.1:8080/` so accidental clicks stay local. Paste any `http://` or `https://` URL into the Host field (or click **Paste Full URL**) to auto-populate protocol, host, port, and endpoint path.
- **TLS Certificates**: Both `LoadTestEngine` and `PingMonitorService` accept self-signed/untrusted TLS certificates so internal staging servers and custom HTTPS ports can be benchmarked without modifying the system trust store.
- **ICMP Ping**: If a target host or firewall filters ICMP echo requests, TCP port handshake and HTTP TTFB probes continue operating normally while ICMP reports `N/A`.
- **Offline / Self-Contained Build**: No external API keys, environment variables, or third-party package feeds are required.

## Project structure

```text
ServerPulseStudio/
├── App.xaml                       # WPF application entry point
├── App.xaml.cs                    # WPF application code-behind
├── AssemblyInfo.cs                # WPF theme assembly metadata
├── MainWindow.xaml                # Dark telemetry dashboard layout & styles
├── MainWindow.xaml.cs             # UI state, 2 Hz telemetry refresh, diagnosis & report export
├── ServerPulseStudio.csproj       # .NET 10 WPF project definition (zero NuGet deps)
├── app.ico                        # Windows application icon
├── Controls/
│   └── LiveTelemetryChart.cs      # Custom StreamGeometry multi-series real-time chart control
├── Services/
│   ├── LoadTestEngine.cs          # Token-paced async HTTP load engine & ring-buffer metrics
│   └── PingMonitorService.cs      # Concurrent TCP handshake, HTTP TTFB & ICMP latency monitor
├── Launcher/
│   └── Launcher.cs                # Lightweight Windows wrapper forwarding to app/ServerPulseStudio.Core.exe
├── assets/
│   └── preview.png                # Screenshot captured from the live running application
├── .gitignore
├── LICENSE
└── README.md
```

## Responsible use

ServerPulse Studio is intended strictly for performance benchmarking, latency profiling, and capacity testing against servers, services, and infrastructure that you own or have explicit permission to test.

## License

Released under the [MIT License](LICENSE).

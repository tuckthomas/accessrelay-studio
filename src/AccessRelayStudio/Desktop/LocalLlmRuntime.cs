using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using AccessRelayStudio.Core;

namespace AccessRelayStudio.Desktop;

/// <summary>Manages a local llama-server.exe process bound to 127.0.0.1 with an ephemeral port and per-session API key.</summary>
internal sealed class LocalLlmRuntime(InstalledAudioModels models, HttpClient http) : IDisposable
{
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private readonly object _timerGate = new();
    private Process? _process;
    private Timer? _idleTimer;
    private string? _loadedModelId;
    private string? _loadedModelName;
    private string _baseUrl = "";
    private string _apiKey = "";
    private string _state = "stopped";
    private string? _lastError;
    private string? _lastVramWarning;
    private int _activeRequests;
    private TimeSpan _idleTimeout = TimeSpan.FromMinutes(10);
    private bool _disposed;

    internal string? LoadedModelId => _loadedModelId;
    internal string? LoadedModelName => _loadedModelName;
    internal string ServerState => _state;
    internal string? LastError => _lastError;
    internal string? LastVramWarning => _lastVramWarning;
    internal bool IsRunning => _process is { HasExited: false } && _baseUrl.Length > 0;

    internal async Task<(string BaseUrl, string ApiKey, string? StartupWarning)> EnsureRunningAsync(
        InstalledAudioModel model,
        int contextLength,
        int gpuLayers,
        int idleUnloadMinutes,
        PcHardware hardware,
        Action<string>? statusCallback,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _idleTimeout = idleUnloadMinutes <= 0 ? Timeout.InfiniteTimeSpan : TimeSpan.FromMinutes(idleUnloadMinutes);
            if (_process is { HasExited: false } && _loadedModelId == model.Id && _baseUrl.Length > 0)
            {
                StopIdleTimer();
                return (_baseUrl, _apiKey, null);
            }

            await StopInternalAsync().ConfigureAwait(false);
            _lastError = null;
            _state = "starting";
            string? startupWarning = ModelHardware.CheckAvailableGpuVramWarning(model.TotalBytes, hardware);
            _lastVramWarning = startupWarning;

            if (!models.HasLlmEngine)
            {
                statusCallback?.Invoke($"Downloading llama.cpp runtime ({LlmEnginePackage.Version})…");
                var client = new ModelHubClient(http);
                await models.EnsureLlmEngineAsync(client, null, cancellationToken).ConfigureAwait(false);
            }

            string weights = models.WeightsPath(model);
            if (!File.Exists(weights))
                throw new FileNotFoundException($"Model file is missing for {model.Name}. Reinstall it from Marketplace.");

            int port = AllocateLoopbackPort();
            string apiKey = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));
            int resolvedGpuLayers = ResolveGpuLayers(model.TotalBytes, gpuLayers, hardware);

            var start = new ProcessStartInfo(models.LlmServerPath)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = models.LlmEngineDirectory
            };
            start.ArgumentList.Add("-m");
            start.ArgumentList.Add(weights);
            start.ArgumentList.Add("--host");
            start.ArgumentList.Add("127.0.0.1");
            start.ArgumentList.Add("--port");
            start.ArgumentList.Add(port.ToString());
            start.ArgumentList.Add("--api-key");
            start.ArgumentList.Add(apiKey);
            start.ArgumentList.Add("-c");
            start.ArgumentList.Add(Math.Clamp(contextLength, 1024, 131072).ToString());
            start.ArgumentList.Add("-ngl");
            start.ArgumentList.Add(resolvedGpuLayers.ToString());
            start.ArgumentList.Add("--jinja");

            statusCallback?.Invoke($"Starting {model.Name}…");
            var process = Process.Start(start) ?? throw new InvalidOperationException("Windows could not start llama-server.exe.");
            process.OutputDataReceived += (_, _) => { };
            string tailError = "";
            process.ErrorDataReceived += (_, e) =>
            {
                if (!string.IsNullOrWhiteSpace(e.Data))
                    tailError = e.Data.Length > 300 ? e.Data[^300..] : e.Data;
            };
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            _process = process;
            _baseUrl = $"http://127.0.0.1:{port}";
            _apiKey = apiKey;
            _loadedModelId = model.Id;
            _loadedModelName = model.Name;

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromMinutes(3));
            while (!deadline.IsCancellationRequested)
            {
                if (process.HasExited)
                    throw new InvalidOperationException($"The local LLM server exited unexpectedly (code {process.ExitCode}). {tailError}");
                try
                {
                    using var req = new HttpRequestMessage(HttpMethod.Get, _baseUrl + "/health");
                    using var res = await http.SendAsync(req, deadline.Token).ConfigureAwait(false);
                    if (res.IsSuccessStatusCode)
                    {
                        _state = "running";
                        if (Volatile.Read(ref _activeRequests) == 0) ScheduleIdleTimer();
                        return (_baseUrl, _apiKey, startupWarning);
                    }
                }
                catch (HttpRequestException) { }
                catch (TaskCanceledException) when (!deadline.IsCancellationRequested) { }
                await Task.Delay(350, deadline.Token).ConfigureAwait(false);
            }
            deadline.Token.ThrowIfCancellationRequested();
            throw new TimeoutException("The local LLM server did not become ready in time.");
        }
        catch (Exception error)
        {
            _lastError = error.Message;
            _state = "error";
            await StopInternalAsync().ConfigureAwait(false);
            throw;
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    internal IDisposable EnterRequest()
    {
        Interlocked.Increment(ref _activeRequests);
        StopIdleTimer();
        return new RequestLease(this);
    }

    private void ExitRequest()
    {
        if (Interlocked.Decrement(ref _activeRequests) <= 0)
        {
            Interlocked.Exchange(ref _activeRequests, 0);
            ScheduleIdleTimer();
        }
    }

    private void ScheduleIdleTimer()
    {
        if (_disposed || _idleTimeout == Timeout.InfiniteTimeSpan || !IsRunning) return;
        lock (_timerGate)
        {
            _idleTimer?.Dispose();
            _idleTimer = new Timer(_ => _ = UnloadAsync(), null, _idleTimeout, Timeout.InfiniteTimeSpan);
        }
    }

    private void StopIdleTimer()
    {
        lock (_timerGate)
        {
            _idleTimer?.Dispose();
            _idleTimer = null;
        }
    }

    internal async Task UnloadAsync()
    {
        if (_disposed) return;
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try { await StopInternalAsync().ConfigureAwait(false); }
        finally { _lifecycle.Release(); }
    }

    private async Task StopInternalAsync()
    {
        StopIdleTimer();
        var proc = _process;
        _process = null;
        _loadedModelId = null;
        _loadedModelName = null;
        _baseUrl = "";
        _apiKey = "";
        _lastVramWarning = null;
        if (_state != "error") _state = "stopped";
        if (proc is not null)
        {
            try
            {
                if (!proc.HasExited)
                {
                    proc.Kill(entireProcessTree: true);
                    using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    await proc.WaitForExitAsync(wait.Token).ConfigureAwait(false);
                }
            }
            catch (Exception error) when (error is InvalidOperationException or OperationCanceledException or System.ComponentModel.Win32Exception) { }
            finally { proc.Dispose(); }
        }
    }

    private static int ResolveGpuLayers(long modelBytes, int requested, PcHardware pc)
    {
        if (requested >= 0) return requested;
        if (!pc.HasVulkan || pc.GpuBytes < 2L << 30) return 0;
        long needed = ModelHardware.EstimateLlmMemoryBytes(modelBytes);
        long available = pc.GpuUsedBytes > 0 ? Math.Max(0, pc.GpuBytes - pc.GpuUsedBytes) : pc.GpuBytes;
        long usable = Math.Max(0, available - (512L << 20));
        if (needed <= usable) return 99;
        if (usable < (512L << 20)) return 0;
        double fraction = Math.Clamp((double)usable / Math.Max(1, modelBytes), 0.1, 0.9);
        return Math.Max(4, (int)Math.Round(36 * fraction));
    }

    private static int AllocateLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopIdleTimer();
        var proc = _process;
        _process = null;
        if (proc is not null)
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); }
            catch (Exception) { }
            finally { proc.Dispose(); }
        }
        _lifecycle.Dispose();
    }

    private sealed class RequestLease(LocalLlmRuntime owner) : IDisposable
    {
        private int _done;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0) owner.ExitRequest();
        }
    }
}

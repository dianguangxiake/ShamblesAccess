using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using BepInEx.Logging;

namespace ShamblesAccess.Host;

public sealed class WorkerBridgeClient : IDisposable
{
    private readonly HostConfig _config;
    private readonly string _accessRootDir;
    private readonly ManualLogSource _log;
    private readonly ConcurrentQueue<string> _outgoing = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly Thread _workerThread;
    private Process? _spawnedProcess;
    private volatile bool _launchAttempted;

    public WorkerBridgeClient(HostConfig config, string accessRootDir, ManualLogSource log)
    {
        _config = config;
        _accessRootDir = accessRootDir;
        _log = log;
        _workerThread = new Thread(RunLoop)
        {
            IsBackground = true,
            Name = "ShamblesAccess-WorkerBridge"
        };
        _workerThread.Start();
    }

    public void SendJson(string type, object? payload)
    {
        if (_cts.IsCancellationRequested) return;
        try
        {
            var envelope = new
            {
                type,
                ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                payload
            };
            string line = JsonSerializer.Serialize(envelope);
            while (_outgoing.Count >= 128 && _outgoing.TryDequeue(out _)) { }
            _outgoing.Enqueue(line);
        }
        catch (Exception ex)
        {
            _log.LogWarning($"Serialize failed: {ex.Message}");
        }
    }

    private bool IsPortOpen(int timeoutMs)
    {
        try
        {
            using var probe = new TcpClient();
            var task = probe.ConnectAsync(_config.WorkerHost, _config.WorkerPort);
            return task.Wait(timeoutMs) && probe.Connected;
        }
        catch
        {
            return false;
        }
    }

    private void TryAutoLaunchWorker()
    {
        if (!_config.AutoLaunchWorker || _launchAttempted) return;
        _launchAttempted = true;

        if (IsPortOpen(150))
        {
            _log.LogInfo($"External Tolk worker already listening on {_config.WorkerHost}:{_config.WorkerPort}");
            return;
        }

        if (!string.IsNullOrWhiteSpace(_config.WorkerExeRelPath))
        {
            string exePath = Path.Combine(_accessRootDir, _config.WorkerExeRelPath);
            if (File.Exists(exePath))
            {
                LaunchWorkerProcess(
                    exePath,
                    $"--host {_config.WorkerHost} --port {_config.WorkerPort} --parent-pid {Environment.ProcessId}",
                    exePath);
                return;
            }
            _log.LogWarning($"Worker executable not found for auto-launch: {exePath}");
        }

        if (!string.IsNullOrWhiteSpace(_config.WorkerScriptRelPath) && !string.IsNullOrWhiteSpace(_config.WorkerPythonExe))
        {
            string scriptPath = Path.Combine(_accessRootDir, _config.WorkerScriptRelPath);
            if (File.Exists(scriptPath))
            {
                LaunchWorkerProcess(
                    _config.WorkerPythonExe,
                    $"\"{scriptPath}\" --host {_config.WorkerHost} --port {_config.WorkerPort} --parent-pid {Environment.ProcessId}",
                    scriptPath);
                return;
            }
            _log.LogWarning($"Worker script not found for auto-launch: {scriptPath}");
        }
    }

    private void LaunchWorkerProcess(string fileName, string arguments, string targetLabel)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                WorkingDirectory = _accessRootDir,
                UseShellExecute = false,
                CreateNoWindow = _config.HideWorkerConsole
            };
            _spawnedProcess = Process.Start(psi);
            _log.LogInfo($"Auto-launched Tolk worker pid={_spawnedProcess?.Id}: {targetLabel}");
            Thread.Sleep(350);
        }
        catch (Exception ex)
        {
            _log.LogWarning($"Auto-launch Tolk worker failed ({ex.Message}); waiting for manual worker connection.");
        }
    }

    private void RunLoop()
    {
        TryAutoLaunchWorker();

        while (!_cts.IsCancellationRequested)
        {
            TcpClient? client = null;
            try
            {
                client = new TcpClient { NoDelay = true };
                var connectTask = client.ConnectAsync(_config.WorkerHost, _config.WorkerPort);
                while (!connectTask.Wait(200))
                {
                    if (_cts.IsCancellationRequested) return;
                }

                if (!client.Connected)
                {
                    Thread.Sleep(500);
                    continue;
                }

                _log.LogInfo($"Connected to Tolk worker at {_config.WorkerHost}:{_config.WorkerPort}");
                using var stream = client.GetStream();
                using var writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };

                var hello = JsonSerializer.Serialize(new
                {
                    type = "hello",
                    ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    payload = new { source = "ShamblesAccess.Host", pid = Environment.ProcessId }
                });
                writer.WriteLine(hello);

                while (!_cts.IsCancellationRequested && client.Connected)
                {
                    if (_outgoing.TryDequeue(out var line))
                    {
                        writer.WriteLine(line);
                    }
                    else
                    {
                        // Non-blocking socket health check so dropped worker reconnects cleanly.
                        if (client.Client.Poll(0, SelectMode.SelectRead) && client.Client.Available == 0)
                        {
                            throw new IOException("Worker closed connection.");
                        }
                        Thread.Sleep(15);
                    }
                }
            }
            catch (Exception ex)
            {
                if (!_cts.IsCancellationRequested)
                {
                    _log.LogDebug($"Worker connection retry ({ex.Message})");
                    Thread.Sleep(600);
                }
            }
            finally
            {
                try { client?.Dispose(); } catch { }
            }
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        try
        {
            if (_spawnedProcess != null && !_spawnedProcess.HasExited)
            {
                _spawnedProcess.Kill(entireProcessTree: true);
            }
        }
        catch { }
    }
}


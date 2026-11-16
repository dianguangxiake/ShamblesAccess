using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Web.Script.Serialization;

namespace ShamblesAccess.Worker;

internal sealed class WorkerState
{
    private readonly TolkDriver _tolk;
    private readonly RulesStore _rules;
    private readonly WorkerLogger _logger;
    private readonly object _lock = new();
    private readonly JavaScriptSerializer _compactSerializer = new() { MaxJsonLength = int.MaxValue };

    private string _lastText = string.Empty;
    private double _lastTsMs;

    public WorkerState(TolkDriver tolk, RulesStore rules, WorkerLogger logger)
    {
        _tolk = tolk;
        _rules = rules;
        _logger = logger;
    }

    public void HandleMessage(Dictionary<string, object> msg)
    {
        string mtype = GetString(msg, "type");
        Dictionary<string, object>? payload = null;
        if (WorkerPaths.TryGetIgnoreCase(msg, "payload", out object? pObj) && pObj is Dictionary<string, object> pDict)
        {
            payload = pDict;
        }

        if (mtype == "hello")
        {
            _logger.Info($"Game host connected: {SerializePayload(payload)}");
            return;
        }

        if (mtype == "silence")
        {
            _logger.Info("SPEECH_SILENCE");
            _tolk.Silence();
            return;
        }

        if (mtype == "speak")
        {
            string raw = GetString(payload, "text");
            bool interrupt = GetBool(payload, "interrupt", defaultValue: true);
            string channel = GetString(payload, "channel");
            if (string.IsNullOrEmpty(channel))
                channel = "ui";

            string cleaned = _rules.FormatText(raw);
            if (string.IsNullOrEmpty(cleaned))
                return;

            double nowMs = Stopwatch.GetTimestamp() * 1000.0 / Stopwatch.Frequency;
            int debounceMs = _rules.DebounceMs;
            lock (_lock)
            {
                if (cleaned == _lastText && (nowMs - _lastTsMs) < debounceMs)
                    return;

                _lastText = cleaned;
                _lastTsMs = nowMs;
            }

            _logger.Info($"SPEAK[{channel}][int={interrupt}]: {cleaned}");
            _tolk.Output(cleaned, interrupt);
            return;
        }

        _logger.Info($"EVENT[{mtype}]: {SerializePayload(payload)}");
    }

    private string SerializePayload(Dictionary<string, object>? payload)
    {
        if (payload == null)
            return "{}";
        try
        {
            return _compactSerializer.Serialize(payload);
        }
        catch
        {
            return "{}";
        }
    }

    private static string GetString(IDictionary<string, object>? dict, string key)
    {
        if (dict != null && WorkerPaths.TryGetIgnoreCase(dict, key, out object? val) && val != null)
            return val.ToString() ?? string.Empty;
        return string.Empty;
    }

    private static bool GetBool(IDictionary<string, object>? dict, string key, bool defaultValue)
    {
        if (dict == null || !WorkerPaths.TryGetIgnoreCase(dict, key, out object? val) || val == null)
            return defaultValue;

        if (val is bool b)
            return b;

        if (bool.TryParse(val.ToString(), out bool parsed))
            return parsed;

        return defaultValue;
    }
}

internal static class Program
{
    private const uint SYNCHRONIZE = 0x00100000;
    private const uint WAIT_OBJECT_0 = 0x00000000;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    private static int Main(string[] args)
    {
        try
        {
            Console.OutputEncoding = Encoding.UTF8;
        }
        catch
        {
        }

        var paths = WorkerPaths.Discover();
        var (defaultHost, defaultPort) = paths.LoadWorkerDefaults();

        string host = defaultHost;
        int port = defaultPort;
        int parentPid = 0;

        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if (a is "-h" or "--help")
            {
                Console.WriteLine("ShamblesAccess.Worker [--host 127.0.0.1] [--port 47821] [--parent-pid 0]");
                return 0;
            }
            if (TryReadArg(args, ref i, "--host", out string? hostVal) && !string.IsNullOrWhiteSpace(hostVal))
            {
                host = hostVal!.Trim();
            }
            else if (TryReadArg(args, ref i, "--port", out string? portVal) &&
                     int.TryParse(portVal, out int parsedPort) && parsedPort > 0 && parsedPort <= 65535)
            {
                port = parsedPort;
            }
            else if (TryReadArg(args, ref i, "--parent-pid", out string? pidVal) &&
                     int.TryParse(pidVal, out int parsedPid) && parsedPid > 0)
            {
                parentPid = parsedPid;
            }
        }

        string mutexName = $@"Local\ShamblesAccess_Worker_{port}";
        using var singleInstance = new Mutex(true, mutexName, out bool createdNew);
        bool ownsMutex = createdNew;
        if (!createdNew)
        {
            try
            {
                ownsMutex = singleInstance.WaitOne(0, false);
            }
            catch (AbandonedMutexException)
            {
                ownsMutex = true;
            }

            if (!ownsMutex)
            {
                Console.Error.WriteLine($"ShamblesAccess.Worker is already running on port {port}.");
                return 2;
            }
        }

        try
        {
            return RunServer(paths, host, port, parentPid);
        }
        finally
        {
            if (ownsMutex)
            {
                try { singleInstance.ReleaseMutex(); } catch { }
            }
        }
    }

    private static int RunServer(WorkerPaths paths, string host, int port, int parentPid)
    {
        using var logger = new WorkerLogger(paths.LogPath);
        logger.Info($"Starting Shambles Tolk Worker on {host}:{port}");

        var rules = new RulesStore(paths.RulesPath, logger);
        using var tolk = new TolkDriver(paths.TalkReleaseDir, paths.TolkDllPath, logger);
        var state = new WorkerState(tolk, rules, logger);

        using var shutdownCts = new CancellationTokenSource();
        IPAddress bindIp = ResolveBindAddress(host);
        var listener = new TcpListener(bindIp, port)
        {
            ExclusiveAddressUse = true
        };

        void RequestShutdown()
        {
            if (shutdownCts.IsCancellationRequested)
                return;
            try { shutdownCts.Cancel(); } catch { }
            try { listener.Stop(); } catch { }
        }

        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            logger.Info("Interrupted by user, shutting down.");
            RequestShutdown();
        };

        try
        {
            listener.Start();
        }
        catch (Exception ex)
        {
            logger.Error($"Failed starting TCP listener on {host}:{port}: {ex.Message}");
            return 1;
        }

        if (parentPid > 0)
        {
            var watchThread = new Thread(() => WatchParentPid(parentPid, shutdownCts.Token, RequestShutdown, logger))
            {
                IsBackground = true,
                Name = "ParentPidWatchdog"
            };
            watchThread.Start();
        }

        try
        {
            while (!shutdownCts.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = listener.AcceptTcpClient();
                }
                catch (SocketException) when (shutdownCts.IsCancellationRequested)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }

                var clientThread = new Thread(() => HandleClient(client, state, logger, shutdownCts.Token))
                {
                    IsBackground = true,
                    Name = "TolkTcpClient"
                };
                clientThread.Start();
            }
        }
        finally
        {
            RequestShutdown();
            logger.Info("Shambles Tolk Worker stopped.");
        }

        return 0;
    }

    private static void HandleClient(
        TcpClient client,
        WorkerState state,
        WorkerLogger logger,
        CancellationToken cancelToken)
    {
        string addr = "unknown";
        try
        {
            addr = client.Client.RemoteEndPoint?.ToString() ?? "unknown";
        }
        catch
        {
        }

        logger.Info($"Client connected: {addr}");
        var serializer = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };

        using (client)
        using (var reg = cancelToken.Register(() => { try { client.Close(); } catch { } }))
        {
            try
            {
                using var stream = client.GetStream();
                using var reader = new StreamReader(stream, new UTF8Encoding(false));

                while (!cancelToken.IsCancellationRequested)
                {
                    string? line = reader.ReadLine();
                    if (line == null)
                        break;

                    string trimmed = line.Trim();
                    if (trimmed.Length == 0)
                        continue;

                    try
                    {
                        if (serializer.DeserializeObject(trimmed) is Dictionary<string, object> msg)
                        {
                            state.HandleMessage(msg);
                        }
                        else
                        {
                            logger.Warning($"Bad JSON object from {addr}: {trimmed.Substring(0, Math.Min(120, trimmed.Length))}");
                        }
                    }
                    catch (Exception ex)
                    {
                        logger.Warning($"Bad JSON from {addr}: {ex.Message} | {trimmed.Substring(0, Math.Min(120, trimmed.Length))}");
                    }
                }
            }
            catch (Exception ex) when (!cancelToken.IsCancellationRequested)
            {
                logger.Info($"Client disconnected {addr}: {ex.Message}");
            }
        }

        logger.Info($"Client disconnected {addr}");
    }

    private static void WatchParentPid(
        int parentPid,
        CancellationToken cancelToken,
        Action requestShutdown,
        WorkerLogger logger)
    {
        IntPtr handle = OpenProcess(SYNCHRONIZE, false, parentPid);
        if (handle == IntPtr.Zero)
        {
            // Check if the parent process already exited right after launching us.
            if (!IsProcessAlive(parentPid))
            {
                logger.Info($"Parent process {parentPid} already exited, stopping auto-launched worker.");
                requestShutdown();
            }
            return;
        }

        try
        {
            while (!cancelToken.IsCancellationRequested)
            {
                uint rc = WaitForSingleObject(handle, 1000);
                if (rc == WAIT_OBJECT_0)
                {
                    logger.Info($"Parent process {parentPid} exited, stopping auto-launched worker.");
                    requestShutdown();
                    break;
                }
            }
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    private static bool IsProcessAlive(int pid)
    {
        try
        {
            using var proc = Process.GetProcessById(pid);
            return !proc.HasExited;
        }
        catch
        {
            return false;
        }
    }

    private static IPAddress ResolveBindAddress(string host)
    {
        if (IPAddress.TryParse(host, out IPAddress? ip))
            return ip;

        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase))
            return IPAddress.Loopback;

        try
        {
            foreach (var addr in Dns.GetHostAddresses(host))
            {
                if (addr.AddressFamily == AddressFamily.InterNetwork)
                    return addr;
            }
        }
        catch
        {
        }

        return IPAddress.Loopback;
    }

    private static bool TryReadArg(string[] args, ref int index, string flag, out string? value)
    {
        string arg = args[index];
        if (string.Equals(arg, flag, StringComparison.OrdinalIgnoreCase))
        {
            if (index + 1 < args.Length)
            {
                value = args[++index];
                return true;
            }
            value = null;
            return true;
        }

        string prefix = flag + "=";
        if (arg.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            value = arg.Substring(prefix.Length);
            return true;
        }

        value = null;
        return false;
    }
}

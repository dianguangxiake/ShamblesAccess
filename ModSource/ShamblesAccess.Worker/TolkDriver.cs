using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace ShamblesAccess.Worker;

/// <summary>
/// Binds all Tolk / screen-reader / COM calls onto one dedicated STA thread.
/// </summary>
internal sealed class TolkDriver : IDisposable
{
    private enum CommandKind
    {
        Output,
        Silence
    }

    private readonly struct TolkCommand
    {
        public CommandKind Kind { get; }
        public string Text { get; }
        public bool Interrupt { get; }

        public TolkCommand(CommandKind kind, string text, bool interrupt)
        {
            Kind = kind;
            Text = text;
            Interrupt = interrupt;
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetDllDirectory(string lpPathName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibrary(string lpFileName);

    [DllImport("Tolk.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern void Tolk_TrySAPI([MarshalAs(UnmanagedType.I1)] bool trySapi);

    [DllImport("Tolk.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern void Tolk_Load();

    [DllImport("Tolk.dll", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool Tolk_IsLoaded();

    [DllImport("Tolk.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern void Tolk_Unload();

    [DllImport("Tolk.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr Tolk_DetectScreenReader();

    [DllImport("Tolk.dll", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool Tolk_HasSpeech();

    [DllImport("Tolk.dll", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool Tolk_HasBraille();

    [DllImport("Tolk.dll", CharSet = CharSet.Unicode, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool Tolk_Output(
        [MarshalAs(UnmanagedType.LPWStr)] string str,
        [MarshalAs(UnmanagedType.I1)] bool interrupt);

    [DllImport("Tolk.dll", CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool Tolk_Silence();

    private readonly string _talkReleaseDir;
    private readonly string _tolkDllPath;
    private readonly WorkerLogger _logger;
    private readonly BlockingCollection<TolkCommand> _queue = new();
    private readonly ManualResetEventSlim _ready = new(false);
    private readonly CancellationTokenSource _stopCts = new();
    private readonly Thread _thread;

    private IntPtr _nativeModule = IntPtr.Zero;
    private volatile bool _loaded;
    private volatile bool _disposed;

    public TolkDriver(string talkReleaseDir, string tolkDllPath, WorkerLogger logger)
    {
        _talkReleaseDir = talkReleaseDir;
        _tolkDllPath = tolkDllPath;
        _logger = logger;

        _thread = new Thread(RunStaLoop)
        {
            IsBackground = true,
            Name = "TolkSTAThread"
        };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        _ready.Wait(TimeSpan.FromSeconds(5));
    }

    private void RunStaLoop()
    {
        try
        {
            if (Directory.Exists(_talkReleaseDir))
            {
                // Ensure Tolk.dll and all companion screen-reader DLLs resolve cleanly from talk\x64\Release.
                SetDllDirectory(_talkReleaseDir);
                string currentPath = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
                Environment.SetEnvironmentVariable("PATH", _talkReleaseDir + ";" + currentPath);
            }

            if (!File.Exists(_tolkDllPath))
            {
                _logger.Error($"Failed initializing Tolk.dll: file not found ({_tolkDllPath})");
            }
            else
            {
                _nativeModule = LoadLibrary(_tolkDllPath);
                if (_nativeModule == IntPtr.Zero)
                {
                    int err = Marshal.GetLastWin32Error();
                    _logger.Error($"Failed loading Tolk.dll ({_tolkDllPath}), Win32Error={err}");
                }
                else
                {
                    Tolk_TrySAPI(true);
                    Tolk_Load();
                    _loaded = Tolk_IsLoaded();

                    IntPtr srPtr = Tolk_DetectScreenReader();
                    string driver = srPtr != IntPtr.Zero ? (Marshal.PtrToStringUni(srPtr) ?? string.Empty) : string.Empty;
                    bool hasSpeech = Tolk_HasSpeech();
                    bool hasBraille = Tolk_HasBraille();

                    _logger.Info(
                        $"Tolk loaded={_loaded}, driver={(string.IsNullOrEmpty(driver) ? "None" : driver)}, speech={hasSpeech}, braille={hasBraille}");
                }
            }
        }
        catch (Exception ex)
        {
            _logger.Error($"Failed initializing Tolk.dll ({_tolkDllPath}): {ex.Message}");
        }
        finally
        {
            _ready.Set();
        }

        while (!_stopCts.IsCancellationRequested)
        {
            TolkCommand cmd;
            try
            {
                if (!_queue.TryTake(out cmd, 200, _stopCts.Token))
                    continue;
            }
            catch (OperationCanceledException)
            {
                break;
            }

            if (!_loaded || _nativeModule == IntPtr.Zero)
                continue;

            try
            {
                if (cmd.Kind == CommandKind.Output)
                {
                    Tolk_Output(cmd.Text, cmd.Interrupt);
                }
                else if (cmd.Kind == CommandKind.Silence)
                {
                    Tolk_Silence();
                }
            }
            catch (Exception ex)
            {
                _logger.Warning($"Tolk call failed ({cmd.Kind}): {ex.Message}");
            }
        }

        if (_loaded && _nativeModule != IntPtr.Zero)
        {
            try
            {
                Tolk_Unload();
            }
            catch
            {
            }
        }
    }

    public void Output(string text, bool interrupt = true)
    {
        if (string.IsNullOrEmpty(text) || _disposed || _stopCts.IsCancellationRequested)
            return;

        try
        {
            _queue.Add(new TolkCommand(CommandKind.Output, text, interrupt));
        }
        catch (InvalidOperationException)
        {
        }
    }

    public void Silence()
    {
        if (_disposed || _stopCts.IsCancellationRequested)
            return;

        try
        {
            _queue.Add(new TolkCommand(CommandKind.Silence, string.Empty, true));
        }
        catch (InvalidOperationException)
        {
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        try { _queue.CompleteAdding(); } catch { }
        try { _stopCts.Cancel(); } catch { }
        try { _thread.Join(TimeSpan.FromSeconds(2)); } catch { }
        try { _ready.Dispose(); } catch { }
        try { _stopCts.Dispose(); } catch { }
        try { _queue.Dispose(); } catch { }
    }
}

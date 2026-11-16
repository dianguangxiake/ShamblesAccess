using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using BepInEx.Logging;
using ShamblesAccess.Contracts;

namespace ShamblesAccess.Host;

public sealed class HotModuleLoader : IDisposable
{
    private sealed class CollectibleModuleContext : AssemblyLoadContext
    {
        public CollectibleModuleContext() : base("ShamblesAccessModule", isCollectible: true) { }

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            if (assemblyName.Name == "ShamblesAccess.Contracts")
                return typeof(IModHost).Assembly;

            // Match whatever ALC loaded the host (Default or BepInEx plugin ALC)
            var hostAlc = AssemblyLoadContext.GetLoadContext(typeof(HostPlugin).Assembly);
            if (hostAlc != null && hostAlc != Default)
            {
                try { return hostAlc.LoadFromAssemblyName(assemblyName); }
                catch { }
            }
            return null;
        }
    }

    private readonly IModHost _host;
    private readonly ManualLogSource _log;
    private readonly string _moduleDllPath;
    private readonly bool _autoReload;
    private readonly int _pollMs;

    private CollectibleModuleContext? _alc;
    private IHotModModule? _module;
    private DateTime _loadedWriteUtc;
    private DateTime _pendingChangeUtc;
    private bool _changePending;
    private DateTime _lastPollUtc;
    private bool _reloadRequested;

    public HotModuleLoader(IModHost host, HostConfig config, ManualLogSource log)
    {
        _host = host;
        _log = log;
        _moduleDllPath = Path.Combine(host.AccessRootDir, config.ModuleRelPath);
        _autoReload = config.AutoReloadModule;
        _pollMs = Math.Max(200, config.AutoReloadPollMs);
    }

    public void RequestReload() => _reloadRequested = true;

    public void LoadOrReload(bool announce)
    {
        UnloadCurrent();

        if (!File.Exists(_moduleDllPath))
        {
            _log.LogWarning($"Hot module DLL not found: {_moduleDllPath}");
            return;
        }

        byte[]? dllBytes = null;
        byte[]? pdbBytes = null;

        for (int attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                using var fs = new FileStream(_moduleDllPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var ms = new MemoryStream();
                fs.CopyTo(ms);
                dllBytes = ms.ToArray();

                string pdbPath = Path.ChangeExtension(_moduleDllPath, ".pdb");
                if (File.Exists(pdbPath))
                {
                    using var pfs = new FileStream(pdbPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var pms = new MemoryStream();
                    pfs.CopyTo(pms);
                    pdbBytes = pms.ToArray();
                }
                break;
            }
            catch (IOException)
            {
                Thread.Sleep(100);
            }
        }

        if (dllBytes == null || dllBytes.Length == 0)
        {
            _log.LogError($"Failed to read module bytes from {_moduleDllPath}");
            return;
        }

        try
        {
            _loadedWriteUtc = File.GetLastWriteTimeUtc(_moduleDllPath);
            _alc = new CollectibleModuleContext();
            using var dllStream = new MemoryStream(dllBytes);
            using var pdbStream = pdbBytes != null ? new MemoryStream(pdbBytes) : null;
            Assembly asm = _alc.LoadFromStream(dllStream, pdbStream);

            Type? entryType = asm.GetTypes()
                .FirstOrDefault(t => typeof(IHotModModule).IsAssignableFrom(t) && !t.IsAbstract && !t.IsInterface);

            if (entryType == null)
            {
                _log.LogError($"No IHotModModule implementation found in {_moduleDllPath}");
                UnloadCurrent();
                return;
            }

            var instance = (IHotModModule?)Activator.CreateInstance(entryType);
            if (instance == null)
            {
                _log.LogError($"Failed to create instance of {entryType.FullName}");
                UnloadCurrent();
                return;
            }

            _module = instance;
            _module.Initialize(_host);
            _log.LogInfo($"Loaded hot module {entryType.FullName} v{_module.Version} (mtime={_loadedWriteUtc:O})");
        }
        catch (Exception ex)
        {
            _log.LogError($"Failed to load hot module: {ex}");
            UnloadCurrent();
            if (announce)
            {
                _host.Speak(ReadLocalizedReloadFailMessage(), interrupt: true, channel: "system");
            }
        }
    }

    private string ReadLocalizedReloadFailMessage()
    {
        try
        {
            string p = Path.Combine(_host.AccessRootDir, "strings.json");
            if (File.Exists(p))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(p));
                if (doc.RootElement.TryGetProperty("meta", out var meta) &&
                    meta.TryGetProperty("hot_reload_failed", out var msg) &&
                    msg.ValueKind == JsonValueKind.String)
                {
                    string? s = msg.GetString();
                    if (!string.IsNullOrWhiteSpace(s))
                        return s;
                }
            }
        }
        catch { }
        return "Accessibility module hot-reload failed.";
    }

    public void OnUpdate()
    {
        if (_reloadRequested)
        {
            _reloadRequested = false;
            _changePending = false;
            LoadOrReload(announce: true);
        }
        else if (_autoReload)
        {
            var now = DateTime.UtcNow;
            if ((now - _lastPollUtc).TotalMilliseconds >= _pollMs)
            {
                _lastPollUtc = now;
                if (File.Exists(_moduleDllPath))
                {
                    DateTime mtime = File.GetLastWriteTimeUtc(_moduleDllPath);
                    if (mtime != _loadedWriteUtc)
                    {
                        if (!_changePending || mtime != _pendingChangeUtc)
                        {
                            _pendingChangeUtc = mtime;
                            _changePending = true;
                        }
                        else if ((now - _pendingChangeUtc).TotalMilliseconds >= 350)
                        {
                            // Ensure build copy settled before reloading.
                            _changePending = false;
                            LoadOrReload(announce: true);
                        }
                    }
                }
            }
        }

        try
        {
            _module?.OnUpdate();
        }
        catch (Exception ex)
        {
            _log.LogError($"Hot module OnUpdate error: {ex}");
        }
    }

    private void UnloadCurrent()
    {
        if (_module != null)
        {
            try { _module.Dispose(); }
            catch (Exception ex) { _log.LogWarning($"Module Dispose error: {ex}"); }
            _module = null;
        }

        if (_alc != null)
        {
            var weak = new WeakReference(_alc);
            _alc.Unload();
            _alc = null;
            for (int i = 0; i < 4 && weak.IsAlive; i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }
        }
    }

    public void Dispose()
    {
        UnloadCurrent();
    }
}

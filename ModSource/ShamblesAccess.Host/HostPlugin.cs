using System.Reflection;
using System.Runtime.Loader;
using BepInEx;
using BepInEx.Unity.IL2CPP;
using ShamblesAccess.Contracts;

namespace ShamblesAccess.Host;

[BepInPlugin("com.shambles.access.host", "ShamblesAccess.Host", "0.1.0")]
public sealed class HostPlugin : BasePlugin, IModHost
{
    public string GameRootDir { get; private set; } = string.Empty;
    public string AccessRootDir { get; private set; } = string.Empty;

    internal HotModuleLoader? Loader { get; private set; }
    private WorkerBridgeClient? _bridge;
    private HostBehaviour? _behaviour;
    private bool _disposed;

    public override void Load()
    {
        GameRootDir = Paths.GameRootPath;
        AccessRootDir = Path.Combine(GameRootDir, "ShamblesAccess");
        Directory.CreateDirectory(AccessRootDir);

        var config = HostConfig.LoadOrDefault(AccessRootDir);
        _bridge = new WorkerBridgeClient(config, AccessRootDir, Log);
        Loader = new HotModuleLoader(this, config, Log);

        HostBehaviour.PluginInstance = this;
        _behaviour = AddComponent<HostBehaviour>();

        Log.LogInfo($"ShamblesAccess.Host initialized. AccessRoot={AccessRootDir}");
        Loader.LoadOrReload(announce: false);
    }

    public override bool Unload()
    {
        Shutdown();
        return base.Unload();
    }

    internal void Shutdown()
    {
        if (_disposed) return;
        _disposed = true;
        try { Loader?.Dispose(); } catch { }
        try { _bridge?.Dispose(); } catch { }
    }

    public void Speak(string text, bool interrupt = true, string channel = "ui", string? metaJson = null)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        _bridge?.SendJson("speak", new { text, interrupt, channel, meta = metaJson });
    }

    public void Silence()
    {
        _bridge?.SendJson("silence", null);
    }

    public void SendEvent(string eventType, object? payload = null)
    {
        _bridge?.SendJson(eventType, payload);
    }

    public void RequestReload()
    {
        Loader?.RequestReload();
    }

    public void LogInfo(string message) => Log.LogInfo(message);
    public void LogWarning(string message) => Log.LogWarning(message);
    public void LogError(string message) => Log.LogError(message);
}

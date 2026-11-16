namespace ShamblesAccess.Contracts;

public interface IModHost
{
    string GameRootDir { get; }
    string AccessRootDir { get; }
    void Speak(string text, bool interrupt = true, string channel = "ui", string? metaJson = null);
    void Silence();
    void SendEvent(string eventType, object? payload = null);
    void RequestReload();
    void LogInfo(string message);
    void LogWarning(string message);
    void LogError(string message);
}

public interface IHotModModule
{
    string Version { get; }
    void Initialize(IModHost host);
    void OnUpdate();
    void Dispose();
}


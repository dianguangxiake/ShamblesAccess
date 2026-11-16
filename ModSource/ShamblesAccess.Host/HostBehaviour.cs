using UnityEngine;

namespace ShamblesAccess.Host;

public sealed class HostBehaviour : MonoBehaviour
{
    internal static HostPlugin? PluginInstance;

    public HostBehaviour(IntPtr ptr) : base(ptr) { }

    private void Update()
    {
        try
        {
            if (Input.GetKeyDown(KeyCode.F5))
            {
                PluginInstance?.Loader?.RequestReload();
            }
            PluginInstance?.Loader?.OnUpdate();
        }
        catch (Exception ex)
        {
            PluginInstance?.Log.LogError($"HostBehaviour.Update error: {ex}");
        }
    }

    private void OnApplicationQuit()
    {
        PluginInstance?.Shutdown();
    }
}


using System;
using Barotrauma.Plugins;

namespace BarotraumaVR
{
    /// <summary>Vanilla plugin entry point; registers settings, starts VR.</summary>
    public sealed class VrPlugin : IBarotraumaPlugin
    {
        public void Init()
        {
            try
            {
                VrSettings.Register(PluginServiceProvider.GetService<ISettingsService>());
            }
            catch (Exception ex)
            {
                VRManager.Log($"[BarotraumaVR] settings registration failed: {ex.Message}");
            }
            VRManager.Initialize();
            VRManager.Log("[BarotraumaVR] initialized via vanilla plugin system");
        }

        public void OnContentLoaded() { }

        public void Dispose() { }
    }
}

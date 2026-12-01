using System;
using Barotrauma.LuaCs;

namespace BarotraumaVR
{
    /// <summary>
    /// LuaCsForBarotrauma entry point. Modern LuaCs scans every mod assembly for
    /// IAssemblyPlugin implementations and activates them automatically; this is
    /// what replaces the legacy Lua bootstrap (which no longer works because the
    /// Lua sandbox refuses to register types outside the "Barotrauma." namespace).
    /// VRManager.Initialize is idempotent, so a second call from the Lua fallback
    /// shim is harmless.
    /// </summary>
    public sealed class VrPlugin : IAssemblyPlugin
    {
        public void PreInitPatching()
        {
        }

        public void Initialize()
        {
            try
            {
                VRManager.Initialize();
                VRManager.Log("[BarotraumaVR] initialized via IAssemblyPlugin");
            }
            catch (Exception ex)
            {
                VRManager.Log($"[BarotraumaVR] plugin init failed: {ex.GetType().Name}: {ex.Message}");
            }
        }

        public void OnLoadCompleted()
        {
        }

        public void Dispose()
        {
            // Harmony patches stay in place for the lifetime of the process;
            // there is no safe partial teardown and the game never unloads mods mid-session.
        }
    }
}

namespace Barotrauma.VR
{
    /// <summary>
    /// Fallback bootstrap for the Lua init script. The LuaCs sandbox only lets Lua
    /// register types whose full name starts with "Barotrauma.", so the real
    /// VRManager (in BarotraumaVR.*) cannot be reached from Lua directly; this
    /// thin forwarder can. The primary init path is VrPlugin (IAssemblyPlugin);
    /// VRManager.Initialize is idempotent, so both paths may fire safely.
    /// </summary>
    public static class VRManagerBootstrap
    {
        public static void Initialize()
        {
            BarotraumaVR.VRManager.Initialize();
        }
    }
}

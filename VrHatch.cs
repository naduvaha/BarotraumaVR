using System;
using System.Collections.Generic;
using System.Reflection;

namespace BarotraumaVR
{
    /// <summary>Auto-opens hatches while climbing, closes behind.</summary>
    public static class VrHatch
    {
        private const float HorizontalRange = 95f;
        private const float VerticalRange = 210f;
        private const float CloseBeyond = 135f;
        private const long InteractCooldownMs = 1500;

        private static PropertyInfo? controlledProp;
        private static PropertyInfo? animControllerProp;
        private static PropertyInfo? isClimbingProp;
        private static PropertyInfo? charWorldPosProp;
        private static FieldInfo? itemListField;
        private static PropertyInfo? itemWorldPosProp;
        private static PropertyInfo? itemComponentsProp;
        private static PropertyInfo? doorIsOpenProp;
        private static MethodInfo? tryInteractMethod;
        private static bool searched;
        private static bool ready;
        private static bool logged;

        private static readonly Dictionary<object, long> lastInteract = new();
        private static readonly HashSet<object> autoOpened = new();

        private static void Bind()
        {
            searched = true;
            try
            {
                var character = VRManager.FindType("Barotrauma.Character");
                var itemType = VRManager.FindType("Barotrauma.Item");
                if (character == null || itemType == null)
                    return;
                controlledProp = character.GetProperty("Controlled", BindingFlags.Public | BindingFlags.Static);
                animControllerProp = character.GetProperty("AnimController", BindingFlags.Public | BindingFlags.Instance);
                charWorldPosProp = character.GetProperty("WorldPosition", BindingFlags.Public | BindingFlags.Instance);
                if (animControllerProp != null)
                    isClimbingProp = animControllerProp.PropertyType.GetProperty("IsClimbing", BindingFlags.Public | BindingFlags.Instance);
                itemListField = itemType.GetField("ItemList", BindingFlags.Public | BindingFlags.Static);
                itemWorldPosProp = itemType.GetProperty("WorldPosition", BindingFlags.Public | BindingFlags.Instance);
                itemComponentsProp = itemType.GetProperty("Components", BindingFlags.Public | BindingFlags.Instance);
                tryInteractMethod = itemType.GetMethod("TryInteract", BindingFlags.Public | BindingFlags.Instance);
                ready = controlledProp != null && isClimbingProp != null && charWorldPosProp != null
                    && itemListField != null && itemWorldPosProp != null && itemComponentsProp != null && tryInteractMethod != null;
                VRManager.Log(ready
                    ? "[BarotraumaVR] hatch auto-open ready"
                    : "[BarotraumaVR] hatch auto-open bindings incomplete - feature off");
            }
            catch (Exception ex)
            {
                VRManager.Log($"[BarotraumaVR] hatch auto-open bind failed: {ex.Message}");
            }
        }

        public static void Update()
        {
            if (!VRManager.IsVRActive)
                return;
            if (!searched)
                Bind();
            if (!ready)
                return;
            try
            {
                object? controlled = controlledProp!.GetValue(null);
                if (controlled == null)
                    return;
                bool climbing = animControllerProp!.GetValue(controlled) is object anim
                    && isClimbingProp!.GetValue(anim) is true;
                var charPos = (Microsoft.Xna.Framework.Vector2)charWorldPosProp!.GetValue(controlled)!;
                long now = Environment.TickCount64;

                if (itemListField!.GetValue(null) is not System.Collections.IEnumerable items)
                    return;
                foreach (object? entry in items)
                {
                    if (entry == null)
                        continue;
                    object? door = FindDoor(entry);
                    if (door == null)
                        continue;
                    bool isOpen = doorIsOpenProp?.GetValue(door) is true;
                    var pos = (Microsoft.Xna.Framework.Vector2)itemWorldPosProp!.GetValue(entry)!;
                    float dx = MathF.Abs(pos.X - charPos.X);
                    float dy = pos.Y - charPos.Y;

                    if (climbing && !isOpen && dx < HorizontalRange && MathF.Abs(dy) < VerticalRange)
                    {
                        // Closed hatch on the climb path: open it once per cooldown.
                        if (CooldownElapsed(entry, now) && Interact(entry, controlled) is true)
                        {
                            lastInteract[entry] = now;
                            autoOpened.Add(entry);
                            if (!logged)
                            {
                                logged = true;
                                VRManager.Log("[BarotraumaVR] hatch auto-opened while climbing");
                            }
                        }
                    }
                    else if (isOpen && autoOpened.Contains(entry) && CooldownElapsed(entry, now))
                    {
                        // Close behind once the climber has left the opening.
                        float dist = MathF.Sqrt(dx * dx + dy * dy);
                        if (dist > CloseBeyond && Interact(entry, controlled) is true)
                        {
                            lastInteract[entry] = now;
                            autoOpened.Remove(entry);
                        }
                    }
                }
            }
            catch { }
        }

        private static bool CooldownElapsed(object item, long now)
        {
            return !lastInteract.TryGetValue(item, out long last) || now - last > InteractCooldownMs;
        }

        private static object? Interact(object item, object user)
        {
            try
            {
                return tryInteractMethod!.Invoke(item, new[] { user, false, false, false });
            }
            catch
            {
                return null;
            }
        }

        private static object? FindDoor(object item)
        {
            try
            {
                if (itemComponentsProp!.GetValue(item) is not System.Collections.IEnumerable components)
                    return null;
                foreach (object? component in components)
                {
                    if (component == null)
                        continue;
                    if (component.GetType().Name != "Door")
                        continue;
                    doorIsOpenProp ??= component.GetType().GetProperty("IsOpen", BindingFlags.Public | BindingFlags.Instance);
                    return component;
                }
            }
            catch { }
            return null;
        }
    }
}

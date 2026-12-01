using System;
using System.Reflection;

namespace BarotraumaVR
{
    /// <summary>Left stick emulates movement keys; click runs.</summary>
    public static class VrStick
    {
        private const float Deadzone = 0.4f;

        private static FieldInfo? inputTypeField;
        private static FieldInfo? heldField;
        private static FieldInfo? heldQueueField;
        private static FieldInfo? hitField;
        private static FieldInfo? hitQueueField;
        private static int up = -1, down = -1, left = -1, right = -1, run = -1, health = -1;
        private static int ragdoll = -1, crouch = -1, use = -1, drop = -1, deselect = -1, select = -1;
        private static bool logged;
        private static bool bWasDown;
        private static bool healthHit;
        private static bool yWasDown;
        private static bool yHit;
        private static bool yDown;
        private static bool xWasDown;
        private static bool xHit;
        private static bool dropWasDown;
        private static bool dropHit;

        public static void Bind(Type keyType, Type inputType)
        {
            inputTypeField = keyType.GetField("inputType", BindingFlags.NonPublic | BindingFlags.Instance);
            heldField = keyType.GetField("held", BindingFlags.NonPublic | BindingFlags.Instance);
            heldQueueField = keyType.GetField("heldQueue", BindingFlags.NonPublic | BindingFlags.Instance);
            hitField = keyType.GetField("hit", BindingFlags.NonPublic | BindingFlags.Instance);
            hitQueueField = keyType.GetField("hitQueue", BindingFlags.NonPublic | BindingFlags.Instance);
            int Code(string name) => (int)Enum.Parse(inputType, name);
            up = Code("Up");
            down = Code("Down");
            left = Code("Left");
            right = Code("Right");
            run = Code("Run");
            health = Code("Health");
            ragdoll = Code("Ragdoll");
            crouch = Code("Crouch");
            use = Code("Use");
            drop = Code("DropItem");
            deselect = Code("Deselect");
            select = Code("Select");
        }

        public static void Sample()
        {
            if (!VRManager.IsVRActive)
                return;

            XrBridge.bvr_xr_get_input(out var input);
            var hands = input.Hands;
            if (hands == null || hands.Length < 1)
                return;

            float x = hands[0].StickX;
            float y = hands[0].StickY;
            bool moving = x < -Deadzone || x > Deadzone || y < -Deadzone || y > Deadzone;
            if (!logged && moving)
            {
                logged = true;
                VRManager.Log($"[BarotraumaVR] Left stick ({x:0.00}, {y:0.00}) moves the character");
            }
        }

        public static void ResetLog()
        {
            logged = false;
            bWasDown = false;
            healthHit = false;
            yWasDown = false;
            yHit = false;
            yDown = false;
            xWasDown = false;
            xHit = false;
            dropWasDown = false;
            dropHit = false;
        }

        public static void SetState_Postfix(object __instance)
        {
            // In 3D the emulated gamepad drives movement instead.
            if (!VRManager.IsVRActive || Vr3D.StereoActive || inputTypeField == null || heldField == null)
                return;

            int type = Convert.ToInt32(inputTypeField.GetValue(__instance));
            // Unified bindings, rebindable in mod settings.
            bool hit =
                (type == health && VrPad.Hit(VrPad.PadAction.Health)) ||
                (type == use && VrPad.Hit(VrPad.PadAction.Use)) ||
                (type == drop && VrPad.Hit(VrPad.PadAction.DropItem)) ||
                (type == deselect && VrPad.Hit(VrPad.PadAction.Deselect)) ||
                (type == select && VrPad.Hit(VrPad.PadAction.Select));
            if (hit)
            {
                hitField?.SetValue(__instance, true);
                hitQueueField?.SetValue(__instance, true);
                if (type == health)
                {
                    heldField.SetValue(__instance, true);
                    heldQueueField?.SetValue(__instance, true);
                    return;
                }
            }
            if (!Held(type))
                return;

            heldField.SetValue(__instance, true);
            heldQueueField?.SetValue(__instance, true);
        }

        private static System.Reflection.PropertyInfo? controlledProp;
        private static System.Reflection.PropertyInfo? animControllerProp;
        private static System.Reflection.PropertyInfo? isClimbingProp;
        private static bool climbingSearched;
        private static bool loggedClimb;

        /// <summary>True while the controlled character climbs.</summary>
        private static bool IsClimbing()
        {
            try
            {
                if (!climbingSearched)
                {
                    climbingSearched = true;
                    var character = VRManager.FindType("Barotrauma.Character");
                    controlledProp = character?.GetProperty("Controlled",
                        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
                    animControllerProp = character?.GetProperty("AnimController",
                        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                    if (animControllerProp != null)
                        isClimbingProp = animControllerProp.PropertyType.GetProperty("IsClimbing",
                            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                }
                object controlled = controlledProp?.GetValue(null);
                object anim = controlled == null ? null : animControllerProp?.GetValue(controlled);
                return anim != null && isClimbingProp?.GetValue(anim) is bool c && c;
            }
            catch
            {
                return false;
            }
        }

        private static bool Held(int type)
        {
            XrBridge.bvr_xr_get_input(out var input);
            var hands = input.Hands;
            if (hands == null || hands.Length < 1)
                return false;

            float x = hands[0].StickX;
            float y = hands[0].StickY;
            if (type == left) return x < -Deadzone;
            if (type == right) return x > Deadzone;
            if (type == up || type == down)
            {
                // On a ladder the climb follows the gaze.
                if (IsClimbing())
                {
                    if (!loggedClimb)
                    {
                        loggedClimb = true;
                        VRManager.Log("[BarotraumaVR] Ladder climbing follows the gaze direction");
                    }
                    // Stick sign untrusted: strong vertical push climbs.
                    if (MathF.Abs(y) <= Deadzone)
                        return false;
                    bool lookingUp = VrLayout.LastHeadDir.Y >= 0f;
                    return type == up ? lookingUp : !lookingUp;
                }
                return type == up ? y > Deadzone : y < -Deadzone;
            }
            if (type == run) return hands[0].StickClick != 0;
            if (type == ragdoll) return VrPad.Down(VrPad.PadAction.Ragdoll);
            if (type == crouch) return hands[0].Trigger >= 0.55f;
            if (type == use) return VrPad.Down(VrPad.PadAction.Use);
            return false;
        }
    }
}

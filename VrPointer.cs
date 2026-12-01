using System;
using System.Numerics;

namespace BarotraumaVR
{
    /// <summary>
    /// Controller aim ray becomes the mouse position.
    /// 2D casts onto sphere; 3D hits panel.
    /// </summary>
    public static class VrPointer
    {
        private const float Pressed = 0.55f;

        public static bool HasPoint { get; private set; }
        public static int X { get; private set; }
        public static int Y { get; private set; }
        public static bool LeftDown { get; private set; }
        public static bool MiddleDown { get; private set; }
        public static bool RightDown { get; private set; }

        private static bool logged;
        private static Vector3 smoothedDir;
        private static bool smoothedValid;
        private static int smoothedHand;

        public static void Update(XrBridge.FrameInfo frame)
        {
            HasPoint = false;
            // Beam recomputed below; invalid input goes dark.
            XrBridge.bvr_xr_set_laser(0f, 0f, 0f, 0f, 0f, -1f, 0f, 0f);
            var views = frame.Views;
            if (views == null || views.Length < 2 || frame.ViewsValid == 0)
                return;

            XrBridge.bvr_xr_get_input(out var input);
            var hands = input.Hands;
            if (hands == null || hands.Length < 2)
                return;

            int hand = hands[1].PoseValid != 0 ? 1 : hands[0].PoseValid != 0 ? 0 : -1;
            if (hand < 0)
                return;

            bool stereo3d = Vr3D.StereoActive;
            LeftDown = hands[hand].Trigger >= Pressed;
            // Middle mouse: hold to open crew orders.
            MiddleDown = VrPad.Down(VrPad.PadAction.MiddleClick);
            RightDown = false;

            var aimPos = new Vector3(hands[hand].AimPosition.X, hands[hand].AimPosition.Y, hands[hand].AimPosition.Z);
            var aimDir = VrLayout.Forward(hands[hand].AimOrientation);

            // Exponential filter swallows controller tremor, follows swings.
            if (stereo3d)
            {
                if (!smoothedValid || smoothedHand != hand)
                {
                    smoothedDir = aimDir;
                    smoothedHand = hand;
                    smoothedValid = true;
                }
                else
                {
                    float dot = Vector3.Dot(smoothedDir, aimDir);
                    float alpha = dot > 0.995f ? 0.45f : 0.8f; // heavy tremor filtering, fast on real swings
                    smoothedDir = Vector3.Normalize(Vector3.Lerp(smoothedDir, aimDir, alpha));
                }
                aimDir = smoothedDir;
            }
            else
            {
                smoothedValid = false;
            }

            float px, py, hitT;
            bool hit;
            if (stereo3d)
            {
                hit = TryPanel(aimPos, aimDir, out px, out py, out hitT);
            }
            else
            {
                hit = TrySphere(aimDir, out px, out py);
                hitT = 3f;
            }

            // Beam and vibration only over real GUI components.
            bool interactive = hit && MouseHasGui();
            UpdateLaser(aimPos, aimDir, hand, interactive, hit, hitT);

            if (!hit)
                return;

            X = (int)px;
            Y = (int)py;
            HasPoint = true;

            if (!logged)
            {
                logged = true;
                VRManager.Log($"[BarotraumaVR] Pointer {X}, {Y} from {(hand == 1 ? "right" : "left")} controller ({(stereo3d ? "panel" : "sphere")})");
            }
        }

        public static void Reset()
        {
            HasPoint = false;
            logged = false;
        }

        /// <summary>Same mapping as the native sphere shader.</summary>
        private static bool TrySphere(Vector3 aimDir, out float pixelX, out float pixelY)
        {
            pixelX = 0;
            pixelY = 0;

            int width = GamePixels("GraphicsWidth");
            int height = GamePixels("GraphicsHeight");
            if (width <= 0 || height <= 0)
                return false;

            float aspect = (float)height / width;
            float arcH = VrLayout.MathHelper.ToRadiansCompat(VrLayout.ArcHorizontalDeg);
            float arcV = arcH * aspect;

            var r = VrLayout.Rotate(VrLayout.Center, aimDir);
            float yaw = VrLayout.YawOf(r);
            float pitch = VrLayout.PitchOf(r);

            float u = 0.5f + yaw / arcH;
            float v = 0.5f - pitch / arcV;
            // Picture edge clamps slightly beyond the window.
            if (u < -0.1f || u > 1.1f || v < -0.1f || v > 1.1f)
                return false;

            pixelX = Math.Clamp(u, 0f, 1f) * (width - 1);
            pixelY = Math.Clamp(v, 0f, 1f) * (height - 1);
            return true;
        }

        /// <summary>Ray against the HUD panel rectangle.</summary>
        private static bool TryPanel(Vector3 aimPos, Vector3 aimDir, out float pixelX, out float pixelY, out float hitDistance)
        {
            pixelX = 0;
            pixelY = 0;
            hitDistance = 0f;

            int width = GamePixels("GraphicsWidth");
            int height = GamePixels("GraphicsHeight");
            if (width <= 0 || height <= 0)
                return false;

            var right = VrLayout.PanelRightDir;
            var up = VrLayout.PanelUpDir;
            var normal = Vector3.Cross(right, up);
            float denom = Vector3.Dot(aimDir, normal);
            if (MathF.Abs(denom) < 0.0001f)
                return false;

            float t = Vector3.Dot(VrLayout.PanelCenterPos - aimPos, normal) / denom;
            if (t <= 0f)
                return false;

            var h = aimPos + aimDir * t - VrLayout.PanelCenterPos;
            float u = Vector3.Dot(h, right) / (2f * VrLayout.PanelHalfWidth) + 0.5f;
            float v = 0.5f - Vector3.Dot(h, up) / (2f * VrLayout.PanelHalfHeight);
            if (u < 0f || u > 1f || v < 0f || v > 1f)
                return false;

            pixelX = u * (width - 1);
            pixelY = v * (height - 1);
            hitDistance = t;
            return true;
        }

        /// <summary>Laser beam follows aim ray; hits hum gently.</summary>
        private static void UpdateLaser(Vector3 aimPos, Vector3 aimDir, int hand, bool interactive, bool hit, float hitDistance)
        {
            bool enabled = VrSettings.LaserEnabled;
            // 2D beam always on, brighter on interactives.
            bool stereo3d = Vr3D.StereoActive;
            bool lightBeam = hit && !stereo3d;
            float intensity = interactive ? 1f : (lightBeam || VrSettings.LaserAlwaysVisible ? 0.3f : 0f);
            if (!enabled)
                intensity = 0f;
            if (intensity > 0f)
            {
                float length = hit ? hitDistance : 5f;
                XrBridge.bvr_xr_set_laser(aimPos.X, aimPos.Y, aimPos.Z, aimDir.X, aimDir.Y, aimDir.Z, length, intensity);
            }
            else
            {
                XrBridge.bvr_xr_set_laser(0f, 0f, 0f, 0f, 0f, -1f, 0f, 0f);
            }

            // Short blip on entering interactives.
            if (interactive && !wasInteractive && VrSettings.HapticsEnabled)
            {
                XrBridge.bvr_xr_haptic(hand, 0.4f, 0.06f);
            }
            wasInteractive = interactive;
        }

        private static System.Reflection.PropertyInfo? mouseOnProp;
        private static System.Reflection.PropertyInfo? controlledProp;
        private static System.Reflection.PropertyInfo? focusedItemProp;
        private static bool mouseOnSearched;
        private static bool wasInteractive;

        /// <summary>True over GUI components or game-targeted items.</summary>
        private static bool MouseHasGui()
        {
            try
            {
                if (!mouseOnSearched)
                {
                    mouseOnSearched = true;
                    mouseOnProp = VRManager.FindType("Barotrauma.GUI")?.GetProperty("MouseOn",
                        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
                    var character = VRManager.FindType("Barotrauma.Character");
                    controlledProp = character?.GetProperty("Controlled",
                        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
                    focusedItemProp = character?.GetProperty("FocusedItem",
                        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                }
                if (mouseOnProp?.GetValue(null) != null)
                    return true;
                // FocusedItem is the game's own targeting detection.
                object? controlled = controlledProp?.GetValue(null);
                return controlled != null && focusedItemProp?.GetValue(controlled) != null;
            }
            catch
            {
                return false;
            }
        }

        private static int GamePixels(string property)
        {
            var game = VRManager.FindType("Barotrauma.GameMain");
            var value = game?.GetProperty(property, System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)?.GetValue(null);
            return value is int n ? n : 0;
        }
    }
}

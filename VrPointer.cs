using System;
using System.Numerics;

namespace BarotraumaVR
{
    /// <summary>
    /// Right-controller aim ray becomes the window mouse position.
    /// 2D: the ray is cast onto the panorama sphere; the window wraps the arc, so a
    /// direction inside the arc is exactly one window pixel, the same math the
    /// native sphere shader uses. Outside the arc the point clamps to the edge.
    /// 3D: the ray is intersected with the HUD panel in front of the player; only
    /// panel hits move the mouse, so in-world aim never clicks the interface.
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

        public static void Update(XrBridge.FrameInfo frame)
        {
            HasPoint = false;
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
            // A is the middle mouse in 2D; in 3D it swims up and stays off the mouse.
            MiddleDown = !stereo3d && (input.Buttons & 1) != 0;
            RightDown = false;

            var aimPos = new Vector3(hands[hand].AimPosition.X, hands[hand].AimPosition.Y, hands[hand].AimPosition.Z);
            var aimDir = VrLayout.Forward(hands[hand].AimOrientation);

            bool hit = stereo3d
                ? TryPanel(aimPos, aimDir, out float px, out float py)
                : TrySphere(aimDir, out px, out py);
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

        /// <summary>
        /// The same mapping as the native sphere shader: recentered direction,
        /// yaw = atan2(x, -z), pitch = asin(y), uv = (0.5 + yaw/arcH, 0.5 - pitch/arcV).
        /// </summary>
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
            // The picture edge clamps a little beyond the window; further out the blur
            // continuation is not interactive and the mouse stays where it was.
            if (u < -0.1f || u > 1.1f || v < -0.1f || v > 1.1f)
                return false;

            pixelX = Math.Clamp(u, 0f, 1f) * (width - 1);
            pixelY = Math.Clamp(v, 0f, 1f) * (height - 1);
            return true;
        }

        /// <summary>Ray against the HUD panel, same rectangle the native panel shader draws.</summary>
        private static bool TryPanel(Vector3 aimPos, Vector3 aimDir, out float pixelX, out float pixelY)
        {
            pixelX = 0;
            pixelY = 0;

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
            return true;
        }

        private static int GamePixels(string property)
        {
            var game = VRManager.FindType("Barotrauma.GameMain");
            var value = game?.GetProperty(property, System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)?.GetValue(null);
            return value is int n ? n : 0;
        }
    }
}

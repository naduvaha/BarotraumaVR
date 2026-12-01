using System;
using System.Numerics;

namespace BarotraumaVR
{
    /// <summary>
    /// Where the VR picture lives around the player and how the HUD follows.
    /// 2D: the window wraps a world-locked sphere arc in front of the recentered forward.
    /// 3D: the HUD is a flat panel that lazily follows the head.
    /// Angle conventions match the native shaders: a direction's yaw is
    /// atan2(d.x, -d.z) (positive to the viewer's right), pitch is asin(d.y) (positive up).
    /// </summary>
    internal static class VrLayout
    {
        // The horizontal span of the window picture on the sphere. The vertical
        // span follows the window aspect so pixels stay square in angle.
        public static float ArcHorizontalDeg = 120f;
        // HUD panel in 3D: metres in front of the head, degrees of horizontal span.
        public static float PanelDistance = 1.5f;
        public static float PanelHorizontalDeg = 52f;
        // The panel only starts following once the head leaves this dead zone.
        public static float PanelDeadzoneDeg = 22f;
        public static float PanelFollowSpeed = 3.5f;

        private static bool recenterRequested = true; // center on the first frame
        private static Quaternion centerQ = Quaternion.Identity;
        private static float panelYaw;
        private static bool panelYawSet;
        private static long lastTicks;
        private static bool logged;

        // Last pushed HUD panel in LOCAL space; VrPointer aims at the same rectangle.
        public static Vector3 PanelCenterPos { get; private set; }
        public static Vector3 PanelRightDir { get; private set; } = new Vector3(1f, 0f, 0f);
        public static Vector3 PanelUpDir { get; private set; } = new Vector3(0f, 1f, 0f);
        public static float PanelHalfWidth { get; private set; } = 0.7f;
        public static float PanelHalfHeight { get; private set; } = 0.4f;

        /// <summary>Increments every recenter; Vr3D re-captures the camera reference then.</summary>
        public static int RecenterVersion { get; private set; }

        /// <summary>Rotates LOCAL directions into the sphere frame (the native centerQ).</summary>
        public static Quaternion Center => centerQ;

        public static void RequestRecenter()
        {
            recenterRequested = true;
        }

        public static void Reset()
        {
            recenterRequested = true;
            panelYawSet = false;
        }

        /// <summary>Head forward in LOCAL space from an eye orientation quaternion.</summary>
        public static Vector3 Forward(XrBridge.Quat q)
        {
            var rot = new Quaternion(q.X, q.Y, q.Z, q.W);
            return Vector3.Transform(new Vector3(0f, 0f, -1f), rot);
        }

        public static Vector3 Rotate(Quaternion q, Vector3 v)
        {
            return Vector3.Transform(v, q);
        }

        /// <summary>Shader convention: yaw = atan2(d.x, -d.z), positive to the right.</summary>
        public static float YawOf(Vector3 d)
        {
            return MathF.Atan2(d.X, -d.Z);
        }

        public static float PitchOf(Vector3 d)
        {
            float y = Math.Clamp(d.Y, -1f, 1f);
            return MathF.Asin(y);
        }

        /// <summary>Recentered head direction: head forward rotated into the sphere frame.</summary>
        public static Vector3 RecenteredHeadDir(XrBridge.Quat headOrientation)
        {
            return Rotate(centerQ, Forward(headOrientation));
        }

        /// <summary>
        /// Recompute and push the layout to the bridge. Called once per frame after wait_frame.
        /// Mode comes from Vr3D: 1 when Barotrauma 3D renders the eyes, 0 for the 2D panorama.
        /// </summary>
        public static void Push(XrBridge.FrameInfo frame)
        {
            var views = frame.Views;
            if (views == null || views.Length < 2 || frame.ViewsValid == 0)
                return;

            var headDir = Forward(views[0].Orientation);

            if (recenterRequested)
            {
                recenterRequested = false;
                float yaw0 = YawOf(headDir);
                centerQ = Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw0);
                RecenterVersion++;
                if (logged)
                    VRManager.Log("[BarotraumaVR] VR view recentered");
                logged = true;
            }

            int width = GamePixels("GraphicsWidth");
            int height = GamePixels("GraphicsHeight");
            float aspect = width > 0 && height > 0 ? (float)height / width : 9f / 16f;
            float arcH = MathHelper.ToRadiansCompat(ArcHorizontalDeg);
            float arcV = arcH * aspect;

            int mode = Vr3D.StereoActive ? 1 : 0;

            var layout = new XrBridge.Layout
            {
                Mode = mode,
                Recenter = new XrBridge.Quat { X = centerQ.X, Y = centerQ.Y, Z = centerQ.Z, W = centerQ.W },
                ArcH = arcH,
                ArcV = arcV,
            };

            if (mode == 1)
            {
                UpdatePanel(frame, views, width, height, ref layout);
            }

            XrBridge.bvr_xr_set_layout(in layout);
        }

        /// <summary>
        /// The HUD panel hangs in front of the head in LOCAL space. It stays put while the
        /// head is inside the dead zone and catches up smoothly outside it.
        /// </summary>
        private static void UpdatePanel(XrBridge.FrameInfo frame, XrBridge.View[] views, int width, int height, ref XrBridge.Layout layout)
        {
            var headPos = new Vector3(
                (views[0].Position.X + views[1].Position.X) * 0.5f,
                (views[0].Position.Y + views[1].Position.Y) * 0.5f,
                (views[0].Position.Z + views[1].Position.Z) * 0.5f);
            var headDir = Forward(views[0].Orientation);
            float headYaw = YawOf(headDir);

            long now = Environment.TickCount64;
            float dt = lastTicks != 0 ? Math.Clamp((now - lastTicks) / 1000f, 0f, 0.1f) : 0.016f;
            lastTicks = now;

            if (!panelYawSet)
            {
                panelYawSet = true;
                panelYaw = headYaw;
            }
            else
            {
                float rel = WrapPi(headYaw - panelYaw);
                float dead = MathHelper.ToRadiansCompat(PanelDeadzoneDeg);
                if (MathF.Abs(rel) > dead)
                    panelYaw += (rel - MathF.Sign(rel) * dead) * MathF.Min(1f, dt * PanelFollowSpeed);
            }

            // Panel geometry in LOCAL space; yaw y direction is (sin y, 0, -cos y).
            var fwd = new Vector3(MathF.Sin(panelYaw), 0f, -MathF.Cos(panelYaw));
            var right = new Vector3(MathF.Cos(panelYaw), 0f, MathF.Sin(panelYaw));
            var center = headPos + fwd * PanelDistance;
            center.Y = headPos.Y - 0.12f;

            float aspect = width > 0 && height > 0 ? (float)height / width : 9f / 16f;
            float halfW = PanelDistance * MathF.Tan(MathHelper.ToRadiansCompat(PanelHorizontalDeg) * 0.5f);
            float halfH = halfW * aspect;

            layout.PanelCenter = new XrBridge.Vec3 { X = center.X, Y = center.Y, Z = center.Z };
            layout.PanelRight = new XrBridge.Vec3 { X = right.X, Y = right.Y, Z = right.Z };
            layout.PanelUp = new XrBridge.Vec3 { X = 0f, Y = 1f, Z = 0f };
            layout.PanelHalfW = halfW;
            layout.PanelHalfH = halfH;

            PanelCenterPos = center;
            PanelRightDir = right;
            PanelUpDir = new Vector3(0f, 1f, 0f);
            PanelHalfWidth = halfW;
            PanelHalfHeight = halfH;
        }

        public static float WrapPi(float angle)
        {
            const float twoPi = MathF.PI * 2f;
            angle %= twoPi;
            if (angle > MathF.PI) angle -= twoPi;
            else if (angle < -MathF.PI) angle += twoPi;
            return angle;
        }

        private static int GamePixels(string property)
        {
            var game = VRManager.FindType("Barotrauma.GameMain");
            var value = game?.GetProperty(property, System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)?.GetValue(null);
            return value is int n ? n : 0;
        }

        /// <summary>System.Numerics has no MathHelper; keep the conversion in one place.</summary>
        internal static class MathHelper
        {
            public static float ToRadiansCompat(float degrees) => degrees * (MathF.PI / 180f);
            public static float ToDegreesCompat(float radians) => radians * (180f / MathF.PI);
        }
    }
}

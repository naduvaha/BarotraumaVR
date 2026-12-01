using System;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Input;
using XnaMatrix = Microsoft.Xna.Framework.Matrix;
using XnaVector2 = Microsoft.Xna.Framework.Vector2;
using XnaVector3 = Microsoft.Xna.Framework.Vector3;

namespace BarotraumaVR
{
    /// <summary>
    /// Soft integration with the Barotrauma 3D workshop mod. Everything is reached by
    /// reflection and every patch is gated at runtime, so the mod keeps working when
    /// Barotrauma 3D is not installed. When it is, and its camera mode is on (F8/F7),
    /// the stereo eyes come from its own 3D render: Draw3D runs a second time for the
    /// right eye, the head drives the camera yaw/pitch, and the VR controllers pose
    /// as a gamepad, which is how Barotrauma 3D expects to be driven.
    /// </summary>
    internal static class Vr3D
    {
        private static bool applied;
        private static bool loggedMissing;
        private static bool loggedReady;
        private static long nextScanTicks;

        // Barotrauma 3D reflection handles
        private static Type? smokeType;
        private static FieldInfo? activeField;
        private static FieldInfo? modeField;
        private static FieldInfo? cameraField;
        private static FieldInfo? targetField;
        private static MethodInfo? toggleMethod;
        private static MethodInfo? draw3DMethod;
        private static FieldInfo? yawField;
        private static FieldInfo? pitchField;

        // Eye pass state
        private static bool reentrant;
        private static int currentEye = -1;
        private static bool eyePassActive;
        private static bool frameSubmitted;
        private static float eyeIpdHalf = 0.032f;
        private static readonly float[] tanL = new float[2];
        private static readonly float[] tanR = new float[2];
        private static readonly float[] tanU = new float[2];
        private static readonly float[] tanD = new float[2];
        private static bool eyeFovValid;
        private static float viewportAspect = 16f / 9f;
        private static bool aspectLogged;

        // Head look state
        private static int seenRecenterVersion = -1;
        private static float baseYawDeg;
        private static float basePitchDeg;
        private static float stickYawDeg;
        private static float vertFovDeg;
        private static bool headLookLogged;

        public static bool Available => smokeType != null && activeField?.GetValue(null) != null;

        /// <summary>Barotrauma 3D is installed and its camera mode renders the world this frame.</summary>
    public static bool StereoActive
        {
            get
            {
                if (!VRManager.IsVRActive || smokeType == null || activeField == null || modeField == null)
                    return false;
                object? renderer = activeField.GetValue(null);
                if (renderer == null)
                    return false;
                object? mode = modeField.GetValue(renderer);
                int value = mode == null ? 0 : Convert.ToInt32(mode);
                return value >= 2 && value <= 4; // FirstPerson, EngineRoom, Ship
            }
        }

        private static readonly bool[] eyeCopied = new bool[2];

        /// <summary>Eyes were copied into the swapchains inside Draw3D this frame.</summary>
        public static bool FrameSubmitted
        {
            get => frameSubmitted;
            set
            {
                frameSubmitted = value;
                if (!value)
                {
                    eyeCopied[0] = false;
                    eyeCopied[1] = false;
                }
            }
        }

        /// <summary>This eye already holds an image this frame; acquiring it again would deadlock.</summary>
        public static bool EyeCopied(int eye)
        {
            return eye >= 0 && eye < 2 && eyeCopied[eye];
        }

        public static void Apply(Harmony harmony)
        {
            if (applied)
                return;
            if (!FindSmokeType())
                return;

            try
            {
                draw3DMethod = smokeType!.GetMethod("Draw3D", BindingFlags.NonPublic | BindingFlags.Instance);
                var sampleCamera = smokeType.GetMethod("SampleCamera", BindingFlags.NonPublic | BindingFlags.Instance);
                activeField = smokeType.GetField("active", BindingFlags.NonPublic | BindingFlags.Static);
                modeField = smokeType.GetField("mode", BindingFlags.NonPublic | BindingFlags.Instance);
                cameraField = smokeType.GetField("camera", BindingFlags.NonPublic | BindingFlags.Instance);
                targetField = smokeType.GetField("target", BindingFlags.NonPublic | BindingFlags.Instance);
                toggleMethod = smokeType.GetMethod("Toggle", BindingFlags.NonPublic | BindingFlags.Instance);

                if (draw3DMethod == null || sampleCamera == null || activeField == null || modeField == null || cameraField == null)
                {
                    VRManager.Log("[BarotraumaVR] Barotrauma 3D internals incomplete - 3D VR disabled");
                    smokeType = null;
                    return;
                }

                var pre3d = typeof(Vr3D).GetMethod(nameof(Draw3D_Prefix), BindingFlags.NonPublic | BindingFlags.Static);
                var post3d = typeof(Vr3D).GetMethod(nameof(Draw3D_Postfix), BindingFlags.NonPublic | BindingFlags.Static);
                harmony.Patch(draw3DMethod, prefix: new HarmonyMethod(pre3d), postfix: new HarmonyMethod(post3d));

                var postCam = typeof(Vr3D).GetMethod(nameof(SampleCamera_Postfix), BindingFlags.NonPublic | BindingFlags.Static);
                harmony.Patch(sampleCamera, postfix: new HarmonyMethod(postCam));

                PatchCamera(harmony);
                PatchRenderSettings(harmony);
                PatchGamepad(harmony);

                applied = true;
                VRManager.Log("[BarotraumaVR] Barotrauma 3D integration ready: stereo eyes, head look, controller gamepad");
            }
            catch (Exception ex)
            {
                VRManager.Log($"[BarotraumaVR] Barotrauma 3D hook failed: {ex.GetType().Name}: {ex.Message}");
            }
        }

        /// <summary>Called once per frame; retries discovery while Barotrauma 3D is still loading.</summary>
        public static void Retry(Harmony? harmony)
        {
            if (applied || harmony == null)
                return;
            long now = Environment.TickCount64;
            if (now < nextScanTicks)
                return;
            nextScanTicks = now + 2000;
            Apply(harmony);
        }

        private static bool FindSmokeType()
        {
            if (smokeType != null)
                return true;
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                smokeType = assembly.GetType("Barotrauma3D.Rendering.SmokeRenderer", throwOnError: false);
                if (smokeType != null)
                    return true;
            }
            if (!loggedMissing)
            {
                loggedMissing = true;
                VRManager.Log("[BarotraumaVR] Barotrauma 3D not found (yet) - 2D VR works either way");
            }
            return false;
        }

        private static void PatchCamera(Harmony harmony)
        {
            object? renderer = activeField!.GetValue(null);
            object? camera = renderer == null ? null : cameraField!.GetValue(renderer);
            Type? cameraType = null;
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                cameraType = assembly.GetType("Barotrauma3D.Rendering.FirstPersonCamera", throwOnError: false);
                if (cameraType != null)
                    break;
            }
            if (cameraType == null)
            {
                VRManager.Log("[BarotraumaVR] FirstPersonCamera type missing - head look disabled");
                return;
            }

            yawField = cameraType.GetField("yaw", BindingFlags.NonPublic | BindingFlags.Instance);
            pitchField = cameraType.GetField("pitch", BindingFlags.NonPublic | BindingFlags.Instance);

            var mouseMotion = cameraType.GetMethod("ApplyMouseMotion", BindingFlags.NonPublic | BindingFlags.Instance);
            var stickLook = cameraType.GetMethod("ApplyStickLook", BindingFlags.NonPublic | BindingFlags.Instance);
            var skipLook = typeof(Vr3D).GetMethod(nameof(SkipLook_Prefix), BindingFlags.NonPublic | BindingFlags.Static);
            if (mouseMotion != null)
                harmony.Patch(mouseMotion, prefix: new HarmonyMethod(skipLook));
            if (stickLook != null)
                harmony.Patch(stickLook, prefix: new HarmonyMethod(skipLook));
            if (yawField == null || pitchField == null)
                VRManager.Log("[BarotraumaVR] camera yaw/pitch fields missing - head look disabled");
        }

        private static void PatchRenderSettings(Harmony harmony)
        {
            Type? settings = null;
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                settings = assembly.GetType("Barotrauma3D.Rendering.RenderSettings", throwOnError: false);
                if (settings != null)
                    break;
            }
            if (settings == null)
                return;

            var fovPostfix = typeof(Vr3D).GetMethod(nameof(Fov_Postfix), BindingFlags.NonPublic | BindingFlags.Static);
            foreach (string name in new[] { "FirstPersonFov", "ThirdPersonFov" })
            {
                var getter = settings.GetProperty(name, BindingFlags.NonPublic | BindingFlags.Static)?.GetGetMethod(true);
                if (getter != null)
                    harmony.Patch(getter, postfix: new HarmonyMethod(fovPostfix));
            }
        }

        private static void PatchGamepad(Harmony harmony)
        {
            var getState = typeof(GamePad).GetMethod(nameof(GamePad.GetState), new[] { typeof(int), typeof(GamePadDeadZone), typeof(GamePadDeadZone) });
            if (getState == null)
            {
                VRManager.Log("[BarotraumaVR] GamePad.GetState overload missing - controller gamepad emulation off");
                return;
            }
            var postfix = typeof(Vr3D).GetMethod(nameof(GamePad_GetState_Postfix), BindingFlags.NonPublic | BindingFlags.Static);
            harmony.Patch(getState, postfix: new HarmonyMethod(postfix));
        }

        // ---------------------------------------------------------------
        // Harmony hooks
        // ---------------------------------------------------------------

        /// <summary>No mouse or stick look while the head drives the camera.</summary>
        private static bool SkipLook_Prefix()
        {
            return !StereoActive;
        }

        private static void Fov_Postfix(ref float __result)
        {
            if (StereoActive && vertFovDeg > 30f)
                __result = vertFovDeg;
        }

        /// <summary>
        /// Before the one and only Draw3D call of the frame: become the left eye pass.
        /// The head orientation becomes the camera yaw/pitch here, so both eyes agree.
        /// </summary>
        private static void Draw3D_Prefix(object __instance)
        {
            if (!StereoActive || reentrant)
                return;
            eyePassActive = true;
            currentEye = 0;
            InjectHeadLook(__instance);
        }

        /// <summary>
        /// After Draw3D: copy the left eye, render once more for the right eye, copy that too.
        /// The second pass reuses the same delta so both eyes sample the identical
        /// interpolation instant - different deltas misalign the eyes vertically.
        /// </summary>
        private static void Draw3D_Postfix(object __instance, GraphicsDevice __0, double __1, bool __result)
        {
            if (!eyePassActive || reentrant)
                return;
            try
            {
                if (__result && CopyTargetToEye(__instance, 0))
                {
                    reentrant = true;
                    currentEye = 1;
                    object? second = null;
                    try
                    {
                        second = draw3DMethod!.Invoke(__instance, new object[] { __0, __1 });
                    }
                    catch (Exception ex)
                    {
                        var inner = ex.InnerException ?? ex;
                        VRManager.Log($"[BarotraumaVR] Right eye render failed: {inner.GetType().Name}: {inner.Message}");
                    }
                    reentrant = false;
                    if (second is true)
                        CopyTargetToEye(__instance, 1);
                }
            }
            catch (Exception ex)
            {
                var inner = ex.InnerException ?? ex;
                VRManager.Log($"[BarotraumaVR] 3D eye copy failed: {inner.GetType().Name}: {inner.Message}");
            }
            finally
            {
                reentrant = false;
                eyePassActive = false;
                currentEye = -1;
            }
        }

        /// <summary>
        /// Stereo offset and horizontal FOV correction, folded into the view matrix.
        /// Scaling view-space X by s is the same horizontal FOV change as rendering
        /// with aspect / s, so no MonoGame patching is needed for the projection.
        /// </summary>
        private static void SampleCamera_Postfix(ref XnaMatrix view)
        {
            if (!eyePassActive || currentEye < 0)
                return;

            int eye = currentEye;
            // The eye offset is along the camera's right direction, which in view
            // space is simply +X. Moving the eye right shows the world shifted left.
            float sign = eye == 0 ? -1f : 1f;
            float tx = -sign * eyeIpdHalf;

            XnaMatrix adjust;
            if (eyeFovValid && vertFovDeg > 30f)
            {
                // Exact per-eye frustum mapping. The eye FOV is asymmetric
                // (optical center off-center), so a centered projection can never
                // fuse: each eye needs its own scale + shear in view space.
                // Derivation: x_ndc must equal (2*tanA - tanL - tanR)/(tanR - tanL)
                // for the ray angle tanA = x/(-z); chaining through the render
                // projection x_ndc = (a*u - b)/T0 gives a = 2*T0/Dx, b = T0*Sx/Dx.
                float tv0 = MathF.Tan(MathHelper.ToRadians(vertFovDeg) * 0.5f);
                float t0 = viewportAspect * tv0;
                float sxv = tanR[eye] + tanL[eye];
                float dxv = tanR[eye] - tanL[eye];
                float syv = tanU[eye] + tanD[eye];
                float dyv = tanU[eye] - tanD[eye];
                float a = 2f * t0 / dxv;
                float b = t0 * sxv / dxv;
                float c = 2f * tv0 / dyv;
                float d = tv0 * syv / dyv;
                // Row-vector convention: x' = a*x + b*z + tx, y' = c*y + d*z, z' = z.
                adjust = new XnaMatrix(
                    a, 0f, 0f, 0f,
                    0f, c, 0f, 0f,
                    b, d, 1f, 0f,
                    tx, 0f, 0f, 1f);
                if (!aspectLogged)
                {
                    aspectLogged = true;
                    VRManager.Log($"[BarotraumaVR] 3D eye projection: per-eye asymmetric frustum, x{a:0.00}/{c:0.00} shear {b:0.00}/{d:0.00}, IPD {eyeIpdHalf * 2000f:0} mm");
                }
            }
            else
            {
                adjust = XnaMatrix.CreateTranslation(tx, 0f, 0f);
            }
            // Row-vector convention: the original view transform applies first,
            // then the frustum correction and the eye translation.
            view = view * adjust;
        }

        /// <summary>
        /// The VR controllers pose as gamepad player 1, which is what Barotrauma 3D
        /// reads for movement (left stick), actions (buttons) and aiming.
        /// A real connected gamepad wins over the emulation.
        /// </summary>
        private static void GamePad_GetState_Postfix(int index, ref GamePadState __result)
        {
            if (!StereoActive || index != 0 || __result.IsConnected)
                return;

            XrBridge.bvr_xr_get_input(out var input);
            var hands = input.Hands;
            if (hands == null || hands.Length < 2 || input.Focused == 0)
                return;

            var left = hands[0];
            var right = hands[1];

            var buttons = new System.Collections.Generic.List<Buttons>();
            uint b = input.Buttons;
            if ((b & 1) != 0) buttons.Add(Buttons.A);              // swim up
            if ((b & 2) != 0) buttons.Add(Buttons.B);              // deselect
            if ((b & 4) != 0) buttons.Add(Buttons.X);              // select
            if ((b & 8) != 0) buttons.Add(Buttons.Y);              // use
            if ((b & 16) != 0) buttons.Add(Buttons.Back);          // info tab
            if (left.StickClick != 0) buttons.Add(Buttons.LeftStick);   // toggle run
            if (right.StickClick != 0) buttons.Add(Buttons.DPadDown);   // swim down
            if (left.Squeeze >= 0.55f) buttons.Add(Buttons.DPadRight);  // ragdoll
            if (right.Squeeze >= 0.55f) buttons.Add(Buttons.DPadUp);    // health

            var move = new XnaVector2(left.StickX, left.StickY);
            __result = new GamePadState(move, XnaVector2.Zero, left.Trigger, right.Trigger, buttons.ToArray());
        }

        // ---------------------------------------------------------------
        // Per-frame driving
        // ---------------------------------------------------------------

        /// <summary>Toggle Barotrauma 3D the same way its F8 does.</summary>
        public static void Toggle3D()
        {
            try
            {
                object? renderer = activeField?.GetValue(null);
                if (renderer == null || toggleMethod == null)
                {
                    VRManager.Log("[BarotraumaVR] Barotrauma 3D is not active - nothing to toggle");
                    return;
                }
                toggleMethod.Invoke(renderer, null);
                VRManager.Log("[BarotraumaVR] Barotrauma 3D toggled");
            }
            catch (Exception ex)
            {
                var inner = ex.InnerException ?? ex;
                VRManager.Log($"[BarotraumaVR] 3D toggle failed: {inner.GetType().Name}: {inner.Message}");
            }
        }

        /// <summary>
        /// Headset geometry for the frame: eye distance for the stereo offset,
        /// eye FOV for the projection correction. Called after every wait_frame.
        /// </summary>
        public static void UpdateHeadset(XrBridge.FrameInfo frame)
        {
            lastFrame = frame;
            lastFrameValid = frame.ViewsValid != 0;
            var views = frame.Views;
            if (views == null || views.Length < 2 || frame.ViewsValid == 0)
                return;

            float dx = views[1].Position.X - views[0].Position.X;
            float dy = views[1].Position.Y - views[0].Position.Y;
            float dz = views[1].Position.Z - views[0].Position.Z;
            float ipd = MathF.Sqrt(dx * dx + dy * dy + dz * dz);
            if (ipd > 0.02f && ipd < 0.15f)
                eyeIpdHalf = ipd * 0.5f;

            float vfov = 0f, hfov = 0f;
            for (int i = 0; i < 2; i++)
            {
                vfov += views[i].FieldOfView.Up - views[i].FieldOfView.Down;
                hfov += views[i].FieldOfView.Right - views[i].FieldOfView.Left;
                tanL[i] = MathF.Tan(views[i].FieldOfView.Left);
                tanR[i] = MathF.Tan(views[i].FieldOfView.Right);
                tanU[i] = MathF.Tan(views[i].FieldOfView.Up);
                tanD[i] = MathF.Tan(views[i].FieldOfView.Down);
                eyeFovValid = true;
            }
            vfov *= 0.5f;
            hfov *= 0.5f;
            vertFovDeg = VrLayout.MathHelper.ToDegreesCompat(vfov);

            // Normalized texture coordinates survive the stretch-copy into the eye
            // texture, so geometry is fixed purely by the NDC mapping. The render
            // projection keeps the monitor aspect: vertical base Tv = tan(V/2),
            // horizontal base T = aspect * Tv. The per-eye shear matrix in
            // SampleCamera_Postfix maps that onto each eye's asymmetric FOV exactly.
            int width = GamePixels("GraphicsWidth");
            int height = GamePixels("GraphicsHeight");
            viewportAspect = width > 0 && height > 0 ? (float)width / height : 16f / 9f;

            // Smooth turn: the right stick adds yaw on top of the head.
            XrBridge.bvr_xr_get_input(out var input);
            var hands = input.Hands;
            if (hands != null && hands.Length >= 2)
            {
                float sx = hands[1].StickX;
                if (MathF.Abs(sx) > 0.25f)
                {
                    float dt = frame.PredictedDisplayPeriod > 0 ? frame.PredictedDisplayPeriod / 1e9f : 0.016f;
                    stickYawDeg -= sx * 120f * dt;
                }
            }
        }

        /// <summary>
        /// The head becomes the camera: yaw/pitch in Barotrauma 3D degrees, written
        /// before every frame's render pass. The reference is captured when the camera
        /// mode starts and on every recenter, so the view never jumps.
        /// </summary>
        private static XrBridge.FrameInfo lastFrame;
        private static bool lastFrameValid;

        private static void InjectHeadLook(object renderer)
        {
            if (yawField == null || pitchField == null || cameraField == null || !lastFrameValid)
                return;
            object? camera = cameraField.GetValue(renderer);
            if (camera == null)
                return;

            XrBridge.FrameInfo frame = lastFrame;
            if (frame.Views == null || frame.Views.Length < 2)
                return;

            float camYaw = (float)yawField.GetValue(camera)!;
            float camPitch = (float)pitchField.GetValue(camera)!;

            if (seenRecenterVersion != VrLayout.RecenterVersion)
            {
                seenRecenterVersion = VrLayout.RecenterVersion;
                baseYawDeg = camYaw - stickYawDeg;
                basePitchDeg = camPitch;
            }

            var r = VrLayout.RecenteredHeadDir(frame.Views![0].Orientation);
            float yawH = VrLayout.MathHelper.ToDegreesCompat(VrLayout.YawOf(r));
            float pitchH = VrLayout.MathHelper.ToDegreesCompat(VrLayout.PitchOf(r));

            // The head yaw enters with a negative sign: 3DMOD yaw degrees run
            // counter to the OpenXR yaw direction measured by YawOf.
            float yaw = baseYawDeg + stickYawDeg - yawH;
            float pitch = Math.Clamp(basePitchDeg + pitchH, -89f, 89f);
            yawField.SetValue(camera, yaw);
            pitchField.SetValue(camera, pitch);

            if (!headLookLogged)
            {
                headLookLogged = true;
                VRManager.Log("[BarotraumaVR] Head look drives the Barotrauma 3D camera");
            }
        }

        private static bool CopyTargetToEye(object renderer, int eye)
        {
            object? target = targetField?.GetValue(renderer);
            if (target == null)
                return false;

            IntPtr tex = VrHud.TexturePointer(target);
            if (tex == IntPtr.Zero)
                return false;

            if (XrBridge.bvr_xr_acquire_swapchain(eye) == IntPtr.Zero)
                return false;

            if (XrBridge.bvr_xr_copy_texture_to_acquired(eye, tex) == 0)
                return false;

            eyeCopied[eye] = true;
            if (eye == 1)
                frameSubmitted = true;
            return true;
        }

        private static int GamePixels(string property)
        {
            var game = VRManager.FindType("Barotrauma.GameMain");
            var value = game?.GetProperty(property, BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
            return value is int n ? n : 0;
        }
    }
}

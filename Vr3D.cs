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
    /// Soft Barotrauma 3D integration, all reflection-gated.
    /// Draw3D runs twice; controllers pose as gamepad.
    /// </summary>
    internal static class Vr3D
    {
        private static bool applied;
        private static bool loggedMissing;
        private static long nextScanTicks;
        private static int diagFrames;
        private static float renderVfovDeg = 45f;
        private static PropertyInfo? fovDegreesProp;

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
        private static bool snapPrimed;
        private static float vertFovDeg;
        private static bool headLookLogged;

        public static bool Available => smokeType != null && activeField?.GetValue(null) != null;

        /// <summary>Barotrauma 3D camera mode renders the world.</summary>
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

        /// <summary>Eyes copied into swapchains this frame.</summary>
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

        /// <summary>Eye already filled; reacquiring would deadlock.</summary>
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
                PatchInteractionPick(harmony);
                PatchFocusAssist(harmony);

                applied = true;
                VRManager.Log("[BarotraumaVR] Barotrauma 3D integration ready: stereo eyes, head look, controller gamepad");
            }
            catch (Exception ex)
            {
                VRManager.Log($"[BarotraumaVR] Barotrauma 3D hook failed: {ex.GetType().Name}: {ex.Message}");
            }
        }

        /// <summary>Retries discovery while 3D mod loads.</summary>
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

        /// <summary>Interaction pick ray follows the controller aim.</summary>
        private static XnaVector3 controllerWorldDir;
        private static bool controllerAimValid;
        private static bool pickLogged;

        // Last interaction ray, both head and controller variants.
        private static XnaVector3 pickRayOrigin;
        private static XnaVector3 pickRayHead;
        private static XnaVector3 pickRayUsed;
        private static bool pickRayValid;

        private static void PatchInteractionPick(Harmony harmony)
        {
            try
            {
                var shipInterior = smokeType!.Assembly.GetType("Barotrauma3D.Rendering.ShipInterior", throwOnError: false);
                var pick = shipInterior?.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                    .FirstOrDefault(m => m.Name == "Pick");
                if (pick == null)
                {
                    VRManager.Log("[BarotraumaVR] ShipInterior.Pick not found - interaction stays head-driven");
                    return;
                }
                var pre = typeof(Vr3D).GetMethod(nameof(Pick_Prefix), BindingFlags.NonPublic | BindingFlags.Static);
                harmony.Patch(pick, prefix: new HarmonyMethod(pre));
                VRManager.Log("[BarotraumaVR] 3D interaction follows the controller aim");
            }
            catch (Exception ex)
            {
                VRManager.Log($"[BarotraumaVR] interaction pick patch failed: {ex.GetType().Name}: {ex.Message}");
            }
        }

        private static void Pick_Prefix(ref XnaVector3 origin, ref XnaVector3 direction)
        {
            pickRayOrigin = origin;
            pickRayHead = direction;
            pickRayValid = StereoActive;
            if (!StereoActive || !controllerAimValid)
            {
                pickRayUsed = direction;
                return;
            }
            direction = controllerWorldDir;
            pickRayUsed = direction;
            if (!pickLogged)
            {
                pickLogged = true;
                VRManager.Log("[BarotraumaVR] interaction pick ray now comes from the controller");
            }
        }

        // ---------------------------------------------------------------
        // Door/hatch aim assist
        // ---------------------------------------------------------------
        // Hatches sit flush; the pick misses.
        // Unfocused nearby items get ray-tested here.
        // Whatever the beam nears focuses, triggerable like doors.

        private static PropertyInfo? controlledProp;
        private static PropertyInfo? charWorldPosProp;
        private static PropertyInfo? itemWorldPosProp;
        private static bool focusAssistLogged;

        private static void PatchFocusAssist(Harmony harmony)
        {
            try
            {
                Type? characterType = null;
                foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
                {
                    characterType = assembly.GetType("Barotrauma.Character", throwOnError: false);
                    if (characterType != null)
                        break;
                }
                if (characterType == null)
                    return;

                var itemType = characterType.Assembly.GetType("Barotrauma.Item", throwOnError: false);
                var find = characterType.GetMethods(BindingFlags.Public | BindingFlags.Instance)
                    .FirstOrDefault(m => m.Name == "FindClosestItem" && m.GetParameters().Length == 3);
                controlledProp = characterType.GetProperty("Controlled", BindingFlags.Public | BindingFlags.Static);
                charWorldPosProp = characterType.GetProperty("WorldPosition", BindingFlags.Public | BindingFlags.Instance);
                itemWorldPosProp = itemType?.GetProperty("WorldPosition", BindingFlags.Public | BindingFlags.Instance);
                if (find == null || controlledProp == null || charWorldPosProp == null || itemWorldPosProp == null)
                {
                    VRManager.Log("[BarotraumaVR] focus assist bindings incomplete - hatches stay hard to aim at");
                    return;
                }
                var post = typeof(Vr3D).GetMethod(nameof(FocusAssist_Postfix), BindingFlags.NonPublic | BindingFlags.Static);
                harmony.Patch(find, postfix: new HarmonyMethod(post));
                VRManager.Log("[BarotraumaVR] door/hatch aim assist ready");
            }
            catch (Exception ex)
            {
                VRManager.Log($"[BarotraumaVR] focus assist patch failed: {ex.GetType().Name}: {ex.Message}");
            }
        }

        // Low priority: 3D postfix first, assist fills.
        [HarmonyPriority(Priority.Low)]
        private static void FocusAssist_Postfix(object __instance, object[] __args, ref object __result)
        {
            try
            {
                if (!StereoActive || __result != null || !pickRayValid)
                    return;
                if (controlledProp == null || charWorldPosProp == null || itemWorldPosProp == null)
                    return;
                if (!ReferenceEquals(__instance, controlledProp.GetValue(null)))
                    return;
                if (__args == null || __args.Length == 0 || __args[0] is not System.Collections.IList items)
                    return;

                // Torso plus eye offset approximates head position.
                XnaVector2 headWorld = (XnaVector2)charWorldPosProp.GetValue(__instance)! + new XnaVector2(0f, 55f);
                XnaVector2 origin2 = new XnaVector2(pickRayOrigin.X, pickRayOrigin.Y);

                // The item closest to a ray center wins, not the nearest along it:
                // a crowded submarine holds several items inside any generous tolerance,
                // and range-order was grabbing neighbours instead of the aimed target.
                object? best = null;
                float bestPerp = float.MaxValue;
                foreach (object? entry in items)
                {
                    if (entry == null)
                        continue;
                    XnaVector2 world = (XnaVector2)itemWorldPosProp.GetValue(entry)!;
                    XnaVector2 rel = (world - headWorld) / 100f;
                    XnaVector2 point = origin2 + rel;

                    float perp = float.MaxValue;
                    if (handAimValid[1])
                        perp = MathF.Min(perp, RayPerp(pickRayUsed, point));
                    if (handAimValid[0])
                        perp = MathF.Min(perp, RayPerp(handWorldDir[0], point));
                    perp = MathF.Min(perp, RayPerp(pickRayHead, point));

                    if (perp < bestPerp)
                    {
                        best = entry;
                        bestPerp = perp;
                    }
                }
                if (bestPerp > 0.4f)
                    best = null;
                if (best != null)
                {
                    __result = best;
                    if (!focusAssistLogged)
                    {
                        focusAssistLogged = true;
                        VRManager.Log("[BarotraumaVR] aim assist focused its first item");
                    }
                }
            }
            catch { }

            // Perpendicular distance in the game plane; items outside the aim
            // window score max so they never win. The window is angular beyond
            // arm's length and absolute up close, like every VR aim assist.
            static float RayPerp(XnaVector3 rayDir, XnaVector2 point)
            {
                XnaVector2 o = new XnaVector2(pickRayOrigin.X, pickRayOrigin.Y);
                XnaVector2 d = new XnaVector2(rayDir.X, rayDir.Y);
                float len = d.Length();
                if (len < 0.05f)
                    return float.MaxValue;
                d /= len;
                XnaVector2 to = point - o;
                float t = XnaVector2.Dot(to, d);
                if (t < 0.1f || t > 3.5f)
                    return float.MaxValue;
                float perp = (to - d * t).Length();
                if (perp > t * 0.45f + 0.08f)
                    return float.MaxValue;
                return perp;
            }
        }

        /// <summary>Per-frame controller aim in world space.</summary>
        private static readonly XnaVector3[] handWorldDir = new XnaVector3[2];
        private static readonly bool[] handAimValid = new bool[2];

        private static void UpdateControllerAim(XrBridge.FrameInfo frame)
        {
            controllerAimValid = false;
            handAimValid[0] = handAimValid[1] = false;
            try
            {
                XrBridge.bvr_xr_get_input(out var input);
                var hands = input.Hands;
                if (hands == null || hands.Length < 2)
                    return;
                // Exact rotation composition instead of additive angles: the yaw/pitch
                // roundtrip degrades near vertical aim (gimbal noise plus the pitch
                // clamp), which is exactly how players aim at floor hatches. The
                // controller turns rigidly with the head, so rotate the recentered
                // controller direction by whatever rotates the recentered head into
                // the camera forward - accurate at every pitch, snap turn included.
                var headXR = VrLayout.RecenteredHeadDir(frame.Views[0].Orientation);
                var camF = new System.Numerics.Vector3(pickRayHead.X, pickRayHead.Y, pickRayHead.Z);
                if (!pickRayValid)
                    camF = headXR;
                for (int hand = 0; hand < 2; hand++)
                {
                    if (hands[hand].PoseValid == 0)
                        continue;
                    var dir = VrLayout.RecenteredHeadDir(hands[hand].AimOrientation);
                    var rotated = RotateLike(headXR, camF, dir);
                    handWorldDir[hand] = new XnaVector3(rotated.X, rotated.Y, rotated.Z);
                    handAimValid[hand] = true;
                }
                int bestHand = handAimValid[1] ? 1 : handAimValid[0] ? 0 : -1;
                if (bestHand >= 0)
                {
                    controllerWorldDir = handWorldDir[bestHand];
                    controllerAimValid = true;
                }
            }
            catch { }
        }

        /// <summary>Rotate dir by the minimal rotation taking headRef onto camRef.</summary>
        private static System.Numerics.Vector3 RotateLike(System.Numerics.Vector3 headRef, System.Numerics.Vector3 camRef, System.Numerics.Vector3 dir)
        {
            float dot = System.Numerics.Vector3.Dot(headRef, camRef);
            if (dot > 0.9999f)
                return dir;
            var axis = System.Numerics.Vector3.Cross(headRef, camRef);
            float sin = axis.Length();
            if (sin < 1e-5f)
                return dir;
            axis /= sin;
            float cos = Math.Clamp(dot, -1f, 1f);
            // Rodrigues rotation of dir about axis by the angle between the references.
            float oneMinusCos = 1f - cos;
            float ax = System.Numerics.Vector3.Dot(axis, dir);
            var cross = System.Numerics.Vector3.Cross(axis, dir);
            return dir * cos + cross * sin + axis * ax * oneMinusCos;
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

        /// <summary>No mouse/stick look while head drives.</summary>
        private static bool SkipLook_Prefix()
        {
            return !StereoActive;
        }

        private static void Fov_Postfix(ref float __result)
        {
            if (StereoActive && vertFovDeg > 30f)
                __result = vertFovDeg;
        }

        /// <summary>Before Draw3D: become left eye, apply head.</summary>
        private static void Draw3D_Prefix(object __instance)
        {
            if (!StereoActive || reentrant)
                return;
            eyePassActive = true;
            currentEye = 0;
            InjectHeadLook(__instance);
        }

        /// <summary>After Draw3D: copy left, render right, copy.</summary>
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

        /// <summary>Stereo offset and FOV correction in view matrix.</summary>
        private static int sampleCameraHits;
        private static int sampleCameraStereoHits;

        private static void SampleCamera_Postfix(ref XnaMatrix view)
        {
            sampleCameraHits++;
            if (!eyePassActive || currentEye < 0)
                return;
            sampleCameraStereoHits++;

            int eye = currentEye;
            // Eye offset is +X in view space.
            float sign = eye == 0 ? -1f : 1f;
            float tx = -sign * eyeIpdHalf;

            XnaMatrix adjust;
            if (eyeFovValid)
            {
                // Exact per-eye frustum: asymmetric FOV needs shear.
                // x_ndc = (a*u - b)/T0 per derivation.
                // T0 is render projection tan, never headset fov.
                float tv0 = MathF.Tan(MathHelper.ToRadians(renderVfovDeg) * 0.5f);
                float t0 = viewportAspect * tv0;
                float sxv = tanR[eye] + tanL[eye];
                float dxv = tanR[eye] - tanL[eye];
                float syv = tanU[eye] + tanD[eye];
                float dyv = tanU[eye] - tanD[eye];
                float a = 2f * t0 / dxv;
                float b = t0 * sxv / dxv;
                float c = 2f * tv0 / dyv;
                float d = tv0 * syv / dyv;
                // Row-vector: x' = a*x + b*z + tx.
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
            // Row-vector: original view first, then correction.
            view = view * adjust;
        }

        /// <summary>Controllers pose as gamepad player 1.</summary>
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

            // Unified bindings press fixed virtual gamepad buttons.
            var buttons = new System.Collections.Generic.List<Buttons>();
            if (VrPad.Down(VrPad.PadAction.SwimUp)) buttons.Add(Buttons.A);
            if (VrPad.Down(VrPad.PadAction.Deselect)) buttons.Add(Buttons.B);
            if (VrPad.Down(VrPad.PadAction.Select)) buttons.Add(Buttons.X);
            if (VrPad.Down(VrPad.PadAction.Use)) buttons.Add(Buttons.Y);
            if (VrPad.Down(VrPad.PadAction.InfoTab)) buttons.Add(Buttons.Back);
            if (VrPad.RawDown(VrPad.PadInput.LStickClick)) buttons.Add(Buttons.LeftStick);   // toggle run
            if (VrPad.Down(VrPad.PadAction.SwimDown)) buttons.Add(Buttons.DPadDown);
            if (VrPad.Down(VrPad.PadAction.Ragdoll)) buttons.Add(Buttons.DPadRight);
            if (VrPad.Down(VrPad.PadAction.Health)) buttons.Add(Buttons.DPadUp);

            var move = new XnaVector2(left.StickX, left.StickY);
            __result = new GamePadState(move, XnaVector2.Zero, left.Trigger, right.Trigger, buttons.ToArray());
        }

        // ---------------------------------------------------------------
        // Per-frame driving
        // ---------------------------------------------------------------

        /// <summary>Toggle Barotrauma 3D like F8.</summary>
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

        /// <summary>Headset geometry per frame: eye distance, FOV.</summary>
        public static void UpdateHeadset(XrBridge.FrameInfo frame)
        {
            lastFrame = frame;
            lastFrameValid = frame.ViewsValid != 0;
            UpdateControllerAim(frame);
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

            if (StereoActive)
                diagFrames++;
            if (StereoActive && diagFrames == 90)
            {
                VRManager.Log($"[BarotraumaVR] 3D stereo selfcheck: fovValid={eyeFovValid} vfov={vertFovDeg:0.0} renderFov={renderVfovDeg:0.0} " +
                    $"tanL={tanL[0]:0.00}/{tanL[1]:0.00} tanR={tanR[0]:0.00}/{tanR[1]:0.00} ipd={eyeIpdHalf * 2000f:0}mm " +
                    $"sampleCam hits={sampleCameraHits} stereoHits={sampleCameraStereoHits}");
            }
            if (!StereoActive)
                diagFrames = 0;

            // NDC mapping fixed; render projection keeps monitor aspect.
            int width = GamePixels("GraphicsWidth");
            int height = GamePixels("GraphicsHeight");
            viewportAspect = width > 0 && height > 0 ? (float)width / height : 16f / 9f;

            // Render fov is 3DMOD camera.FovDegrees, never headset.
            try
            {
                object? renderer = activeField?.GetValue(null);
                object? cam = renderer == null || cameraField == null ? null : cameraField.GetValue(renderer);
                if (cam != null)
                {
                    if (fovDegreesProp == null)
                        fovDegreesProp = cam.GetType().GetProperty("FovDegrees",
                            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    if (fovDegreesProp != null && fovDegreesProp.GetValue(cam) is float fd && fd > 20f && fd < 150f)
                        renderVfovDeg = fd;
                }
            }
            catch { }

            // Right stick adds yaw: smooth default, snap steps.
            XrBridge.bvr_xr_get_input(out var input);
            var hands = input.Hands;
            if (hands != null && hands.Length >= 2)
            {
                float sx = hands[1].StickX;
                float dt = frame.PredictedDisplayPeriod > 0 ? frame.PredictedDisplayPeriod / 1e9f : 0.016f;
                if (VrSettings.UseSnapTurn)
                {
                    if (MathF.Abs(sx) > 0.5f && !snapPrimed)
                    {
                        snapPrimed = true;
                        stickYawDeg += MathF.Sign(sx) * VrSettings.SnapAngleDeg;
                    }
                    else if (MathF.Abs(sx) < 0.3f)
                    {
                        snapPrimed = false;
                    }
                }
                else if (MathF.Abs(sx) > 0.25f)
                {
                    stickYawDeg += sx * VrSettings.TurnSpeedDegPerSec * dt;
                }
            }
        }

        /// <summary>Head becomes camera yaw/pitch each frame.</summary>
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

            float yaw = baseYawDeg + stickYawDeg + yawH;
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

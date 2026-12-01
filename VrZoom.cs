using System;
using System.Reflection;
using HarmonyLib;
using Microsoft.Xna.Framework;
using XnaMatrix = Microsoft.Xna.Framework.Matrix;

namespace BarotraumaVR
{
    /// <summary>
    /// VR-only zoom-out: while VR is on, the world renders at Zoom * Factor, so
    /// the panorama carries a wider slice of the level instead of stretching the
    /// same pixels over a bigger arc. Flat-screen play is untouched.
    ///
    /// The game's own zoom logic (smoothing, mouse wheel, input) keeps working in
    /// unscaled units; the scaling is applied to the two render matrices after
    /// UpdateTransform, so picking, aiming and eye shifts stay consistent - they
    /// all read the same camera matrices. WorldView (the culling rectangle) is
    /// inflated to match, otherwise geometry at the wider edges would be culled.
    /// </summary>
    internal static class VrZoom
    {
        /// <summary>Effective world scale in VR: smaller = more area visible. 0.7 ≈ +43% area.</summary>
        public static float Factor = 0.7f;

        private static bool applied;
        private static FieldInfo? transformField;
        private static FieldInfo? shaderTransformField;
        private static FieldInfo? zoomField;
        private static PropertyInfo? worldViewProp;
        private static PropertyInfo? resolutionProp;
        private static bool loggedFail;
        private static bool loggedReady;

        public static void Apply(Harmony harmony)
        {
            if (applied)
                return;
            try
            {
                Type? cameraType = null;
                foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
                {
                    cameraType = assembly.GetType("Barotrauma.Camera", throwOnError: false);
                    if (cameraType != null)
                        break;
                }
                if (cameraType == null)
                    return;

                transformField = cameraType.GetField("transform", BindingFlags.NonPublic | BindingFlags.Instance);
                shaderTransformField = cameraType.GetField("shaderTransform", BindingFlags.NonPublic | BindingFlags.Instance);
                zoomField = cameraType.GetField("zoom", BindingFlags.NonPublic | BindingFlags.Instance);
                worldViewProp = cameraType.GetProperty("WorldView", BindingFlags.Public | BindingFlags.Instance);
                resolutionProp = cameraType.GetProperty("Resolution", BindingFlags.Public | BindingFlags.Instance);

                var updateTransform = cameraType.GetMethod("UpdateTransform", BindingFlags.Public | BindingFlags.Instance);
                if (transformField == null || shaderTransformField == null || zoomField == null || worldViewProp == null || updateTransform == null)
                {
                    VRManager.Log("[BarotraumaVR] Camera internals missing - VR zoom-out disabled");
                    return;
                }

                var postfix = typeof(VrZoom).GetMethod(nameof(UpdateTransform_Postfix), BindingFlags.NonPublic | BindingFlags.Static);
                harmony.Patch(updateTransform, postfix: new HarmonyMethod(postfix));
                applied = true;
            }
            catch (Exception ex)
            {
                VRManager.Log($"[BarotraumaVR] VR zoom patch failed: {ex.GetType().Name}: {ex.Message}");
            }
        }

        private static void UpdateTransform_Postfix(object __instance)
        {
            // Never in Barotrauma 3D camera mode: there the camera belongs to the
            // 3D renderer (its own zoom/position logic), and scaling the 2D
            // matrices only corrupts the HUD and inventory drawn through them.
            if (!VRManager.IsVRActive || Vr3D.StereoActive || MathF.Abs(Factor - 1f) < 0.001f)
                return;
            try
            {
                float zoom = zoomField!.GetValue(__instance) is float z ? z : 1f;
                if (zoom <= 0.0001f)
                    return;

                int resX = 1920, resY = 1080;
                if (resolutionProp?.GetValue(__instance) is Point res)
                {
                    resX = res.X;
                    resY = res.Y;
                }

                // Scale the render matrices about the screen center: uniform screen-space
                // scaling commutes with the camera rotation and equals a true zoom-out.
                float cx = resX * 0.5f;
                float cy = resY * 0.5f;
                var adjust = XnaMatrix.CreateTranslation(-cx, -cy, 0f)
                    * XnaMatrix.CreateScale(Factor, Factor, 1f)
                    * XnaMatrix.CreateTranslation(cx, cy, 0f);

                if (transformField!.GetValue(__instance) is XnaMatrix t)
                    transformField.SetValue(__instance, t * adjust);
                if (shaderTransformField!.GetValue(__instance) is XnaMatrix st)
                    shaderTransformField.SetValue(__instance, st * adjust);

                // Inflate the culling rectangle so geometry in the wider area is not culled.
                if (worldViewProp!.GetValue(__instance) is Rectangle view)
                {
                    float effZoom = zoom * Factor;
                    int w = (int)(resX / effZoom);
                    int h = (int)(resY / effZoom);
                    int centerX = view.X + view.Width / 2;
                    int centerY = view.Y - view.Height / 2;
                    var inflated = new Rectangle(centerX - w / 2, centerY + h / 2, w, h);
                    var setter = worldViewProp.GetSetMethod(true);
                    if (setter != null)
                        setter.Invoke(__instance, new object[] { inflated });
                    else
                        worldViewProp.SetValue(__instance, inflated);
                }

                if (!loggedReady)
                {
                    loggedReady = true;
                    VRManager.Log($"[BarotraumaVR] VR zoom-out x{Factor:0.00}: wider level area fills the panorama");
                }
            }
            catch (Exception ex)
            {
                if (!loggedFail)
                {
                    loggedFail = true;
                    VRManager.Log($"[BarotraumaVR] VR zoom-out failed: {ex.GetType().Name}: {ex.Message}");
                }
            }
        }
    }
}

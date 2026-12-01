using System;
using System.Collections.Generic;

namespace BarotraumaVR
{
    /// <summary>
    /// Unified controller bindings driving both VR modes.
    /// Triggers and stick clicks stay fixed: positional meaning.
    /// </summary>
    public static class VrPad
    {
        public enum PadInput
        {
            None = 0,
            A,
            B,
            X,
            Y,
            Menu,
            LSqueeze,
            RSqueeze,
            LStickClick,
            RStickClick,
        }

        public enum PadAction
        {
            Use,
            Select,
            Deselect,
            Health,
            Ragdoll,
            DropItem,
            MiddleClick,
            SwimUp,
            SwimDown,
            InfoTab,
        }

        private static readonly Dictionary<PadAction, PadInput> map = new();
        private static readonly Dictionary<PadInput, bool> downNow = new();
        private static readonly Dictionary<PadInput, bool> downPrev = new();

        /// <summary>Default bindings; swim unbound, look-directed instead.</summary>
        public static readonly (PadAction action, PadInput input, string label)[] Defaults =
        {
            (PadAction.Use,         PadInput.Y,           "Use"),
            (PadAction.Select,      PadInput.X,           "Select"),
            (PadAction.Deselect,    PadInput.B,           "Deselect"),
            (PadAction.Health,      PadInput.RSqueeze,    "Health"),
            (PadAction.Ragdoll,     PadInput.LSqueeze,    "Ragdoll"),
            (PadAction.DropItem,    PadInput.RStickClick, "Drop item"),
            (PadAction.MiddleClick, PadInput.A,           "Middle mouse / orders"),
            (PadAction.SwimUp,      PadInput.None,        "Swim up (3D)"),
            (PadAction.SwimDown,    PadInput.None,        "Swim down (3D)"),
            (PadAction.InfoTab,     PadInput.Menu,        "Info tab"),
        };

        public static PadInput InputOf(PadAction action)
        {
            PadInput fallback = PadInput.None;
            foreach (var entry in Defaults)
            {
                if (entry.action == action)
                {
                    fallback = entry.input;
                    break;
                }
            }
            // Live setting value; default before registration.
            return VrSettings.PadInputFor(action, fallback);
        }

        public static void SetBinding(PadAction action, PadInput input)
        {
            map[action] = input;
        }

        public static PadInput ParseInput(string? text)
        {
            return Enum.TryParse<PadInput>(text ?? "", ignoreCase: true, out var input) ? input : PadInput.None;
        }

        /// <summary>Per-frame controller snapshot; Hit() edges follow.</summary>
        public static void Sample()
        {
            foreach (PadInput pad in Enum.GetValues(typeof(PadInput)))
                downPrev[pad] = downNow.TryGetValue(pad, out var was) && was;

            foreach (PadInput pad in Enum.GetValues(typeof(PadInput)))
                downNow[pad] = false;

            if (!VRManager.IsVRActive)
            {
                return;
            }

            XrBridge.bvr_xr_get_input(out var input);
            var hands = input.Hands;
            if (hands == null || hands.Length < 2)
                return;

            uint b = input.Buttons;
            downNow[PadInput.A] = (b & 1) != 0;
            downNow[PadInput.B] = (b & 2) != 0;
            downNow[PadInput.X] = (b & 4) != 0;
            downNow[PadInput.Y] = (b & 8) != 0;
            downNow[PadInput.Menu] = (b & 16) != 0;
            downNow[PadInput.LSqueeze] = hands[0].Squeeze >= 0.55f;
            downNow[PadInput.RSqueeze] = hands[1].Squeeze >= 0.55f;
            downNow[PadInput.LStickClick] = hands[0].StickClick != 0;
            downNow[PadInput.RStickClick] = hands[1].StickClick != 0;
        }

        public static bool Down(PadAction action)
        {
            var input = InputOf(action);
            return input != PadInput.None && downNow.TryGetValue(input, out var down) && down;
        }

        /// <summary>True only on input press frame.</summary>
        public static bool Hit(PadAction action)
        {
            var input = InputOf(action);
            if (input == PadInput.None)
                return false;
            bool now = downNow.TryGetValue(input, out var n) && n;
            bool before = downPrev.TryGetValue(input, out var p) && p;
            return now && !before;
        }

        public static bool RawDown(PadInput input)
        {
            return input != PadInput.None && downNow.TryGetValue(input, out var down) && down;
        }
    }
}

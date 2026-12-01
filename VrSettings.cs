using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Xml.Linq;
using Barotrauma;
using Barotrauma.Networking;
using Barotrauma.Plugins;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Input;

namespace BarotraumaVR
{
    /// <summary>Mod settings in vanilla menu via ISettingsService.</summary>
    public static class VrSettings
    {
        private sealed class HeadingSetting : BaseSetting<bool>
        {
            private readonly LocalizedString text;

            public HeadingSetting(string name, LocalizedString text) : base(("heading." + name).ToIdentifier(), false)
            {
                this.text = text;
                ShowInUI = true;
            }

            public override void Load(XElement element) { }
            public override void Save(XElement element) { }
            public override void WriteMessage(IWriteMessage message) { }
            public override void ReadMessage(IReadMessage message) { }

            public override void CreateUI()
            {
                MainUI = new GUIFrame(new RectTransform((X: 1f, Y: 0.07f), null), null);
                RectTransform rectT = new RectTransform(Vector2.One, MainUI.RectTransform);
                new GUITextBlock(rectT, text, null, GUIStyle.SubHeadingFont, Alignment.BottomLeft);
            }
        }

        /// <summary>Key-bind setting with capture button.</summary>
        public sealed class KeyBindSetting : BaseSetting<string>
        {
            private GUIButton? button;
            private bool listening;
            private bool startedThisFrame;

            public LocalizedString Label { get; }
            public LocalizedString? ToolTip { get; }
            public KeyOrMouse Binding => Parse(Value) ?? Parse(DefaultValue) ?? new KeyOrMouse(Keys.None);

            public KeyBindSetting(string name, string defaultValue, LocalizedString label, LocalizedString? toolTip = null)
                : base(name.ToIdentifier(), defaultValue)
            {
                Label = label;
                ToolTip = toolTip;
                ShowInUI = true;
            }

            public bool IsDown()
            {
                return Binding.IsDown();
            }

            public static KeyOrMouse? Parse(string? text)
            {
                if (string.IsNullOrWhiteSpace(text))
                    return null;
                if (Enum.TryParse<MouseButton>(text, ignoreCase: true, out var mb) && mb != MouseButton.None)
                    return new KeyOrMouse(mb);
                if (Enum.TryParse<Keys>(text, ignoreCase: true, out var key))
                    return new KeyOrMouse(key);
                return null;
            }

            private static string Format(KeyOrMouse binding)
            {
                return binding.MouseButton == MouseButton.None ? binding.Key.ToString() : binding.MouseButton.ToString();
            }

            public override void Load(XElement element)
            {
                KeyOrMouse? parsed = Parse(element.GetAttributeString("value", DefaultValue));
                Value = parsed != null ? Format(parsed) : DefaultValue;
            }

            public override void Save(XElement element)
            {
                element.SetAttributeValue("value", Value);
            }

            public override void WriteMessage(IWriteMessage message)
            {
                message.WriteString(Value);
            }

            public override void ReadMessage(IReadMessage message)
            {
                Value = message.ReadString();
            }

            public override void Revert()
            {
                base.Revert();
                listening = false;
            }

            public override void CreateUI()
            {
                MainUI = new GUIFrame(new RectTransform((X: 1f, Y: 0.06f), null), null);
                GUILayoutGroup layout = new GUILayoutGroup(new RectTransform(Vector2.One, MainUI.RectTransform), isHorizontal: true)
                {
                    Stretch = true
                };
                RectTransform rectT = new RectTransform((X: 0.6f, Y: 1f), layout.RectTransform);
                GUITextBlock textBlock = new GUITextBlock(rectT, Label, null, GUIStyle.SmallFont);
                if (ToolTip != null)
                    textBlock.ToolTip = ToolTip;
                button = new GUIButton(new RectTransform((X: 0.4f, Y: 1f), layout.RectTransform), NameOf(PendingValue), Alignment.Center, "GUITextBoxNoIcon")
                {
                    OnClicked = delegate
                    {
                        listening = !listening;
                        startedThisFrame = listening;
                        return true;
                    },
                    OnAddedToGUIUpdateList = delegate(GUIComponent component)
                    {
                        component.Enabled = CanClientEdit;
                        ((GUIButton)component).Selected = listening;
                        ((GUIButton)component).Text = listening ? (LocalizedString)"..." : NameOf(PendingValue);
                    }
                };
                if (ToolTip != null)
                    button.ToolTip = ToolTip;
                new GUICustomComponent(new RectTransform(Vector2.Zero, MainUI.RectTransform), null, delegate { Listen(); });
            }

            private static LocalizedString NameOf(string value)
            {
                return Parse(value)?.Name ?? (LocalizedString)value;
            }

            private void Listen()
            {
                if (!listening)
                    return;
                if (startedThisFrame)
                {
                    startedThisFrame = false;
                    return;
                }
                KeyOrMouse? captured = null;
                Keys[] pressed = PlayerInput.GetKeyboardState.GetPressedKeys();
                if (pressed.Length != 0)
                {
                    if (pressed.Contains(Keys.Escape))
                    {
                        listening = false;
                        return;
                    }
                    captured = pressed[0];
                }
                else if (PlayerInput.PrimaryMouseButtonClicked()) captured = MouseButton.PrimaryMouse;
                else if (PlayerInput.SecondaryMouseButtonClicked()) captured = MouseButton.SecondaryMouse;
                else if (PlayerInput.MidButtonClicked()) captured = MouseButton.MiddleMouse;
                else if (PlayerInput.Mouse4ButtonClicked()) captured = MouseButton.MouseButton4;
                else if (PlayerInput.Mouse5ButtonClicked()) captured = MouseButton.MouseButton5;
                else if (PlayerInput.MouseWheelUpClicked()) captured = MouseButton.MouseWheelUp;
                else if (PlayerInput.MouseWheelDownClicked()) captured = MouseButton.MouseWheelDown;

                if (captured != null)
                {
                    PendingValue = Format(captured);
                    listening = false;
                }
            }
        }

        /// <summary>Controller binding: click cycles available inputs.</summary>
        public sealed class PadBindSetting : BaseSetting<string>
        {
            private static readonly string[] Options =
            {
                "None", "A", "B", "X", "Y", "Menu", "LSqueeze", "RSqueeze", "LStickClick", "RStickClick"
            };

            public LocalizedString Label { get; }

            public PadBindSetting(string name, string defaultValue, LocalizedString label)
                : base(name.ToIdentifier(), defaultValue)
            {
                Label = label;
                ShowInUI = true;
            }

            public override void Load(XElement element)
            {
                string value = element.GetAttributeString("value", DefaultValue);
                Value = Array.IndexOf(Options, value) >= 0 ? value : DefaultValue;
            }

            public override void Save(XElement element)
            {
                element.SetAttributeValue("value", Value);
            }

            public override void WriteMessage(IWriteMessage message)
            {
                message.WriteString(Value);
            }

            public override void ReadMessage(IReadMessage message)
            {
                Value = message.ReadString();
            }

            public override void CreateUI()
            {
                MainUI = new GUIFrame(new RectTransform((X: 1f, Y: 0.06f), null), null);
                GUILayoutGroup layout = new GUILayoutGroup(new RectTransform(Vector2.One, MainUI.RectTransform), isHorizontal: true)
                {
                    Stretch = true
                };
                RectTransform rectT = new RectTransform((X: 0.6f, Y: 1f), layout.RectTransform);
                new GUITextBlock(rectT, Label, null, GUIStyle.SmallFont);
                new GUIButton(new RectTransform((X: 0.4f, Y: 1f), layout.RectTransform), PendingValue, Alignment.Center, "GUITextBoxNoIcon")
                {
                    OnClicked = delegate
                    {
                        int index = Array.IndexOf(Options, PendingValue);
                        PendingValue = Options[(index + 1) % Options.Length];
                        return true;
                    },
                    OnAddedToGUIUpdateList = delegate(GUIComponent component)
                    {
                        component.Enabled = CanClientEdit;
                        ((GUIButton)component).Text = PendingValue;
                    }
                };
            }
        }

        private static KeyBindSetting? toggleVr;
        private static KeyBindSetting? recenterVr;
        private static FloatSetting? turnSpeed;
        private static BooleanSetting? snapTurn;
        private static FloatSetting? snapAngle;
        private static FloatSetting? zoomFactor;
        private static BooleanSetting? laserPointer;
        private static BooleanSetting? laserAlwaysOn;
        private static BooleanSetting? haptics;
        private static bool registered;
        private static readonly Dictionary<VrPad.PadAction, PadBindSetting> padBinds = new();

        /// <summary>Bound input: live setting value or default.</summary>
        public static VrPad.PadInput PadInputFor(VrPad.PadAction action, VrPad.PadInput fallback)
        {
            if (padBinds.TryGetValue(action, out var setting))
            {
                var parsed = VrPad.ParseInput(setting.Value);
                if (parsed != VrPad.PadInput.None || setting.Value == "None")
                    return parsed;
            }
            return fallback;
        }

        public static void Register(ISettingsService service)
        {
            if (registered)
                return;
            registered = true;

            service.RegisterSetting(new HeadingSetting("vrcontrols", "VR Controls"));
            toggleVr = Bind(service, "ToggleVR", "F10", "Toggle VR");
            recenterVr = Bind(service, "RecenterVR", "F11", "Recenter VR view");

            service.RegisterSetting(new HeadingSetting("vrcomfort", "VR Comfort"));
            turnSpeed = Float(service, "TurnSpeed", 120f, 30f, 360f, 10f, "F0", "Smooth turn speed (degrees/sec)");
            snapTurn = Bool(service, "SnapTurn", false, "Snap turn instead of smooth");
            snapAngle = Float(service, "SnapAngle", 45f, 15f, 90f, 5f, "F0", "Snap turn angle (degrees)");
            zoomFactor = Float(service, "ZoomFactor", 1f, 0.4f, 1f, 0.05f, "F2", "VR world zoom (smaller = wider view)");

            service.RegisterSetting(new HeadingSetting("vrpointer", "VR Pointer"));
            laserPointer = Bool(service, "LaserPointer", true, "Laser pointer beam");
            laserAlwaysOn = Bool(service, "LaserAlwaysOn", false, "Beam always visible (off = only on interactive)");
            haptics = Bool(service, "Haptics", true, "Controller vibration feedback");

            service.RegisterSetting(new HeadingSetting("vrcontroller", "VR Controller (click to cycle)"));
            foreach (var entry in VrPad.Defaults)
            {
                var setting = new PadBindSetting("Pad" + entry.action, entry.input.ToString(), entry.label);
                service.RegisterSetting(setting);
                padBinds[entry.action] = setting;
            }

            VRManager.Log("[BarotraumaVR] settings registered in the mod settings menu");
        }

        private static KeyBindSetting Bind(ISettingsService service, string name, string value, string label)
        {
            var setting = new KeyBindSetting(name, value, label);
            service.RegisterSetting(setting);
            return setting;
        }

        private static BooleanSetting Bool(ISettingsService service, string name, bool value, string label)
        {
            var setting = new BooleanSetting(name.ToIdentifier(), value, label) { ShowInUI = true };
            service.RegisterSetting(setting);
            return setting;
        }

        private static FloatSetting Float(ISettingsService service, string name, float value, float min, float max, float step, string format, string label)
        {
            var setting = new FloatSetting(name.ToIdentifier(), value, label)
            {
                Range = new Vector2(min, max),
                StepValue = step,
                UseSlider = true,
                ShowInUI = true,
                LabelFunc = (float v) => v.ToString(format, CultureInfo.CurrentCulture)
            };
            service.RegisterSetting(setting);
            return setting;
        }

        public static KeyBindSetting? ToggleVRKey => toggleVr;
        public static KeyBindSetting? RecenterVRKey => recenterVr;
        public static float TurnSpeedDegPerSec => turnSpeed?.Value ?? 120f;
        public static bool UseSnapTurn => snapTurn?.Value ?? false;
        public static float SnapAngleDeg => snapAngle?.Value ?? 45f;
        public static float ZoomFactorValue => zoomFactor?.Value ?? 1f;
        public static bool LaserEnabled => laserPointer?.Value ?? true;
        public static bool LaserAlwaysVisible => laserAlwaysOn?.Value ?? false;
        public static bool HapticsEnabled => haptics?.Value ?? true;
    }
}

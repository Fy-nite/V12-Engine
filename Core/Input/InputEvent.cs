using System;
using System.Numerics;
using System.Collections.Generic;

namespace V12.Core.Input
{
    public class InputEvent
    {
        public InputEventType Type { get; set; }
        public string Name { get; set; } = string.Empty; // logical name e.g. "Jump", "MoveX"
        /// <summary>Physical key for raw key edges (null for named actions/axes).</summary>
        public InputKey? Key { get; set; }
        /// <summary>Physical gamepad button for raw pad edges.</summary>
        public GamepadButton? PadButton { get; set; }
        /// <summary>Physical gamepad axis carrying <see cref="Value"/>.</summary>
        public GamepadAxis? PadAxis { get; set; }
        /// <summary>Gamepad device index that produced the event (0 when unset).</summary>
        public int Device { get; set; }
        public float Value { get; set; } = 0f; // axis or analog magnitude
        public System.Numerics.Vector2 Pointer { get; set; }
        /// <summary>
        /// Pointer position normalised to the drawable surface (0..1), so a
        /// gameplay tool does not have to know the UI design size.
        /// </summary>
        public System.Numerics.Vector2 PointerNormalized { get; set; }
        /// <summary>Device that produced the pointer event.</summary>
        public InputPointerKind PointerKind { get; set; } = InputPointerKind.Mouse;
        /// <summary>
        /// Pen pressure in 0..1. Mouse and touch events use 1. A pen hovering
        /// above the surface reports 0.
        /// </summary>
        public float Pressure { get; set; } = 1f;
        /// <summary>Pen tilt, passed through from the host (device units).</summary>
        public System.Numerics.Vector2 Tilt { get; set; }
        /// <summary>True when the pen is inverted to its eraser end.</summary>
        public bool PenInverted { get; set; }
        public PointerButton Button { get; set; }
        public char Character { get; set; }
        public bool IsPressed { get; set; }
        /// <summary>Set by a UI/input consumer to stop propagation to later handlers.</summary>
        public bool Handled { get; set; }
        public double Timestamp { get; set; } = DateTime.UtcNow.Subtract(DateTime.UnixEpoch).TotalSeconds;
        public Dictionary<string, object>? Meta { get; set; }
    }
}


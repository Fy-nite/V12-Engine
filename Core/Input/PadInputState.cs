using System.Collections.Generic;

namespace V12.Core.Input
{
    /// <summary>
    /// Live state for one connected gamepad. <see cref="InputService"/> keeps one
    /// of these per device id so tools and editors can tell pads apart instead of
    /// collapsing every controller into one logical device.
    /// </summary>
    public sealed class PadInputState
    {
        private readonly HashSet<GamepadButton> _buttons = new();
        private readonly Dictionary<GamepadAxis, float> _axes = new();

        public PadInputState(int device)
        {
            Device = device;
        }

        /// <summary>Host-assigned device index.</summary>
        public int Device { get; }

        /// <summary>Buttons currently held on this pad.</summary>
        public IReadOnlyCollection<GamepadButton> Buttons => _buttons;

        /// <summary>Latest axis values published by this pad.</summary>
        public IReadOnlyDictionary<GamepadAxis, float> Axes => _axes;

        public bool IsDown(GamepadButton button) => _buttons.Contains(button);

        public float GetAxis(GamepadAxis axis)
            => _axes.TryGetValue(axis, out var value) ? value : 0f;

        internal void SetButton(GamepadButton button, bool down)
        {
            if (down) _buttons.Add(button);
            else _buttons.Remove(button);
        }

        internal void SetAxis(GamepadAxis axis, float value)
            => _axes[axis] = value;

        internal PadInputState Clone()
        {
            var copy = new PadInputState(Device);
            foreach (var button in _buttons)
                copy._buttons.Add(button);
            foreach (var (axis, value) in _axes)
                copy._axes[axis] = value;
            return copy;
        }
    }
}

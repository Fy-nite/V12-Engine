using System.Collections.Generic;
using System;
using V12.Core.Core.Interfaces;

namespace V12.Core.Input
{
    /// <summary>
    /// Central input dispatch. Hosts push raw events here; gameplay and tools
    /// subscribe as <see cref="IInputHandler"/>s. The service also records the
    /// latest raw state as an <see cref="InputSnapshot"/>, so an editor or a
    /// camera controller can poll pointer/keys without racing the UI handlers
    /// that consume the same events.
    ///
    /// Recording happens before dispatch. Paper (or any other UI) may still mark
    /// an event handled, but the snapshot keeps the fact that the pointer moved
    /// and which buttons are down. That is what viewport picking and editor
    /// cameras need.
    /// </summary>
    public class InputService : IInputService, IInputSource
    {
        readonly List<IInputHandler> _handlers = new();
        readonly object _lock = new();
        readonly object _snapshotLock = new();
        readonly Dictionary<int, PadInputState> _pads = new();
        InputSnapshot _snapshot = new()
        {
            PressedKeys = new HashSet<int>(),
            WindowActive = true,
            PointerKind = InputPointerKind.Unknown,
            PointerPressure = 1f,
        };
        int _lastPadDevice = -1;

        public bool UiCapturesPointer { get; set; }
        public bool UiCapturesKeyboard { get; set; }

        /// <summary>
        /// Flip the vertical mouse wheel. Hosts set this from a user preference;
        /// the event is inverted before it is recorded and dispatched, so Paper
        /// panels, Origami chrome and camera dolly all scroll the same way.
        /// </summary>
        public bool InvertWheel { get; set; }

        /// <summary>True while the host window has focus. Hosts may set this.</summary>
        public bool WindowActive
        {
            get { lock (_snapshotLock) return _snapshot.WindowActive; }
            set { lock (_snapshotLock) _snapshot.WindowActive = value; }
        }

        /// <summary>True while the host has captured/locked the pointer.</summary>
        public bool MouseLocked
        {
            get { lock (_snapshotLock) return _snapshot.MouseLocked; }
            set { lock (_snapshotLock) _snapshot.MouseLocked = value; }
        }

        public void Initialize() { }
        public void Initialize(GameRoot gameRoot) { }

        public void Update(float deltaTime) { }

        public void RegisterHandler(IInputHandler handler)
        {
            if (handler == null) return;
            lock (_lock) { if (!_handlers.Contains(handler)) _handlers.Add(handler); }
        }

        public void Update(GameRoot g) { }
        public void UnregisterHandler(IInputHandler handler)
        {
            if (handler == null) return;
            lock (_lock) { _handlers.Remove(handler); }
        }

        /// <summary>
        /// Latest raw input state. The returned snapshot owns a copy of the key
        /// set, so callers can hold it for a frame without observing later edits.
        /// </summary>
        public InputSnapshot GetSnapshot()
        {
            lock (_snapshotLock)
            {
                return new InputSnapshot
                {
                    MousePosition = _snapshot.MousePosition,
                    PointerNormalized = _snapshot.PointerNormalized,
                    PointerKind = _snapshot.PointerKind,
                    PointerPressure = _snapshot.PointerPressure,
                    PointerTilt = _snapshot.PointerTilt,
                    PenInverted = _snapshot.PenInverted,
                    LeftDown = _snapshot.LeftDown,
                    RightDown = _snapshot.RightDown,
                    MiddleDown = _snapshot.MiddleDown,
                    Wheel = _snapshot.Wheel,
                    PressedKeys = new HashSet<int>(_snapshot.PressedKeys),
                    WindowActive = _snapshot.WindowActive,
                    MouseLocked = _snapshot.MouseLocked,
                };
            }
        }

        /// <summary>Last pad device that produced a button or axis event, or -1.</summary>
        public int LastPadDevice
        {
            get { lock (_snapshotLock) return _lastPadDevice; }
        }

        /// <summary>
        /// Copy of every connected pad's current state. The copy keeps editors
        /// and tools from reading state while the host is writing it.
        /// </summary>
        public IReadOnlyList<PadInputState> GetPadStates()
        {
            lock (_snapshotLock)
            {
                var states = new List<PadInputState>(_pads.Count);
                foreach (var pad in _pads.Values)
                    states.Add(pad.Clone());
                return states;
            }
        }

        /// <summary>Copy of one pad's current state, or null when it has not reported yet.</summary>
        public PadInputState? GetPadState(int device)
        {
            lock (_snapshotLock)
                return _pads.TryGetValue(device, out var pad) ? pad.Clone() : null;
        }

        public void SendEvent(InputEvent evt)
        {
            if (evt == null) return;

            // One wheel direction for the whole session: invert before the
            // snapshot and the handlers see it, so Paper and the viewport
            // cannot disagree.
            if (InvertWheel && evt.Type == InputEventType.Axis
                && string.Equals(evt.Name, "ui_wheel", StringComparison.OrdinalIgnoreCase))
            {
                evt.Value = -evt.Value;
            }

            Record(evt);

            IInputHandler[] copy;
            lock (_lock) { copy = _handlers.ToArray(); }

            // Raw key edges are gameplay input. A UI handler may mark a key as
            // handled to keep it for a focused control, but games still need the
            // edge; otherwise any focused Paper element silently disables every
            // keybinding. Pointer, wheel and text events keep the normal
            // consume-and-stop behavior so clicks do not fall through the UI.
            bool broadcastRawKey =
                evt.Type is InputEventType.ButtonDown or InputEventType.ButtonUp
                && evt.Key.HasValue;

            foreach (var h in copy)
            {
                try { h.OnInputEvent(evt); } catch { }
                if (evt.Handled && !broadcastRawKey)
                    break;
            }
        }

        private void Record(InputEvent evt)
        {
            lock (_snapshotLock)
            {
                switch (evt.Type)
                {
                    case InputEventType.PointerMove:
                        _snapshot.MousePosition = evt.Pointer;
                        RecordPointer(evt);
                        break;

                    case InputEventType.ButtonDown:
                    case InputEventType.ButtonUp:
                        bool down = evt.Type == InputEventType.ButtonDown;

                        if (evt.Key is { } key)
                        {
                            int mapped = ToSnapshotKey(key);
                            if (down) _snapshot.PressedKeys.Add(mapped);
                            else _snapshot.PressedKeys.Remove(mapped);
                        }
                        else if (evt.PadButton is { } padButton)
                        {
                            var pad = GetOrCreatePad(evt.Device);
                            pad.SetButton(padButton, down);
                            _lastPadDevice = evt.Device;
                        }
                        else if (evt.Button != PointerButton.None)
                        {
                            _snapshot.MousePosition = evt.Pointer;
                            RecordPointer(evt);
                            switch (evt.Button)
                            {
                                case PointerButton.Left: _snapshot.LeftDown = down; break;
                                case PointerButton.Right: _snapshot.RightDown = down; break;
                                case PointerButton.Middle: _snapshot.MiddleDown = down; break;
                            }
                        }
                        break;

                    case InputEventType.Axis:
                        if (evt.PadAxis is { } padAxis)
                        {
                            var pad = GetOrCreatePad(evt.Device);
                            pad.SetAxis(padAxis, evt.Value);
                            _lastPadDevice = evt.Device;
                        }
                        else if (string.Equals(evt.Name, "ui_wheel", StringComparison.OrdinalIgnoreCase))
                        {
                            _snapshot.Wheel += (int)MathF.Round(evt.Value * 120f);
                        }
                        break;
                }
            }
        }

        /// <summary>Caller holds <see cref="_snapshotLock"/>.</summary>
        private void RecordPointer(InputEvent evt)
        {
            _snapshot.PointerNormalized = evt.PointerNormalized;
            _snapshot.PointerKind = evt.PointerKind;
            _snapshot.PointerPressure = Math.Clamp(evt.Pressure, 0f, 1f);
            _snapshot.PointerTilt = evt.Tilt;
            _snapshot.PenInverted = evt.PenInverted;
        }

        /// <summary>Caller holds <see cref="_snapshotLock"/>.</summary>
        private PadInputState GetOrCreatePad(int device)
        {
            if (!_pads.TryGetValue(device, out var pad))
                _pads[device] = pad = new PadInputState(device);
            return pad;
        }

        /// <summary>
        /// Map the engine's physical key enum onto the renderer-agnostic
        /// <see cref="InputKeys"/> codes. Unmapped keys get a stable high range
        /// so a tool can still react to them without colliding with ASCII.
        /// </summary>
        private static int ToSnapshotKey(InputKey key)
        {
            int raw = (int)key;
            if (raw >= (int)InputKey.A && raw <= (int)InputKey.Z)
                return 'A' + (raw - (int)InputKey.A);
            if (raw >= (int)InputKey.D0 && raw <= (int)InputKey.D9)
                return '0' + (raw - (int)InputKey.D0);

            return key switch
            {
                InputKey.Escape => InputKeys.Escape,
                InputKey.Enter => InputKeys.Enter,
                InputKey.Tab => InputKeys.Tab,
                InputKey.Space => InputKeys.Space,
                InputKey.Back => InputKeys.Backspace,
                InputKey.LeftShift or InputKey.RightShift => InputKeys.Shift,
                InputKey.LeftControl or InputKey.RightControl => InputKeys.Ctrl,
                InputKey.LeftAlt or InputKey.RightAlt => InputKeys.Alt,
                InputKey.Left => InputKeys.Left,
                InputKey.Right => InputKeys.Right,
                InputKey.Up => InputKeys.Up,
                InputKey.Down => InputKeys.Down,
                InputKey.Delete => InputKeys.Delete,
                InputKey.Insert => InputKeys.Insert,
                InputKey.Home => InputKeys.Home,
                InputKey.End => InputKeys.End,
                InputKey.PageUp => InputKeys.PageUp,
                InputKey.PageDown => InputKeys.PageDown,
                _ => 0x200000 + raw,
            };
        }
    }
}

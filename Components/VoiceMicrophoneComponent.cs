using System;
using V12.Core;
using V12.Core.Core.Interfaces;
using V12.Core.UI;

namespace V12.Components
{
    /// <summary>
    /// The local player's microphone. One per process; the voice system picks the
    /// first one it finds in the active worlds.
    /// <para>
    /// There is no echo cancellation. A headset solves it, and the gate keeps an idle
    /// microphone off the wire. Push-to-talk is one flag away: set
    /// <see cref="PushToTalk"/> and drive <see cref="Held"/> from an input action.
    /// </para>
    /// </summary>
    [ComponentEntry("AUDIO", "Voice Microphone", SingleInstance = true, SortOrder = 3, Icon = "microphone")]
    public class VoiceMicrophoneComponent : ComponentBase
    {
        private bool _enabled = true;
        private bool _pushToTalk;
        private bool _held = true;
        private bool _muted;
        private float _gain = 1f;
        private float _gateThresholdDb = -50f;

        public override string Name => "VoiceMicrophone";
        public override string Description => "Captures the local player's microphone for voice chat";

        /// <summary>Master switch. False releases the input device.</summary>
        public bool Enabled
        {
            get => _enabled;
            set { if (_enabled != value) { _enabled = value; MarkDirty(); } }
        }

        /// <summary>When true, audio only flows while <see cref="Held"/> is true.</summary>
        public bool PushToTalk
        {
            get => _pushToTalk;
            set { if (_pushToTalk != value) { _pushToTalk = value; MarkDirty(); } }
        }

        /// <summary>The talk key, or true for open microphone. Games drive this from input.</summary>
        public bool Held
        {
            get => _held;
            set { if (_held != value) { _held = value; MarkDirty(); } }
        }

        /// <summary>Temporary mute, independent of <see cref="Enabled"/>.</summary>
        public bool Muted
        {
            get => _muted;
            set { if (_muted != value) { _muted = value; MarkDirty(); } }
        }

        /// <summary>Input gain applied before encoding.</summary>
        public float Gain
        {
            get => _gain;
            set { if (Math.Abs(_gain - value) > 0.001f) { _gain = Math.Clamp(value, 0f, 4f); MarkDirty(); } }
        }

        /// <summary>Voice activity threshold in dBFS. Frames below it are not sent.</summary>
        public float GateThresholdDb
        {
            get => _gateThresholdDb;
            set { if (Math.Abs(_gateThresholdDb - value) > 0.1f) { _gateThresholdDb = Math.Clamp(value, -90f, 0f); MarkDirty(); } }
        }

        /// <summary>True when the microphone should actually transmit.</summary>
        public bool IsTransmitting => _enabled && !_muted && (!_pushToTalk || _held);

        public override void BuildInspector(IInspector inspector)
        {
            inspector.Section("Voice Microphone");
            inspector.Bool("Enabled", () => Enabled, v => Enabled = v);
            inspector.Bool("Muted", () => Muted, v => Muted = v);
            inspector.Bool("Push To Talk", () => PushToTalk, v => PushToTalk = v);
            inspector.Bool("Held", () => Held, v => Held = v);
            inspector.Float("Gain", () => Gain, v => Gain = v);
            inspector.Float("Gate Threshold (dB)", () => GateThresholdDb, v => GateThresholdDb = v);
        }

        public override string ToString() =>
            $"VoiceMicrophone(Enabled:{Enabled} Muted:{Muted} PTT:{PushToTalk} Held:{Held})";

        public override IWorldElement BuildUI() => new Element();
    }
}

using System;
using V12.Core;
using V12.Core.Core.Interfaces;
using V12.Core.UI;

namespace V12.Components
{
    /// <summary>
    /// A simple managed oscillator. Useful as a test source and as the smallest
    /// complete example of a user-authored managed audio source.
    /// </summary>
    [ComponentEntry("AUDIO", "Managed Oscillator", SingleInstance = false, SortOrder = 21, Icon = "waveform")]
    public sealed class ManagedOscillatorComponent : ManagedAudioSourceComponent
    {
        public enum OscillatorWaveform
        {
            Sine,
            Square,
            Saw,
            Triangle,
            Noise,
        }

        private OscillatorWaveform _waveform = OscillatorWaveform.Sine;
        private float _frequency = 220f;
        private float _amplitude = 0.25f;
        private double _phase;
        private uint _noise = 0x9E3779B9u;

        public ManagedOscillatorComponent()
        {
            Autoplay = true;
        }

        public override string Name => "Managed Oscillator";
        public override string Description => "Procedural oscillator rendered by the managed DSP graph";

        public OscillatorWaveform Waveform
        {
            get => _waveform;
            set { if (_waveform != value) { _waveform = value; MarkDirty(); } }
        }

        public float Frequency
        {
            get => _frequency;
            set { if (Math.Abs(_frequency - value) > 0.001f) { _frequency = Math.Clamp(value, 1f, 20000f); MarkDirty(); } }
        }

        public float Amplitude
        {
            get => _amplitude;
            set { if (Math.Abs(_amplitude - value) > 0.001f) { _amplitude = Math.Clamp(value, 0f, 1f); MarkDirty(); } }
        }

        protected override void OnConfigure(int sampleRate, int channels)
        {
            _phase = 0;
            _noise = 0x9E3779B9u;
        }

        protected override void OnReset()
        {
            _phase = 0;
            _noise = 0x9E3779B9u;
        }

        protected override void OnRender(Span<float> interleaved, int frames)
        {
            int channels = Math.Max(1, Channels);
            double step = Frequency / Math.Max(1, SampleRate);
            float amp = Amplitude;

            for (int frame = 0; frame < frames; frame++)
            {
                float sample = _waveform switch
                {
                    OscillatorWaveform.Sine => MathF.Sin((float)(_phase * Math.PI * 2.0)),
                    OscillatorWaveform.Square => _phase < 0.5 ? 1f : -1f,
                    OscillatorWaveform.Saw => (float)(_phase * 2.0 - 1.0),
                    OscillatorWaveform.Triangle => 1f - 4f * MathF.Abs((float)_phase - 0.5f),
                    OscillatorWaveform.Noise => NextNoise(),
                    _ => 0f,
                };

                int at = frame * channels;
                for (int c = 0; c < channels && at + c < interleaved.Length; c++)
                    interleaved[at + c] = sample * amp;

                _phase += step;
                if (_phase >= 1.0) _phase -= Math.Floor(_phase);
            }
        }

        private float NextNoise()
        {
            _noise ^= _noise << 13;
            _noise ^= _noise >> 17;
            _noise ^= _noise << 5;
            return ((_noise & 0xFFFFu) / 32767.5f) - 1f;
        }

        public override void BuildInspector(IInspector inspector)
        {
            base.BuildInspector(inspector);
            inspector.Separator();
            inspector.Enum<OscillatorWaveform>("Waveform", () => Waveform, value => Waveform = value);
            inspector.Float("Frequency", () => Frequency, value => Frequency = value);
            inspector.Float("Amplitude", () => Amplitude, value => Amplitude = value);
        }
    }
}

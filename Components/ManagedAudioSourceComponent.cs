using System;
using MongoDB.Bson.Serialization.Attributes;
using V12.Audio;
using V12.Core;
using V12.Core.Core.Interfaces;
using V12.Core.UI;

namespace V12.Components
{
    /// <summary>
    /// Authoring base for a managed (C# rendered) audio source. The managed audio
    /// graph renders it on its audio thread, then applies source gain/pan and routes
    /// it into the named native bus.
    ///
    /// User sources derive from this and override <see cref="OnRender"/>. Render runs
    /// on the audio thread: no allocations, locks, logging or scene access.
    /// </summary>
    [ComponentEntry("AUDIO", "Managed Audio Source", SingleInstance = false, SortOrder = 20, Icon = "waveform")]
    public abstract class ManagedAudioSourceComponent : ComponentBase, IManagedAudioSource
    {
        private string _bus = "Sfx";
        private float _gain = 1f;
        private float _pan;
        private bool _autoplay;
        private bool _started;
        private bool _isPlaying;
        private bool _paused;
        private int _sampleRate = 48000;
        private int _channels = 2;

        public override string Name => "Managed Audio Source";
        public override string Description => "C# rendered audio source for the managed DSP graph";

        /// <summary>Native bus name. Empty or Master routes straight to the master.</summary>
        public string Bus
        {
            get => _bus;
            set { if (_bus != value) { _bus = value ?? "Sfx"; MarkDirty(); } }
        }

        public float Gain
        {
            get => _gain;
            set { if (Math.Abs(_gain - value) > 0.001f) { _gain = Math.Clamp(value, 0f, 1f); MarkDirty(); } }
        }

        public float Pan
        {
            get => _pan;
            set { if (Math.Abs(_pan - value) > 0.001f) { _pan = Math.Clamp(value, -1f, 1f); MarkDirty(); } }
        }

        public bool Autoplay
        {
            get => _autoplay;
            set { if (_autoplay != value) { _autoplay = value; _started = false; MarkDirty(); } }
        }

        public int SampleRate => _sampleRate;
        public int Channels => _channels;

        public bool IsPlaying => _isPlaying && !_paused;

        /// <summary>Post-graph peak meters, written by the audio thread.</summary>
        [BsonIgnore]
        public float PeakLeft { get; internal set; }

        /// <summary>Post-graph peak meters, written by the audio thread.</summary>
        [BsonIgnore]
        public float PeakRight { get; internal set; }

        public void Play()
        {
            _isPlaying = true;
            _paused = false;
            Reset();
        }

        public void Pause()
        {
            if (_isPlaying)
                _paused = true;
        }

        public void Stop()
        {
            _isPlaying = false;
            _paused = false;
            Reset();
        }

        public void Configure(int sampleRate, int channels)
        {
            sampleRate = Math.Max(1000, sampleRate);
            channels = Math.Max(1, channels);
            if (_sampleRate == sampleRate && _channels == channels)
                return;

            _sampleRate = sampleRate;
            _channels = channels;
            OnConfigure(sampleRate, channels);
            Reset();
        }

        public void Render(Span<float> interleaved, int frames)
        {
            if (frames <= 0 || _channels <= 0) return;

            int samples = Math.Min(interleaved.Length, frames * _channels);
            if (!Active || !IsPlaying)
            {
                interleaved[..samples].Clear();
                return;
            }

            int expected = frames * _channels;
            if (samples < expected)
                expected = samples;

            OnRender(interleaved[..expected], frames);
        }

        public void Reset()
        {
            OnReset();
        }

        protected virtual void OnConfigure(int sampleRate, int channels) { }

        /// <summary>Renders interleaved PCM in place on the audio thread.</summary>
        protected abstract void OnRender(Span<float> interleaved, int frames);

        protected virtual void OnReset() { }

        public override void Update(float deltaTime)
        {
            if (_autoplay && !_started)
            {
                _started = true;
                Play();
            }
        }

        public override void BuildInspector(IInspector inspector)
        {
            inspector.Section("Managed Audio Source");
            inspector.HelpBox("Rendered by the C# managed audio graph. Derive from ManagedAudioSourceComponent to provide OnRender.");
            inspector.String("Bus", () => Bus, value => Bus = value);
            inspector.Float("Gain", () => Gain, value => Gain = value);
            inspector.Float("Pan", () => Pan, value => Pan = value);
            inspector.Bool("Autoplay", () => Autoplay, value => Autoplay = value);
            inspector.ReadOnly("State", IsPlaying ? "Playing" : "Stopped");
            inspector.Button("Play", Play);
            inspector.Button("Pause", Pause);
            inspector.Button("Stop", Stop);
        }
    }
}

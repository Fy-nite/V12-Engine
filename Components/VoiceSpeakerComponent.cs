using System;
using System.Numerics;
using V12.Core;
using V12.Core.Audio;
using V12.Core.Core.Interfaces;
using V12.Core.Networking;
using V12.Core.UI;

namespace V12.Components
{
    /// <summary>
    /// A remote player's mouth in the scene. It creates one voice channel and plays
    /// whatever that player transmits, positioned like an audio source.
    /// <para>
    /// Unity's model, split in two: <c>AudioListenerComponent</c> is the ear,
    /// this is a speaker that is fed by the network instead of a clip. Gameplay
    /// spawns one per player and sets <see cref="PlayerId"/>; the id replicates so
    /// every peer knows whose voice belongs to this element.
    /// </para>
    /// </summary>
    [ComponentEntry("AUDIO", "Voice Speaker", SingleInstance = false, SortOrder = 2, Icon = "account-voice")]
    public class VoiceSpeakerComponent : ComponentBase
    {
        private long _playerId;
        private float _volume = 1f;
        private bool _muted;
        private float _minDistance = 1.5f;
        private float _maxDistance = 30f;
        private float _spatialBlend = 1f;
        private AudioAttenuationModel _attenuation = AudioAttenuationModel.InverseDistance;

        public override string Name => "VoiceSpeaker";
        public override string Description => "Plays one remote player's voice at this position";

        /// <summary>
        /// Server-assigned player id this speaker carries. 0 is unbound and the
        /// speaker stays silent until gameplay binds it.
        /// </summary>
        [Sync]
        public long PlayerId
        {
            get => _playerId;
            set { if (_playerId != value) { _playerId = value; MarkDirty(); } }
        }

        public float Volume
        {
            get => _volume;
            set { if (Math.Abs(_volume - value) > 0.001f) { _volume = Math.Clamp(value, 0f, 1f); MarkDirty(); } }
        }

        public bool Muted
        {
            get => _muted;
            set { if (_muted != value) { _muted = value; MarkDirty(); } }
        }

        public float MinDistance
        {
            get => _minDistance;
            set { if (Math.Abs(_minDistance - value) > 0.001f) { _minDistance = MathF.Max(0f, value); MarkDirty(); } }
        }

        public float MaxDistance
        {
            get => _maxDistance;
            set { if (Math.Abs(_maxDistance - value) > 0.001f) { _maxDistance = MathF.Max(_minDistance, value); MarkDirty(); } }
        }

        public float SpatialBlend
        {
            get => _spatialBlend;
            set { if (Math.Abs(_spatialBlend - value) > 0.001f) { _spatialBlend = Math.Clamp(value, 0f, 1f); MarkDirty(); } }
        }

        public AudioAttenuationModel Attenuation
        {
            get => _attenuation;
            set { if (_attenuation != value) { _attenuation = value; MarkDirty(); } }
        }

        /// <summary>World position of the element carrying this speaker.</summary>
        public Vector3 Position
        {
            get
            {
                if (Owner == null) return Vector3.Zero;
                var m = Owner.WorldTransform;
                return new Vector3(m.M41, m.M42, m.M43);
            }
        }

        /// <summary>
        /// True while voice packets are arriving for this player. Presentation only:
        /// it is written by <see cref="Core.Audio.VoiceSystem"/> on the game thread and
        /// never replicated, so a UI or a talking indicator can read it.
        /// </summary>
        [System.Text.Json.Serialization.JsonIgnore]
        [MongoDB.Bson.Serialization.Attributes.BsonIgnore]
        public bool IsSpeaking { get; internal set; }

        public override void BuildInspector(IInspector inspector)
        {
            inspector.Section("Voice Speaker");
            inspector.String("Player Id", () => PlayerId.ToString(),
                v => { if (long.TryParse(v, out long id)) PlayerId = id; });
            inspector.Float("Volume", () => Volume, v => Volume = v);
            inspector.Bool("Muted", () => Muted, v => Muted = v);
            inspector.Float("Min Distance", () => MinDistance, v => MinDistance = v);
            inspector.Float("Max Distance", () => MaxDistance, v => MaxDistance = v);
            inspector.Float("Spatial Blend", () => SpatialBlend, v => SpatialBlend = v);
            inspector.Enum<AudioAttenuationModel>("Attenuation", () => Attenuation, v => Attenuation = v);
        }

        public override string ToString() =>
            $"VoiceSpeaker(Player:{PlayerId} Vol:{Volume:F2} Muted:{Muted})";

        public override IWorldElement BuildUI() => new Element();
    }
}

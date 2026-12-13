using System;
using System.Collections.Generic;
using V12.Audio;
using V12.Core;
using V12.Core.Core.Interfaces;
using V12.Core.UI;

namespace V12.Components
{
    /// <summary>
    /// One managed C# effect definition. It lives on a child element of a
    /// <see cref="ManagedAudioEffectChainComponent"/>; the graph instantiates the
    /// actual effect from <see cref="EffectId"/> when it builds the runtime chain.
    /// </summary>
    [ComponentEntry("AUDIO", "Managed Audio Effect", SingleInstance = true, SortOrder = 22, Icon = "waveform")]
    public sealed class ManagedAudioEffectComponent : ComponentBase
    {
        private string _effectId = "reverb";
        private bool _enabled = true;
        private float _mix = 1f;
        private List<string> _parameterNames = new();
        private List<float> _parameterValues = new();

        public ManagedAudioEffectComponent()
        {
            ApplyDefaults();
        }

        public override string Name => "Managed Effect";
        public override string Description => "C# audio effect definition used by a managed effect chain";

        public string EffectId
        {
            get => _effectId;
            set
            {
                value ??= string.Empty;
                if (_effectId == value) return;
                _effectId = value;
                ApplyDefaults();
                MarkDirty();
            }
        }

        public bool Enabled
        {
            get => _enabled;
            set { if (_enabled != value) { _enabled = value; MarkDirty(); } }
        }

        public float Mix
        {
            get => _mix;
            set { if (Math.Abs(_mix - value) > 0.001f) { _mix = Math.Clamp(value, 0f, 1f); MarkDirty(); } }
        }

        public List<string> ParameterNames
        {
            get => _parameterNames;
            set { _parameterNames = value ?? new List<string>(); MarkDirty(); }
        }

        public List<float> ParameterValues
        {
            get => _parameterValues;
            set { _parameterValues = value ?? new List<float>(); MarkDirty(); }
        }

        public string DisplayName => ManagedAudioEffectRegistry.GetDisplayName(_effectId);

        public float ParameterValue(int index)
            => index >= 0 && index < _parameterValues.Count ? _parameterValues[index] : 0f;

        public string ParameterName(int index)
            => index >= 0 && index < _parameterNames.Count ? _parameterNames[index] : string.Empty;

        public int ParameterCount => Math.Min(_parameterNames.Count, _parameterValues.Count);

        public void ApplyDefaults()
        {
            var schema = ManagedAudioEffectRegistry.GetParameters(_effectId);
            _parameterNames = new List<string>(schema.Count);
            _parameterValues = new List<float>(schema.Count);
            foreach (var parameter in schema)
            {
                _parameterNames.Add(parameter.Name);
                _parameterValues.Add(parameter.Default);
            }
        }

        public override void BuildInspector(IInspector inspector)
        {
            inspector.Section("Managed Audio Effect");
            inspector.String("Effect Id", () => EffectId, value => EffectId = value);
            inspector.ReadOnly("Type", DisplayName);
            inspector.Bool("Enabled", () => Enabled, value => Enabled = value);
            inspector.Float("Mix", () => Mix, value => Mix = value);
            inspector.Separator();
            inspector.HelpBox("Effect ids are registered by the engine and by project scripts. Annotate a script effect with [ManagedAudioEffect(\"id\")] or call ManagedAudioEffectRegistry.Register. Parameter names/values are applied when the runtime chain is built.");
            inspector.ReadOnly("Registered", string.Join(", ", ManagedAudioEffectRegistry.Ids));
            inspector.List<string>("Parameter Names", () => ParameterNames, value => ParameterNames = value);
            inspector.List<float>("Parameter Values", () => ParameterValues, value => ParameterValues = value);
            inspector.Button("Discover script effects", () =>
            {
                ManagedAudioEffectRegistry.DiscoverLoadedAssemblies();
                MarkDirty();
                GameRoot.Instance?.MarkRenderDirty();
            });
            inspector.Button("Reset to defaults", ApplyDefaults);
        }
    }
}

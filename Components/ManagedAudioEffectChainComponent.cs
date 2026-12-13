using System;
using System.Collections.Generic;
using V12.Core;
using V12.Core.Core.Interfaces;
using V12.Core.UI;

namespace V12.Components
{
    public enum ManagedAudioChainTarget
    {
        Source,
        Bus,
    }

    /// <summary>
    /// Composite managed effect chain. Put it on the source element (Target=Source)
    /// or on any element with an explicit bus name (Target=Bus). Child elements that
    /// carry a <see cref="ManagedAudioEffectComponent"/> become chain nodes in
    /// hierarchy order; child elements with another chain nest recursively.
    ///
    /// The runtime creates fresh effect instances per host. Use a Bus chain when the
    /// same effect instance should be shared by every source on that bus.
    /// </summary>
    [ComponentEntry("AUDIO", "Managed Effect Chain", SingleInstance = true, SortOrder = 23, Icon = "list")]
    public sealed class ManagedAudioEffectChainComponent : ComponentBase
    {
        private ManagedAudioChainTarget _target = ManagedAudioChainTarget.Source;
        private string _busName = string.Empty;
        private bool _enabled = true;

        public override string Name => "Managed Effect Chain";
        public override string Description => "Composed C# effect chain for a managed source or bus";

        public ManagedAudioChainTarget Target
        {
            get => _target;
            set { if (_target != value) { _target = value; MarkDirty(); } }
        }

        public string BusName
        {
            get => _busName;
            set { if (_busName != value) { _busName = value ?? string.Empty; MarkDirty(); } }
        }

        public bool Enabled
        {
            get => _enabled;
            set { if (_enabled != value) { _enabled = value; MarkDirty(); } }
        }

        /// <summary>Enumerates the chain's leaf effects in hierarchy order.</summary>
        public static List<ManagedAudioEffectComponent> EnumerateEffects(IWorldElement chainElement)
        {
            var effects = new List<ManagedAudioEffectComponent>();
            CollectEffects(chainElement, effects, new HashSet<long>());
            return effects;
        }

        private static void CollectEffects(
            IWorldElement parent,
            List<ManagedAudioEffectComponent> effects,
            HashSet<long> visited)
        {
            if (parent == null || !visited.Add(parent.Id))
                return;

            foreach (var child in parent.Children)
            {
                if (child.GetComponent<ManagedAudioEffectComponent>() is { } effect)
                    effects.Add(effect);

                if (child.GetComponent<ManagedAudioEffectChainComponent>() is { Enabled: true })
                    CollectEffects(child, effects, visited);
            }
        }

        /// <summary>
        /// Finds the chain for a managed source: the source element's own chain, or
        /// the first direct child chain targeting a source.
        /// </summary>
        public static ManagedAudioEffectChainComponent? FindForSource(IWorldElement sourceOwner)
        {
            if (sourceOwner == null) return null;

            if (sourceOwner.GetComponent<ManagedAudioEffectChainComponent>() is { Target: ManagedAudioChainTarget.Source } own)
                return own;

            foreach (var child in sourceOwner.Children)
            {
                if (child.GetComponent<ManagedAudioEffectChainComponent>() is { Target: ManagedAudioChainTarget.Source } chain)
                    return chain;
            }

            return null;
        }

        /// <summary>Finds the first bus chain for a named bus.</summary>
        public static ManagedAudioEffectChainComponent? FindForBus(
            IEnumerable<IWorldElement> roots,
            string busName)
        {
            if (string.IsNullOrWhiteSpace(busName))
                return null;

            foreach (var root in roots)
            {
                var found = FindForBusIn(root, busName.Trim());
                if (found != null) return found;
            }

            return null;
        }

        private static ManagedAudioEffectChainComponent? FindForBusIn(IWorldElement element, string busName)
        {
            if (element.GetComponent<ManagedAudioEffectChainComponent>() is
                { Target: ManagedAudioChainTarget.Bus } chain
                && string.Equals(chain.BusName?.Trim(), busName, StringComparison.OrdinalIgnoreCase))
            {
                return chain;
            }

            foreach (var child in element.Children)
            {
                var found = FindForBusIn(child, busName);
                if (found != null) return found;
            }

            return null;
        }

        public override void BuildInspector(IInspector inspector)
        {
            inspector.Section("Managed Effect Chain");
            inspector.Enum<ManagedAudioChainTarget>("Target", () => Target, value => Target = value);
            if (Target == ManagedAudioChainTarget.Bus)
                inspector.String("Bus", () => BusName, value => BusName = value);
            inspector.Bool("Enabled", () => Enabled, value => Enabled = value);
            inspector.HelpBox("Add child elements with Managed Audio Effect components to build the chain. Nest another chain element to reuse a group of effects. Per-source chains instantiate per source; a bus chain is a shared instance. Bus chains process managed sources on that bus; native AudioSourceComponent file playback keeps its native effects.");
            inspector.ReadOnly("Nodes", EnumerateEffects(Owner!).Count);
        }
    }
}

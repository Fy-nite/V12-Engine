using V12.Core.Core.Interfaces;

namespace V12.Components
{
    /// <summary>Marks an element subtree as authored content that belongs to
    /// this peer only (the local player rig is the archetype). Unlike
    /// <see cref="NonPersistentComponent"/>, a local-only subtree IS written
    /// to WorldML, so it can be authored in the scene file and survive an
    /// editor save; but it is never network-synced, never replicated, and
    /// never included in a runtime world-state save. Use it for content that
    /// must exist in the file on every peer but must not travel over the wire
    /// or into a shared save.</summary>
    public class LocalOnlyComponent : ComponentBase
    {
        public LocalOnlyComponent() { }

        /// <summary>True when <paramref name="el"/> carries the marker itself
        /// or sits under a marked ancestor.</summary>
        public static bool IsLocalOnly(IWorldElement? el)
        {
            for (var cur = el; cur != null; cur = cur.Parent)
            {
                if (cur.GetComponent<LocalOnlyComponent>() != null)
                    return true;
            }
            return false;
        }

        /// <summary>True when <paramref name="el"/> is excluded from network
        /// sync and runtime world-state saves: either editor-transient
        /// (<see cref="NonPersistentComponent"/>) or local-only. WorldML
        /// saving deliberately does not use this predicate: local-only
        /// subtrees are saved, transient ones are not.</summary>
        public static bool IsExcludedFromSync(IWorldElement? el)
            => NonPersistentComponent.IsTransient(el) || IsLocalOnly(el);

        public override IWorldElement BuildUI() => throw new System.NotImplementedException();
    }
}

using System;
using V12.Core.Core.Interfaces;

namespace V12.Core
{
    /// <summary>
    /// One row of <see cref="WorldManager.ListWorlds"/>: what the local simulation
    /// knows about an open world session. Computed on demand from live state, so
    /// renames, focus changes and mask edits show up on the next listing.
    /// </summary>
    /// <param name="Uri">Canonical id-form URI (<c>world://{id}</c>); stable across renames.</param>
    /// <param name="NameUri">Name-form URI (<c>world://{name}</c>); follows renames.</param>
    public sealed record WorldInfo(
        WorldUri Uri,
        WorldUri NameUri,
        Guid WorldId,
        string Name,
        WorldAuthority Authority,
        WorldSourceKind Source,
        bool Visible,
        bool Simulated,
        bool Subscribed,
        bool Hydrated,
        bool IsFocused,
        bool IsPinned,
        bool IsPersistent,
        uint PhysicsMask,
        bool SyncEnabled,
        bool HasLink,
        int ElementCount,
        HiddenWorldPolicy EffectivePolicy);

    /// <summary>
    /// Result of resolving a <see cref="WorldUri"/> with the local simulation.
    /// A pure read: resolving never indexes, moves, reparents or tracks anything.
    /// </summary>
    /// <param name="Uri">The URI that was resolved.</param>
    /// <param name="World">The owning world, or null when the world key did not resolve.</param>
    /// <param name="Element">The element addressed by an element segment, or null.</param>
    public sealed record WorldResolution(WorldUri Uri, World? World, IWorldElement? Element);
}

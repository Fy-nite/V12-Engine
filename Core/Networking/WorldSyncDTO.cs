using System;
using System.Collections.Generic;
using System.Numerics;

namespace V12.Core.Networking
{
    /// <summary>
    /// Wire-safe DTO for a full world snapshot. Uses only primitive/concrete types
    /// so BSON can serialize it without needing polymorphic class maps.
    /// </summary>
    public class WorldSyncDTO
    {
        /// <summary>Stable world id. Empty on payloads from older peers.</summary>
        public Guid WorldId { get; set; }
        public string? WorldName { get; set; }
        /// <summary>Double-precision floating-origin bubble of the host snapshot.</summary>
        public double OriginX { get; set; }
        public double OriginY { get; set; }
        public double OriginZ { get; set; }
        public int OriginRebaseCount { get; set; }
        public List<ElementSyncDTO> Elements { get; set; } = new();
    }

    /// <summary>
    /// Floating-origin recentre delta. Kept for protocol compatibility; a world
    /// whose peers keep independent bubbles does not broadcast reach peer
    /// rebases, because element poses travel as double-precision global
    /// positions and are converted into each receiver's own bubble.
    /// </summary>
    public class WorldOriginShiftDTO
    {
        public float X { get; set; }
        public float Y { get; set; }
        public float Z { get; set; }
    }

    public class ElementSyncDTO
    {
        public long Id { get; set; }
        /// <summary>Pinned authored id. Required so <c>@uid</c> reference
        /// selectors resolve on peers that receive a BSON world snapshot.</summary>
        public Guid Uid { get; set; }
        public string? Name { get; set; }
        public string? Description { get; set; }
        /// <summary>Element transform. Carried explicitly because Element.LocalTransform is a
        /// plain property (not a component), so BSON component serialization alone would drop it,
        /// collapsing every synced element to the world origin on the receiving side.</summary>
        public Vector3 Position { get; set; }
        public Quaternion Rotation { get; set; }
        public Vector3 Scale { get; set; }
        /// <summary>Serialized component payloads. Each entry stores the component's
        /// assembly-qualified type name and its BSON-serialized data so the receiver
        /// can fully reconstruct the component.</summary>
        public List<ComponentSyncDTO> Components { get; set; } = new();
        /// <summary>Child elements (recursive, for full tree serialization).</summary>
        public List<ElementSyncDTO> Children { get; set; } = new();
    }

    /// <summary>Carries a single serialized component for wire transport.</summary>
    public class ComponentSyncDTO
    {
        /// <summary>Assembly-qualified type name used to reconstruct the component on the receiver.</summary>
        public string TypeName { get; set; } = "";
        /// <summary>BSON-serialized bytes of the concrete component instance.</summary>
        public byte[] Data { get; set; } = System.Array.Empty<byte>();
    }

    /// <summary>
    /// Wire-safe DTO for an incremental element lifecycle batch: elements that were
    /// created (spawned) or removed (despawned) since the last delta. Host-authoritative:
    /// only the host broadcasts these, and the ids carried are the host's sequential
    /// element ids, so every peer gives the same element the same id.
    /// </summary>
    public class WorldDeltaDTO
    {
        public List<ElementCreateDTO> Creates { get; set; } = new();
        public List<long> Deletes { get; set; } = new();
        public DateTime Timestamp { get; set; }
    }

    /// <summary>
    /// Wire-safe DTO for an incremental element state update: transform, name,
    /// description and parent, without component payloads or children. Components
    /// flow through <see cref="ComponentBatchDTO"/> and lifecycle through
    /// <see cref="WorldDeltaDTO"/>, so a dirty element only needs its own state here.
    /// </summary>
    public class ElementUpdateDTO
    {
        public long Id { get; set; }
        /// <summary>World that owns the element. Empty on older payloads.</summary>
        public Guid WorldId { get; set; }
        /// <summary>Pinned authored id. Empty when the element never pinned one.</summary>
        public Guid Uid { get; set; }
        /// <summary>Id of the parent element. 0 means a world root.</summary>
        public long ParentId { get; set; }
        public string? Name { get; set; }
        public string? Description { get; set; }
        public Vector3 Position { get; set; }
        public Quaternion Rotation { get; set; }
        public Vector3 Scale { get; set; }
        /// <summary>
        /// True when <see cref="GlobalX"/>/<see cref="GlobalY"/>/<see cref="GlobalZ"/>
        /// carry the sender's double-precision global position. Peers with
        /// independent floating-origin bubbles convert from that global position
        /// into their own frame; older or manually built DTOs leave this false
        /// and fall back to the parent-local <see cref="Position"/>.
        /// </summary>
        public bool HasGlobalPosition { get; set; }
        public double GlobalX { get; set; }
        public double GlobalY { get; set; }
        public double GlobalZ { get; set; }
        public DateTime Timestamp { get; set; }
    }

    /// <summary>Batch of element state updates for a single <see cref="MessageType.WorldElementUpdate"/>.</summary>
    public class ElementUpdateBatchDTO
    {
        public List<ElementUpdateDTO> Elements { get; set; } = new();
        public DateTime Timestamp { get; set; }
    }

    /// <summary>
    /// Wire-safe DTO for component removals: components removed from existing
    /// elements since the last batch. Host-authoritative, like WorldDelta.
    /// </summary>
    public class ComponentRemovalDTO
    {
        public long ElementId { get; set; }
        /// <summary>World that owns the element. Empty on older payloads.</summary>
        public Guid WorldId { get; set; }
        public List<long> ComponentIds { get; set; } = new();
        public DateTime Timestamp { get; set; }
    }

    /// <summary>A single element create inside a <see cref="WorldDeltaDTO"/>.</summary>
    public class ElementCreateDTO
    {
        /// <summary>Id of the parent element the new element was attached to. 0 means a world root.</summary>
        public long ParentId { get; set; }
        /// <summary>Stable id of the world the element was added to (root creates only).</summary>
        public Guid WorldId { get; set; }
        /// <summary>Name of the sender's world the element was added to (root creates only).</summary>
        public string? WorldName { get; set; }
        /// <summary>
        /// Double-precision global position of the created root element in the
        /// sender's frame. A receiver with a different bubble origin converts it
        /// into its own parent-local pose; false falls back to the legacy
        /// sender-local <see cref="ElementSyncDTO.Position"/>.
        /// </summary>
        public bool HasGlobalPosition { get; set; }
        public double GlobalX { get; set; }
        public double GlobalY { get; set; }
        public double GlobalZ { get; set; }
        /// <summary>Full element subtree (id, transform, components, children).</summary>
        public ElementSyncDTO? Element { get; set; }
    }
}

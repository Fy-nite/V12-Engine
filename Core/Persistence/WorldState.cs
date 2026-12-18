using System;
using System.Collections.Generic;
using System.Numerics;
using MongoDB.Bson;

namespace V12.Core.Persistence;

/// <summary>
/// A reconstructable snapshot of one world. Element identity is the
/// <see cref="ElementState.Uid"/>; numeric element ids are only a legacy remap
/// hint for components that still store them.
/// </summary>
public sealed class WorldState
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;
    public string? EngineVersion { get; set; }

    public Guid WorldId { get; set; }
    public string WorldName { get; set; } = "";
    public double OriginX { get; set; }
    public double OriginY { get; set; }
    public double OriginZ { get; set; }
    public Vector3 SpawnPosition { get; set; }
    public bool TickingEnabled { get; set; } = true;

    /// <summary>Snapshot metadata. Restored only when <see cref="WorldLoadOptions.RestoreSimulationMetadata"/> is set.</summary>
    public long Tick { get; set; }
    public double SimulationTime { get; set; }
    public long RandomState { get; set; }

    public List<ElementState> Elements { get; set; } = new();
}

public sealed class ElementState
{
    public Guid Uid { get; set; }
    public Guid ParentUid { get; set; }
    public int Depth { get; set; }

    /// <summary>Old process id. Never used as identity; only remaps components that still store long element ids.</summary>
    public long LegacyId { get; set; }

    public string? Name { get; set; }
    public string? Description { get; set; }
    public bool Active { get; set; } = true;

    public Vector3 Position { get; set; }
    public Quaternion Rotation { get; set; } = Quaternion.Identity;
    public Vector3 Scale { get; set; } = Vector3.One;

    public List<ComponentState> Components { get; set; } = new();
}

public sealed class ComponentState
{
    /// <summary>Assembly-qualified-ish name used by <c>AncientCompressor</c>.</summary>
    public string TypeName { get; set; } = "";

    /// <summary>BSON payload of the component's public state.</summary>
    public byte[] Data { get; set; } = Array.Empty<byte>();

    /// <summary>Optional extra state from <see cref="IComponentSaveState"/>.</summary>
    public byte[]? ExtraState { get; set; }

    public bool Active { get; set; } = true;
    public bool IsPersistent { get; set; } = true;
    public Guid Uid { get; set; }
    public string? Name { get; set; }
}

/// <summary>
/// Optional component hook for state that is not part of the BSON component
/// payload, or is marked <c>[BsonIgnore]</c> at runtime (physics velocity, for
/// example).
/// </summary>
public interface IComponentSaveState
{
    void SaveState(BsonDocument state);
    void LoadState(BsonDocument state);
}

/// <summary>
/// Optional component hook for authored references that still use numeric
/// element ids. New components should use <c>ElementRef</c>/UID selectors instead.
/// </summary>
public interface IRemapElementIds
{
    void RemapElementIds(IReadOnlyDictionary<long, long> map);
}

/// <summary>
/// Optional component hook for references that name a world explicitly.
/// </summary>
public interface IRemapWorldIds
{
    void RemapWorldIds(Guid oldWorldId, Guid newWorldId);
}

public enum WorldStateSeverity
{
    Info,
    Warning,
    Error,
}

public sealed record WorldStateDiagnostic(
    string Code,
    WorldStateSeverity Severity,
    string Message,
    string? Detail = null);

public sealed class WorldSaveOptions
{
    /// <summary>Assign stable UIDs to elements that have none. On by default.</summary>
    public bool PinUids { get; set; } = true;

    /// <summary>Also assign UIDs to components that have none. Off by default.</summary>
    public bool PinComponentUids { get; set; }

    /// <summary>Include components marked <c>IsPersistent=false</c>. Off by default.</summary>
    public bool IncludeRuntimeOnlyComponents { get; set; }

    /// <summary>Throw on a component that cannot be serialized instead of warning and skipping it.</summary>
    public bool Strict { get; set; }

    public int MaxElements { get; set; } = 250_000;
    public int MaxDepth { get; set; } = 512;
    public int BrotliQuality { get; set; } = 6;
}

public sealed class WorldLoadOptions
{
    /// <summary>Keep the saved world id when it is free; otherwise generate a new one.</summary>
    public bool KeepWorldIdIfFree { get; set; } = true;

    /// <summary>Preserve local-only (<c>NonPersistentComponent</c> / <c>LocalOnlyComponent</c>) root subtrees when replacing a live world.</summary>
    public bool PreserveLocalOnly { get; set; } = true;

    /// <summary>Focus the restored world. Ignored when restoring into an existing world.</summary>
    public bool Focus { get; set; } = true;

    /// <summary>Restore components marked <c>IsPersistent=false</c> when the save contains them.</summary>
    public bool IncludeRuntimeOnlyComponents { get; set; }

    /// <summary>Throw on an unknown component type or a failed attach instead of warning and skipping it.</summary>
    public bool Strict { get; set; }

    /// <summary>Restore tick/random metadata. Off by default; a normal save/load starts the clock fresh.</summary>
    public bool RestoreSimulationMetadata { get; set; }

    /// <summary>Optional existing world to replace. When null, the saved world id selects the target.</summary>
    public World? TargetWorld { get; set; }

    public int MaxElements { get; set; } = 250_000;
    public int MaxDepth { get; set; } = 512;
    public long MaxBytes { get; set; } = 512L * 1024 * 1024;
}

public sealed class WorldSaveResult
{
    public string Path { get; init; } = "";
    public WorldState State { get; init; } = new();
    public int ElementCount { get; init; }
    public int ComponentCount { get; init; }
    public int SkippedComponents { get; init; }
    public long Bytes { get; init; }
    public long UncompressedBytes { get; init; }
    public IReadOnlyList<WorldStateDiagnostic> Diagnostics { get; init; } = Array.Empty<WorldStateDiagnostic>();
}

public sealed class WorldStateLoadResult
{
    public World World { get; init; } = null!;
    public WorldSession? Session { get; init; }
    public bool ReplacedExisting { get; init; }
    public int ElementCount { get; init; }
    public int ComponentCount { get; init; }
    public int SkippedComponents { get; init; }
    public IReadOnlyList<WorldStateDiagnostic> Diagnostics { get; init; } = Array.Empty<WorldStateDiagnostic>();
}

using System;
using System.Collections.Generic;
using System.IO;
using MongoDB.Bson;
using V12.Core.Persistence;

namespace V12.Core;

public partial class GameRoot
{
    /// <summary>
    /// Capture one world as a reconstructable state. The selected world is used
    /// when <paramref name="world"/> is null.
    /// </summary>
    public WorldState CaptureWorldState(World? world = null, WorldSaveOptions? options = null)
    {
        var target = world ?? SelectedWorld
            ?? throw new InvalidOperationException("No selected world to capture.");
        return WorldStateSerializer.Capture(target, options);
    }

    /// <summary>
    /// Save one world to a versioned, Brotli-compressed BSON file.
    /// </summary>
    public WorldSaveResult SaveWorld(
        string path,
        World? world = null,
        WorldSaveOptions? options = null)
    {
        var target = world ?? SelectedWorld
            ?? throw new InvalidOperationException("No selected world to save.");

        options ??= new WorldSaveOptions();
        var state = WorldStateSerializer.CaptureWithDiagnostics(target, options, out var diagnostics);
        byte[] bytes = WorldStateSerializer.WriteFile(path, state, options.BrotliQuality);

        return new WorldSaveResult
        {
            Path = Path.GetFullPath(path),
            State = state,
            ElementCount = state.Elements.Count,
            ComponentCount = CountComponents(state),
            SkippedComponents = CountSkipped(diagnostics),
            Bytes = bytes.LongLength,
            UncompressedBytes = state.ToBson().LongLength,
            Diagnostics = diagnostics,
        };
    }

    /// <summary>
    /// Load a saved world. If its world id is already loaded, the existing world
    /// is replaced in place and local-only subtrees survive.
    /// </summary>
    public WorldStateLoadResult LoadWorld(string path, WorldLoadOptions? options = null)
    {
        options ??= new WorldLoadOptions();
        var state = WorldStateSerializer.ReadFile(path, options.MaxBytes);
        var result = WorldStateSerializer.Restore(state, options);
        return result;
    }

    /// <summary>
    /// Restore an in-memory state. This is the snapshot/rollback path.
    /// </summary>
    public WorldStateLoadResult RestoreWorldState(
        WorldState state,
        World? target = null,
        WorldLoadOptions? options = null)
    {
        options ??= new WorldLoadOptions();
        if (target is not null)
            options.TargetWorld = target;

        return WorldStateSerializer.Restore(state, options);
    }

    /// <summary>
    /// Restore the deterministic clock/random checkpoint stored in a save.
    /// </summary>
    public void RestoreSimulationState(long randomState, long tick, double simulationTime)
    {
        Random.RestoreState(unchecked((ulong)randomState));
        Simulation.Restore(tick, simulationTime);
    }

    private static int CountComponents(WorldState state)
    {
        int count = 0;
        foreach (var element in state.Elements)
            count += element.Components.Count;
        return count;
    }

    private static int CountSkipped(IReadOnlyList<WorldStateDiagnostic> diagnostics)
    {
        int count = 0;
        foreach (var diagnostic in diagnostics)
        {
            if (diagnostic.Code == "V12SAVE104")
                count++;
        }
        return count;
    }
}

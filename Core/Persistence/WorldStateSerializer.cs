using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using V12.Components;
using V12.Core.Core.Interfaces;
using V12.Core.Networking;

namespace V12.Core.Persistence;

/// <summary>
/// Captures and restores <see cref="WorldState"/>, and encodes it as a versioned,
/// Brotli-compressed BSON file. Element identity is the UID; numeric ids are
/// regenerated on restore unless a component opts into the legacy remap hook.
/// </summary>
public static class WorldStateSerializer
{
    private static readonly byte[] Magic = { (byte)'V', (byte)'1', (byte)'2', (byte)'S' };
    private const ushort CurrentFileVersion = 1;
    private const byte CodecRaw = 0;
    private const byte CodecBrotli = 1;
    private const int HeaderSize = 4 + 2 + 1 + 4 + 4;

    public static WorldState Capture(World world, WorldSaveOptions? options = null)
    {
        var result = CaptureWithDiagnostics(world, options, out _);
        return result;
    }

    public static WorldState CaptureWithDiagnostics(
        World world,
        WorldSaveOptions? options,
        out List<WorldStateDiagnostic> diagnostics)
    {
        ArgumentNullException.ThrowIfNull(world);
        BsonConfig.Initialize();

        options ??= new WorldSaveOptions();
        diagnostics = new List<WorldStateDiagnostic>();

        var state = new WorldState
        {
            SchemaVersion = WorldState.CurrentSchemaVersion,
            EngineVersion = typeof(WorldState).Assembly.GetName().Version?.ToString(),
            WorldId = world.Id,
            WorldName = world.WorldName,
            OriginX = world.Origin.X,
            OriginY = world.Origin.Y,
            OriginZ = world.Origin.Z,
            SpawnPosition = world.SpawnPosition,
            TickingEnabled = world.TickingEnabled,
            Tick = GameRoot.Instance?.SimulationTick ?? 0,
            SimulationTime = GameRoot.Instance?.SimulationTime ?? 0,
            RandomState = unchecked((long)(GameRoot.Instance?.Random.State ?? 0UL)),
        };

        var uids = new HashSet<Guid>();
        var stack = new Stack<(IWorldElement Element, Guid ParentUid, int Depth)>();

        foreach (var root in world.Root.ToArray())
            stack.Push((root, Guid.Empty, 0));

        while (stack.Count > 0)
        {
            var (element, parentUid, depth) = stack.Pop();
            if (element is null || LocalOnlyComponent.IsExcludedFromSync(element))
                continue;

            if (depth > options.MaxDepth)
            {
                diagnostics.Add(new WorldStateDiagnostic(
                    "V12SAVE101",
                    WorldStateSeverity.Warning,
                    "Element depth exceeds the save limit.",
                    $"'{element.Name}' at depth {depth} was skipped."));
                continue;
            }

            if (state.Elements.Count >= options.MaxElements)
            {
                diagnostics.Add(new WorldStateDiagnostic(
                    "V12SAVE102",
                    WorldStateSeverity.Error,
                    "Element count exceeds the save limit.",
                    $"Stopped at {state.Elements.Count} elements."));
                break;
            }

            Guid uid = element.Uid;
            if (uid == Guid.Empty || !uids.Add(uid))
            {
                uid = Guid.NewGuid();
                uids.Add(uid);
                if (options.PinUids)
                {
                    element.Uid = uid;
                    diagnostics.Add(new WorldStateDiagnostic(
                        "V12SAVE103",
                        WorldStateSeverity.Info,
                        "Assigned a stable UID while saving.",
                        $"Element '{element.Name}' -> {uid:N}."));
                }
            }

            var elementState = new ElementState
            {
                Uid = uid,
                ParentUid = parentUid,
                Depth = depth,
                LegacyId = element.Id,
                Name = element.Name,
                Description = element.Description,
                Active = element.Active,
                Position = element.LocalTransform.Position,
                Rotation = element.LocalTransform.Rotation,
                Scale = element.LocalTransform.Scale,
            };

            foreach (var component in element.Components.ToArray())
            {
                if (!component.IsPersistent && !options.IncludeRuntimeOnlyComponents)
                    continue;

                if (options.PinComponentUids && component.Uid == Guid.Empty)
                {
                    component.Uid = Guid.NewGuid();
                }

                ComponentSyncDTO? dto;
                try
                {
                    dto = AncientCompressor.CompressComponent(component);
                }
                catch (Exception ex)
                {
                    dto = null;
                    if (options.Strict)
                        throw new InvalidOperationException(
                            $"Component '{component.GetType().FullName}' could not be serialized.", ex);
                }

                if (dto is null)
                {
                    diagnostics.Add(new WorldStateDiagnostic(
                        "V12SAVE104",
                        options.Strict ? WorldStateSeverity.Error : WorldStateSeverity.Warning,
                        "Component could not be serialized and was skipped.",
                        $"'{component.GetType().FullName}' on '{element.Name}'."));
                    continue;
                }

                var componentState = new ComponentState
                {
                    TypeName = dto.TypeName,
                    Data = dto.Data,
                    Active = component is ComponentBase cb ? cb.Active : true,
                    IsPersistent = component.IsPersistent,
                    Uid = component.Uid,
                    Name = component.Name,
                };

                if (component is IComponentSaveState saveState)
                {
                    try
                    {
                        var extra = new BsonDocument();
                        saveState.SaveState(extra);
                        if (extra.ElementCount > 0)
                            componentState.ExtraState = extra.ToBson();
                    }
                    catch (Exception ex)
                    {
                        if (options.Strict)
                            throw new InvalidOperationException(
                                $"Component '{component.GetType().FullName}' save-state hook failed.", ex);
                        diagnostics.Add(new WorldStateDiagnostic(
                            "V12SAVE105",
                            WorldStateSeverity.Warning,
                            "Component save-state hook failed and was skipped.",
                            $"{component.GetType().FullName}: {ex.Message}"));
                    }
                }

                elementState.Components.Add(componentState);
            }

            state.Elements.Add(elementState);

            // Reverse so the flat list stays depth-first in authored order.
            for (int i = element.Children.Count - 1; i >= 0; i--)
                stack.Push((element.Children[i], uid, depth + 1));
        }

        return state;
    }

    public static byte[] Encode(WorldState state, int brotliQuality = 6)
    {
        ArgumentNullException.ThrowIfNull(state);
        BsonConfig.Initialize();

        byte[] raw = state.ToBson();
        byte codec = CodecRaw;
        byte[] payload = raw;

        int quality = Math.Clamp(brotliQuality, 0, 11);
        int max = BrotliEncoder.GetMaxCompressedLength(raw.Length);
        byte[] scratch = ArrayPool<byte>.Shared.Rent(max);

        try
        {
            if (BrotliEncoder.TryCompress(raw, scratch.AsSpan(0, max), out int written, quality, 22) &&
                written < raw.Length)
            {
                codec = CodecBrotli;
                payload = scratch.AsSpan(0, written).ToArray();
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(scratch);
        }

        byte[] file = new byte[HeaderSize + payload.Length];
        Magic.CopyTo(file, 0);
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(4, 2), CurrentFileVersion);
        file[6] = codec;
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(7, 4), raw.Length);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(11, 4), payload.Length);
        payload.CopyTo(file.AsSpan(HeaderSize));
        return file;
    }

    public static WorldState Decode(ReadOnlySpan<byte> data, long maxBytes = 512L * 1024 * 1024)
    {
        if (data.Length < HeaderSize)
            throw new InvalidDataException("Not a V12 save file: header is truncated.");

        for (int i = 0; i < Magic.Length; i++)
        {
            if (data[i] != Magic[i])
                throw new InvalidDataException("Not a V12 save file: bad magic.");
        }

        ushort version = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(4, 2));
        if (version > CurrentFileVersion)
            throw new InvalidDataException(
                $"Save schema version {version} is newer than this engine supports ({CurrentFileVersion}).");

        byte codec = data[6];
        int rawLength = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(7, 4));
        int payloadLength = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(11, 4));

        if (rawLength <= 0 || rawLength > maxBytes)
            throw new InvalidDataException($"Invalid save payload length {rawLength}.");
        if (payloadLength <= 0 || payloadLength > data.Length - HeaderSize)
            throw new InvalidDataException("Save payload length does not match the file.");

        ReadOnlySpan<byte> payload = data.Slice(HeaderSize, payloadLength);
        byte[] raw;
        switch (codec)
        {
            case CodecRaw:
                raw = payload.ToArray();
                break;

            case CodecBrotli:
                raw = new byte[rawLength];
                if (!BrotliDecoder.TryDecompress(payload, raw, out int written) || written != rawLength)
                    throw new InvalidDataException("Save payload failed Brotli decompression.");
                break;

            default:
                throw new InvalidDataException($"Unknown save codec {codec}.");
        }

        BsonConfig.Initialize();
        return BsonSerializer.Deserialize<WorldState>(raw);
    }

    public static byte[] WriteFile(string path, WorldState state, int brotliQuality = 6)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("A save path is required.", nameof(path));

        byte[] bytes = Encode(state, brotliQuality);
        string fullPath = Path.GetFullPath(path);
        string? directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        string temp = fullPath + ".tmp";
        File.WriteAllBytes(temp, bytes);
        File.Move(temp, fullPath, overwrite: true);
        return bytes;
    }

    public static WorldState ReadFile(string path, long maxBytes = 512L * 1024 * 1024)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("A save path is required.", nameof(path));

        byte[] bytes = File.ReadAllBytes(path);
        return Decode(bytes, maxBytes);
    }

    public static WorldStateLoadResult Restore(WorldState state, WorldLoadOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(state);
        var diagnostics = new List<WorldStateDiagnostic>();
        return Restore(state, options, diagnostics);
    }

    public static WorldStateLoadResult Restore(
        WorldState state,
        WorldLoadOptions? options,
        List<WorldStateDiagnostic> diagnostics)
    {
        ArgumentNullException.ThrowIfNull(state);
        options ??= new WorldLoadOptions();
        BsonConfig.Initialize();

        if (state.SchemaVersion > WorldState.CurrentSchemaVersion)
            throw new InvalidDataException(
                $"Save schema version {state.SchemaVersion} is newer than this engine supports.");

        if (state.Elements.Count > options.MaxElements)
            throw new InvalidDataException(
                $"Save contains {state.Elements.Count} elements, over the {options.MaxElements} limit.");

        var root = GameRoot.Instance
                   ?? throw new InvalidOperationException("World restore needs an active GameRoot.");

        World? target = options.TargetWorld;
        WorldSession? existingSession = null;

        if (target is null && state.WorldId != Guid.Empty)
        {
            existingSession = root.WorldManager.FindSession(state.WorldId);
            target = existingSession?.World;
        }

        Guid worldId = state.WorldId;
        if (worldId == Guid.Empty ||
            (root.WorldManager.FindSession(worldId) is { } occupied &&
             !ReferenceEquals(occupied.World, target)))
        {
            worldId = options.KeepWorldIdIfFree ? Guid.NewGuid() : worldId;
            if (worldId == Guid.Empty)
                worldId = Guid.NewGuid();
            diagnostics.Add(new WorldStateDiagnostic(
                "V12SAVE201",
                WorldStateSeverity.Info,
                "Assigned a new world id while loading.",
                $"Saved id was already in use; using {worldId:N}."));
        }

        var staging = new World(state.WorldName);
        staging.Id = worldId;
        staging.SpawnPosition = state.SpawnPosition;
        staging.TickingEnabled = state.TickingEnabled;
        staging.RestoreOrigin(new WorldOffset(state.OriginX, state.OriginY, state.OriginZ));

        var byUid = new Dictionary<Guid, Element>();
        var byLegacyId = new Dictionary<long, Element>();
        var connected = new List<(Element Element, List<(IComponent Component, ComponentState State)> Components)>();

        // Elements are stored depth-first, so a parent exists before its children.
        foreach (var elementState in state.Elements)
        {
            var element = new Element(elementState.Name, elementState.Description)
            {
                Uid = elementState.Uid,
                Active = elementState.Active,
                LocalTransform = new V12.Core.Interfaces.Renderer.TRS
                {
                    Position = elementState.Position,
                    Rotation = elementState.Rotation,
                    Scale = elementState.Scale,
                },
            };

            if (elementState.LegacyId != 0)
                byLegacyId[elementState.LegacyId] = element;

            var loadedComponents = new List<(IComponent Component, ComponentState State)>();
            foreach (var componentState in elementState.Components)
            {
                if (!componentState.IsPersistent && !options.IncludeRuntimeOnlyComponents)
                    continue;

                var dto = new ComponentSyncDTO
                {
                    TypeName = componentState.TypeName,
                    Data = componentState.Data,
                };

                IComponent? component;
                try
                {
                    component = AncientCompressor.DecompressComponent(dto);
                }
                catch (Exception ex)
                {
                    component = null;
                    if (options.Strict)
                        throw new InvalidOperationException(
                            $"Component '{componentState.TypeName}' could not be deserialized.", ex);
                }

                if (component is null)
                {
                    diagnostics.Add(new WorldStateDiagnostic(
                        "V12SAVE202",
                        options.Strict ? WorldStateSeverity.Error : WorldStateSeverity.Warning,
                        "Component could not be deserialized and was skipped.",
                        $"{componentState.TypeName} on '{elementState.Name}'."));
                    continue;
                }

                if (component is ComponentBase concrete)
                {
                    concrete.Active = componentState.Active;
                    concrete.RenewId();
                }

                if (component.Uid == Guid.Empty && componentState.Uid != Guid.Empty)
                    component.Uid = componentState.Uid;

                try
                {
                    ComponentRules.EnsureExclusiveGroup(element, component);
                }
                catch (Exception ex)
                {
                    diagnostics.Add(new WorldStateDiagnostic(
                        "V12SAVE203",
                        options.Strict ? WorldStateSeverity.Error : WorldStateSeverity.Warning,
                        "Component conflicts with an existing exclusive group and was skipped.",
                        $"{componentState.TypeName} on '{elementState.Name}': {ex.Message}"));
                    if (options.Strict) throw;
                    continue;
                }

                element.Components.Add(component);
                loadedComponents.Add((component, componentState));
            }

            if (elementState.ParentUid == Guid.Empty)
            {
                staging.AddElement(element);
            }
            else if (byUid.TryGetValue(elementState.ParentUid, out var parent))
            {
                parent.AddChild(element);
            }
            else
            {
                diagnostics.Add(new WorldStateDiagnostic(
                    "V12SAVE204",
                    WorldStateSeverity.Warning,
                    "Element parent was not found; attaching at the world root.",
                    $"'{elementState.Name}' ({elementState.Uid:N})."));
                staging.AddElement(element);
            }

            byUid[elementState.Uid] = element;
            connected.Add((element, loadedComponents));
        }

        // Attach after the whole tree exists, so selectors resolve.
        foreach (var (element, componentStates) in connected)
        {
            foreach (var (component, componentState) in componentStates)
            {
                try
                {
                    component.OnAttach(element);
                }
                catch (Exception ex)
                {
                    if (options.Strict) throw;
                    diagnostics.Add(new WorldStateDiagnostic(
                        "V12SAVE205",
                        WorldStateSeverity.Warning,
                        "Component OnAttach failed after load.",
                        $"{component.GetType().FullName}: {ex.Message}"));
                }

                if (component is IComponentSaveState saveState &&
                    componentState.ExtraState is { Length: > 0 } extra)
                {
                    try
                    {
                        var doc = BsonSerializer.Deserialize<BsonDocument>(extra);
                        saveState.LoadState(doc);
                    }
                    catch (Exception ex)
                    {
                        if (options.Strict) throw;
                        diagnostics.Add(new WorldStateDiagnostic(
                            "V12SAVE206",
                            WorldStateSeverity.Warning,
                            "Component save-state hook failed after load.",
                            $"{component.GetType().FullName}: {ex.Message}"));
                    }
                }
            }
        }

        // Legacy numeric references are only a compatibility shim; UID-selector
        // components do not need this pass.
        var idMap = byLegacyId.ToDictionary(
            pair => pair.Key,
            pair => pair.Value.Id);
        foreach (var (element, _) in connected)
        {
            foreach (var component in element.Components)
            {
                if (component is IRemapElementIds remap)
                    remap.RemapElementIds(idMap);
                if (component is IRemapWorldIds worldRemap && state.WorldId != worldId)
                    worldRemap.RemapWorldIds(state.WorldId, worldId);
            }
        }

        int componentCount = connected.Sum(pair => pair.Element.Components.Count);

        if (target is not null)
        {
            var localOnly = options.PreserveLocalOnly
                ? target.Root.Where(LocalOnlyComponent.IsExcludedFromSync).ToArray()
                : Array.Empty<IWorldElement>();

            foreach (var element in localOnly)
                target.RemoveElement(element);

            existingSession = root.WorldManager.FindSession(target);
            var previousId = target.Id;

            target.WorldName = staging.WorldName;
            target.SpawnPosition = staging.SpawnPosition;
            target.TickingEnabled = staging.TickingEnabled;
            target.RestoreOrigin(new WorldOffset(state.OriginX, state.OriginY, state.OriginZ));
            target.Id = staging.Id;

            WorldContentSwap.Replace(target, staging, detachOld: true);

            foreach (var element in localOnly)
                target.AddElement(element);

            if (previousId != target.Id)
                root.WorldManager.RebindWorldId(existingSession, target.Id);

            existingSession?.Dirty.TrackWorld(target);
            root.Registry.Get<DirtyTracker>("DirtyTracker")?.TrackWorld(target);
            root.MarkRenderDirty();

            return new WorldStateLoadResult
            {
                World = target,
                Session = existingSession,
                ReplacedExisting = true,
                ElementCount = state.Elements.Count,
                ComponentCount = componentCount,
                Diagnostics = diagnostics,
            };
        }

        var session = root.WorldManager.OpenWorld(
            staging,
            focus: options.Focus,
            authority: WorldAuthority.Local,
            hiddenPolicy: HiddenWorldPolicy.Paused,
            source: WorldSourceKind.Local);

        if (options.RestoreSimulationMetadata && state.Tick > 0)
            root.RestoreSimulationState(state.RandomState, state.Tick, state.SimulationTime);

        return new WorldStateLoadResult
        {
            World = staging,
            Session = session,
            ReplacedExisting = false,
            ElementCount = state.Elements.Count,
            ComponentCount = componentCount,
            Diagnostics = diagnostics,
        };
    }
}

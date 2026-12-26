using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using V12.Core.Core.Interfaces;
using V12.Core.NetworkCable;
using V12.Core.Networking;
using V12.Components;

namespace V12.Core.Networking
{
    /// <summary>
    /// Tracks dirty components and world elements, batches them, and sends network updates.
    /// </summary>
    public class DirtyTracker : IGameService
    {
        private readonly NetworkCables _cables;
        private readonly ConcurrentDictionary<long, IComponent> _dirtyComponents = new();
        private readonly ConcurrentDictionary<IWorldElement, byte> _dirtyElements = new();
        private readonly Uri _senderUri;

        /// <summary>
        /// Maps a component id to its owning element so outgoing component batches can
        /// carry the element id (the client uses it to add previously-unknown components).
        /// </summary>
        private readonly ConcurrentDictionary<long, IWorldElement> _componentOwners = new();

        /// <summary>
        /// When true, this instance is the host/authority and captures element
        /// creates/deletes into <see cref="MessageType.WorldDelta"/> broadcasts so
        /// remote peers spawn/despawn elements. Clients keep this false: they never
        /// broadcast lifecycle, they only apply the host's deltas.
        /// </summary>
        public bool IsAuthority { get; set; }

        // ── Element lifecycle delta state ─────────────────────────────────────
        private readonly object _deltaLock = new();

        /// <summary>Guards subscription state (<see cref="_trackedElements"/>,
        /// world handler maps, event attach/detach): tracking runs on both the
        /// game thread (world setup) and the UI thread (editor tree rebuilds),
        /// and an unguarded <c>HashSet.Add</c> resize throws
        /// <c>IndexOutOfRangeException</c> under races.</summary>
        private readonly object _trackLock = new();
        private bool _suppressCapture;
        private readonly List<PendingCreate> _pendingCreates = new();
        private readonly List<long> _pendingDeletes = new();
        private readonly List<PendingRemoval> _pendingRemovals = new();

        /// <summary>Elements whose dirty/child events we are subscribed to (avoids double subscription).</summary>
        private readonly HashSet<IWorldElement> _trackedElements = new();

        /// <summary>Per-world event handlers so TrackWorld/UntrackWorld can unsubscribe the exact lambdas.</summary>
        private readonly Dictionary<World, Action<IWorldElement>> _worldAddedHandlers = new();
        private readonly Dictionary<World, Action<IWorldElement>> _worldRemovedHandlers = new();

        private readonly struct PendingCreate
        {
            public readonly IWorldElement Element;
            public readonly long ParentId;
            public readonly Guid WorldId;
            public readonly string WorldName;
            /// <summary>Owning world, kept so the delta can stamp the element's
            /// double-precision global position using that world's bubble origin.</summary>
            public readonly World? World;
            /// <summary>True when this create re-parents an element peers already
            /// know (it cancelled a pending delete); false for a never-sent spawn.</summary>
            public readonly bool IsReparent;

            public PendingCreate(IWorldElement element, long parentId, World? world, bool isReparent = false)
            {
                Element = element;
                ParentId = parentId;
                WorldId = world?.Id ?? Guid.Empty;
                WorldName = world?.WorldName ?? "";
                World = world;
                IsReparent = isReparent;
            }
        }

        private readonly struct PendingRemoval
        {
            public readonly long ElementId;
            public readonly long ComponentId;
            public readonly Guid WorldId;

            public PendingRemoval(long elementId, long componentId, Guid worldId)
            {
                ElementId = elementId;
                ComponentId = componentId;
                WorldId = worldId;
            }
        }

        /// <summary>
        /// Maximum number of dirty items to batch per network message.
        /// </summary>
        public int MaxBatchSize { get; set; } = 50;

        /// <summary>
        /// Minimum time (in seconds) between sending batched updates. Set to 0 to send immediately.
        /// </summary>
        public float ThrottleInterval { get; set; } = 0f; // instantly send by default

        /// <summary>
        /// Optional predicate that returns true when there is at least one connected peer
        /// (a client on the server, or a live server connection on the client). When this
        /// returns false, <see cref="SendDirtyUpdates"/> skips queueing anything onto the
        /// cables, so an idle/disconnected instance produces no outgoing traffic.
        /// </summary>
        public Func<bool>? HasConnectedPeer { get; set; }

        /// <summary>
        /// Optional per-session value channel. When set, SyncValue batches flush
        /// through this channel's scoped registry instead of the process-wide
        /// <see cref="SyncManager"/> facade.
        /// </summary>
        public SyncChannel? Sync { get; set; }

        /// <summary>
        /// Non-authority instances only: returns true for an element this peer is
        /// allowed to broadcast a pose for. A session sets this to "elements this
        /// peer simulates", which is how a grabbed or owned object's motion
        /// reaches the host and the other peers. When null, a client sends no
        /// element updates at all, which was the only behaviour before per-element
        /// authority existed.
        /// </summary>
        public Func<IWorldElement, bool>? CanSendElement { get; set; }

        /// <summary>
        /// Print a line for every batch this tracker sends. Off by default: a live
        /// session sends once per tick, and those lines bury everything else in the
        /// log. Set <c>V12_NET_DEBUG=1</c> (or this property) to see them.
        /// </summary>
        public static bool DebugLog { get; set; } =
            Environment.GetEnvironmentVariable("V12_NET_DEBUG") == "1";

        private float _timeSinceLastSend = 0f;

        public DirtyTracker(NetworkCables? cables = null, string? senderUri = null)
        {
            _cables = cables ?? NetworkCables.Default;
            _senderUri = new Uri(senderUri ?? "networkcables://dirtytracker");
        }
        public void Update(GameRoot g)
        {
            
        }
        public void Initialize() { }

        /// <summary>
        /// Subscribe to a component's dirty events and record which element owns it
        /// (so batches can carry the element id for client-side component adds).
        /// </summary>
        public void TrackComponent(IComponent component, IWorldElement? owner = null)
        {
            component.OnDirty += OnComponentDirty;
            if (owner != null)
                _componentOwners[component.Id] = owner;
        }

        /// <summary>
        /// Unsubscribe from a component's dirty events.
        /// </summary>
        public void UntrackComponent(IComponent component)
        {
            component.OnDirty -= OnComponentDirty;
            _componentOwners.TryRemove(component.Id, out _);
        }

        /// <summary>
        /// Subscribe to a world element's dirty events, recursively tracking all children.
        /// Also subscribes the element's child add/remove events so nested spawns/despawns
        /// are captured. Idempotent: a tracked element is never subscribed twice.
        /// </summary>
        public void TrackElement(IWorldElement element)
        {
            if (element == null) return;
            // Editor-transient subtrees (gizmo handles) and local-only subtrees
            // are never subscribed:
            // no lifecycle capture, no dirty traffic, no component tracking.
            if (LocalOnlyComponent.IsExcludedFromSync(element)) return;
            lock (_trackLock)
            {
                if (!_trackedElements.Add(element)) return;

                element.OnDirty += OnElementDirty;

                if (element is Element el)
                {
                    el.ChildAdded += OnElementChildAdded;
                    el.ChildRemoved += OnElementChildRemoved;
                }
            }

            // Also track all components
            foreach (var component in element.Components)
            {
                TrackComponent(component, element);
            }

            // Recursively track all child elements
            foreach (var child in element.Children)
            {
                TrackElement(child);
            }
        }

        /// <summary>
        /// Unsubscribe from a world element's dirty events, recursively untracking all children.
        /// </summary>
        public void UntrackElement(IWorldElement element)
        {
            if (element == null) return;
            lock (_trackLock)
            {
                _trackedElements.Remove(element);
                element.OnDirty -= OnElementDirty;

                if (element is Element el)
                {
                    el.ChildAdded -= OnElementChildAdded;
                    el.ChildRemoved -= OnElementChildRemoved;
                }
            }

            // Also untrack all components
            foreach (var component in element.Components)
            {
                UntrackComponent(component);
            }

            // Recursively untrack all child elements
            foreach (var child in element.Children)
            {
                UntrackElement(child);
            }
        }

        /// <summary>
        /// Subscribe to all elements in a world and their components,
        /// and auto-track any elements added/removed in the future.
        /// Idempotent per element; safe to call again after a content hot reload
        /// replaces the world tree.
        /// </summary>
        public void TrackWorld(World world)
        {
            if (world?.Root == null) return;
            lock (_trackLock)
            {
                if (!_worldAddedHandlers.ContainsKey(world))
                {
                    Action<IWorldElement> onAdded = el => OnWorldElementAdded(world, el);
                    Action<IWorldElement> onRemoved = el => OnWorldElementRemoved(world, el);
                    world.ElementAdded += onAdded;
                    world.ElementRemoved += onRemoved;
                    _worldAddedHandlers[world] = onAdded;
                    _worldRemovedHandlers[world] = onRemoved;
                }
            }

            foreach (var element in world.Root.ToArray())
            {
                TrackElement(element);
            }
        }

        /// <summary>
        /// Stop tracking a world and all its elements/components.
        /// </summary>
        public void UntrackWorld(World world)
        {
            if (world?.Root == null) return;

            lock (_trackLock)
            {
                if (_worldAddedHandlers.TryGetValue(world, out var onAdded))
                {
                    world.ElementAdded -= onAdded;
                    _worldAddedHandlers.Remove(world);
                }
                if (_worldRemovedHandlers.TryGetValue(world, out var onRemoved))
                {
                    world.ElementRemoved -= onRemoved;
                    _worldRemovedHandlers.Remove(world);
                }
            }

            foreach (var element in world.Root)
            {
                UntrackElement(element);
            }
        }

        private void OnWorldElementAdded(World world, IWorldElement element)
        {
            if (element == null) return;
            TrackElement(element);
            if (!IsAuthority || _suppressCapture) return;
            if (IsPlayerElement(element)) return;
            QueueCreate(element, 0, world);
        }

        private void OnWorldElementRemoved(World world, IWorldElement element)
        {
            if (element == null) return;
            UntrackElement(element);
            if (!IsAuthority || _suppressCapture) return;
            if (IsPlayerElement(element)) return;
            QueueDelete(element);
        }

        private void OnElementChildAdded(IWorldElement child)
        {
            if (child == null) return;
            TrackElement(child);
            if (!IsAuthority || _suppressCapture) return;
            if (IsPlayerElement(child)) return;

            // Only capture children whose parent is already attached to a world.
            // A child added before its parent was attached to a world will be
            // covered by the parent's subtree serialization when the parent's
            // create is sent — queueing it separately would emit a duplicate.
            if (child.Parent == null) return;
            var world = FindTrackedWorldFor(child.Parent);
            if (world == null) return;

            QueueCreate(child, child.Parent.Id, world);
        }

        private void OnElementChildRemoved(IWorldElement child)
        {
            if (child == null) return;
            UntrackElement(child);
            if (!IsAuthority || _suppressCapture) return;
            if (IsPlayerElement(child)) return;
            QueueDelete(child);
        }

        /// <summary>
        /// Find which world this tracker is watching that currently owns the
        /// element. Deliberately does not consult a process-global game root:
        /// a host and client in one process (or tests) can both exist at once,
        /// and the owning root is the one whose world was passed to
        /// <see cref="TrackWorld"/>.
        /// </summary>
        private World? FindTrackedWorldFor(IWorldElement? element)
        {
            if (element == null) return null;
            var root = element.GetRoot();
            if (root == null) return null;

            World[] worlds;
            lock (_trackLock)
                worlds = _worldAddedHandlers.Keys.ToArray();

            foreach (var world in worlds)
            {
                if (world.ContainsElement(root))
                    return world;
            }
            return null;
        }

        private string GetWorldNameFor(IWorldElement? element)
            => FindTrackedWorldFor(element)?.WorldName ?? "";

        private Guid GetWorldIdFor(IWorldElement? element)
            => FindTrackedWorldFor(element)?.Id ?? Guid.Empty;

        /// <summary>
        /// Player representations are replicated through PlayerSync/RemotePlayerManager,
        /// not the delta layer, so they must never be captured as element creates/deletes.
        /// </summary>
        private static bool IsPlayerElement(IWorldElement el)
        {
            if (el == null) return false;
            if (string.Equals(el.Name, "Player", StringComparison.OrdinalIgnoreCase)) return true;
            if (el.Name != null && el.Name.StartsWith("RemotePlayer_", StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        /// <summary>
        /// True when <paramref name="el"/> sits anywhere under the local player rig
        /// (root named "Player") or a remote-player replica. Those subtrees are
        /// replicated via PlayerSync/RemotePlayerManager and their element batches
        /// are dropped by peers, so they are skipped in <see cref="SendElementBatch"/>
        /// to avoid dead per-frame traffic.
        /// </summary>
        private static bool IsPlayerRigElement(IWorldElement el)
        {
            for (var cur = el; cur != null; cur = cur.Parent)
            {
                if (cur.Name == null) continue;
                if (string.Equals(cur.Name, "Player", StringComparison.OrdinalIgnoreCase)) return true;
                if (cur.Name.StartsWith("RemotePlayer_", StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        private void QueueCreate(IWorldElement element, long parentId, World? world)
        {
            if (LocalOnlyComponent.IsExcludedFromSync(element)) return;
            lock (_deltaLock)
            {
                // Already pending as a create → keep the first entry.
                foreach (var pc in _pendingCreates)
                    if (ReferenceEquals(pc.Element, element)) return;

                // A fresh ancestor create serializes its current subtree, so a
                // descendant already inside it needs no separate create — and any
                // delete queued while moving within that subtree was for an element
                // peers never received separately. A reparent ancestor create
                // discards its payload on the receiver, so descendants still need
                // their own creates to convey moves.
                for (var anc = element.Parent; anc != null; anc = anc.Parent)
                    foreach (var pc in _pendingCreates)
                        if (ReferenceEquals(pc.Element, anc) && !pc.IsReparent)
                        {
                            _pendingDeletes.Remove(element.Id);
                            return;
                        }

                // A prior pending delete of the same id is cancelled by this create.
                // That means the element already existed on peers, so this create
                // is a reparent rather than a never-sent spawn.
                bool isReparent = _pendingDeletes.Remove(element.Id);

                _pendingCreates.Add(new PendingCreate(element, parentId, world, isReparent));
            }
        }

        private void QueueDelete(IWorldElement element)
        {
            if (LocalOnlyComponent.IsExcludedFromSync(element)) return;
            lock (_deltaLock)
            {
                // A pending fresh spawn was never sent remotely, so cancelling it
                // needs no delete. A pending reparent describes an element peers
                // already have; deleting it must remove that create and send a delete.
                for (int i = _pendingCreates.Count - 1; i >= 0; i--)
                {
                    if (!ReferenceEquals(_pendingCreates[i].Element, element)) continue;
                    bool isReparent = _pendingCreates[i].IsReparent;
                    _pendingCreates.RemoveAt(i);
                    if (!isReparent) return;
                }

                if (!_pendingDeletes.Contains(element.Id))
                    _pendingDeletes.Add(element.Id);
            }
        }

        /// <summary>
        /// Queue a component removal for broadcast (host only). Called by
        /// <see cref="Element.RemoveComponent"/> after the component has been untracked.
        /// Teardown paths (<see cref="UntrackElement"/>) never call this, so whole-element
        /// deletes are covered by the WorldDelta delete alone.
        /// </summary>
        public void NotifyComponentRemoved(IWorldElement element, IComponent component)
        {
            if (element == null || component == null) return;
            if (!IsAuthority || _suppressCapture) return;
            if (IsPlayerElement(element)) return;
            if (LocalOnlyComponent.IsExcludedFromSync(element)) return;

            lock (_deltaLock)
            {
                _pendingRemovals.Add(new PendingRemoval(element.Id, component.Id, GetWorldIdFor(element)));
            }
        }

        /// <summary>
        /// Run <paramref name="action"/> with lifecycle capture suppressed, so applying
        /// a received delta on this instance does not re-queue the creates/deletes it
        /// produces. Used by the receive-side WorldDelta handler.
        /// </summary>
        public void WithCaptureSuppressed(Action action)
        {
            lock (_deltaLock)
            {
                _suppressCapture = true;
                try { action?.Invoke(); }
                finally { _suppressCapture = false; }
            }
        }

        private void OnComponentDirty(IComponent component)
        {
            // A component applied from the network is not local state: queueing it
            // would echo it straight back to the peer that authored it.
            if (_suppressCapture) return;
            _dirtyComponents.TryAdd(component.Id, component);
        }

        private void OnElementDirty(IWorldElement element)
        {
            // Same rule for a pose applied from the network. A client owns its
            // avatar's transform; the host applying it must not re-queue it, or the
            // owner receives its own stale pose back and re-sends it, halving the
            // update rate and making the remote body step every other tick.
            if (_suppressCapture) return;
            _dirtyElements.TryAdd(element, 0);
        }

        /// <summary>
        /// Update the tracker and send batched dirty updates if throttle interval has elapsed.
        /// </summary>
        /// <param name="deltaTime">Time since last update in seconds.</param>
        public void Update(float deltaTime)
        {
            _timeSinceLastSend += deltaTime;

            if (_timeSinceLastSend >= ThrottleInterval)
            {
                SendDirtyUpdates();
                _timeSinceLastSend = 0f;
            }
        }

        /// <summary>
        /// Immediately send all pending dirty updates, regardless of throttle interval.
        /// </summary>
        public void SendDirtyUpdates()
        {
            // If nobody is connected there is no point serialising/batching dirty state.
            // We still drain the dirty sets so they don't grow unbounded while offline;
            // we just don't push anything onto the cables.
            var hasPeer = HasConnectedPeer?.Invoke() ?? true;
            if (!hasPeer)
            {
                DrainDirtyWithoutSending();
                return;
            }

            // Clients are not authoritative: they apply the host's deltas and
            // component batches. They may still own individual elements though,
            // and those poses are the whole point of a simulating user, so a
            // client sends element updates for exactly the elements it
            // simulates. Without a predicate it stays silent (the old behaviour).
            if (!IsAuthority)
            {
                if (CanSendElement is null)
                {
                    DrainDirtyWithoutSending();
                    return;
                }

                SendOwnedElementUpdates();
                FlushSyncValues();
                return;
            }

            // Send dirty components
            if (!_dirtyComponents.IsEmpty)
            {
                var batch = new List<IComponent>();

                // MaxBatchSize <= 0 means "drain everything queued this tick".
                // A negative value must not disable sending (see SetupNetworking).
                while (MaxBatchSize <= 0 || batch.Count < MaxBatchSize)
                {
                    if (_dirtyComponents.IsEmpty) break;

                    var key = _dirtyComponents.Keys.FirstOrDefault();
                    if (key == 0) break; // No more keys

                    if (_dirtyComponents.TryRemove(key, out var component))
                    {
                        batch.Add(component);
                    }
                }

                if (batch.Count > 0)
                {
                    SendComponentBatch(batch);
                }
            }

            // Send dirty elements
            if (!_dirtyElements.IsEmpty)
            {
                var batch = new List<IWorldElement>();

                while (MaxBatchSize <= 0 || batch.Count < MaxBatchSize)
                {
                    if (_dirtyElements.IsEmpty) break;

                    var key = _dirtyElements.Keys.FirstOrDefault();
                    if (key == null) break; // No more keys

                    if (_dirtyElements.TryRemove(key, out _))
                    {
                        batch.Add(key);
                    }
                }

                if (batch.Count > 0)
                {
                    SendElementBatch(batch);
                }
            }

            // Send element lifecycle deltas (host only). Only authority instances
            // ever have queued creates/deletes, so this is a no-op on clients.
            if (IsAuthority)
            {
                SendWorldDelta();
                SendComponentRemovals();
            }

            // Also flush any SyncValue-based dirty state. A session-owned channel
            // keeps its keys scoped to one world; the static facade remains the
            // compatibility path for code with no session.
            FlushSyncValues();
        }

        /// <summary>
        /// Non-authority path: send pose updates for the elements this peer
        /// simulates and drop everything else. Component state stays
        /// host-authoritative, so queued component changes are drained here.
        /// </summary>
        private void SendOwnedElementUpdates()
        {
            _dirtyComponents.Clear();

            if (_dirtyElements.IsEmpty) return;

            var batch = new List<IWorldElement>();
            while (MaxBatchSize <= 0 || batch.Count < MaxBatchSize)
            {
                if (_dirtyElements.IsEmpty) break;

                var key = _dirtyElements.Keys.FirstOrDefault();
                if (key == null) break;

                if (!_dirtyElements.TryRemove(key, out _)) continue;
                if (CanSendElement!(key)) batch.Add(key);
            }

            if (batch.Count > 0)
                SendElementBatch(batch);
        }

        private void FlushSyncValues()
        {
            try
            {
                if (Sync != null)
                    Sync.FlushDirty();
                else
                    SyncManager.FlushDirty();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[DirtyTracker] Error flushing SyncChannel: {ex.Message}");
            }
        }

        /// <summary>
        /// Flush any queued element creates/deletes as a <see cref="MessageType.WorldDelta"/>.
        /// The element ids carried are this instance's sequential ids, so applying them
        /// on every peer gives the same element the same id everywhere (host-authoritative).
        /// </summary>
        private void SendWorldDelta()
        {
            WorldDeltaDTO? dto = null;

            lock (_deltaLock)
            {
                if (_pendingCreates.Count == 0 && _pendingDeletes.Count == 0) return;

                dto = new WorldDeltaDTO { Timestamp = DateTime.UtcNow };

                foreach (var pc in _pendingCreates)
                {
                    try
                    {
                        var esDto = AncientCompressor.CompressElement(pc.Element);
                        if (esDto != null)
                        {
                            bool hasGlobal = false;
                            double gx = 0, gy = 0, gz = 0;
                            if (pc.World != null && pc.Element != null)
                            {
                                var worldPos = pc.Element.WorldTransform.Translation;
                                gx = pc.World.Origin.X + worldPos.X;
                                gy = pc.World.Origin.Y + worldPos.Y;
                                gz = pc.World.Origin.Z + worldPos.Z;
                                hasGlobal = true;
                            }

                            dto.Creates.Add(new ElementCreateDTO
                            {
                                ParentId = pc.ParentId,
                                WorldId = pc.WorldId,
                                WorldName = pc.WorldName,
                                HasGlobalPosition = hasGlobal,
                                GlobalX = gx,
                                GlobalY = gy,
                                GlobalZ = gz,
                                Element = esDto
                            });
                        }
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"[DirtyTracker] Failed to compress element '{pc.Element.Name}' for delta: {ex.Message}");
                    }
                }

                dto.Deletes.AddRange(_pendingDeletes);

                _pendingCreates.Clear();
                _pendingDeletes.Clear();
            }

            if (dto == null || (dto.Creates.Count == 0 && dto.Deletes.Count == 0)) return;

            try
            {
                _cables.SendData(new MessageDTO
                {
                    Sender = _senderUri,
                    MessageType = MessageType.WorldDelta,
                    Message = AncientCompressor.Compress(dto)
                });

                if (DebugLog)
                    Console.WriteLine($"[DirtyTracker] Sent world delta: {dto.Creates.Count} create(s), {dto.Deletes.Count} delete(s)");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[DirtyTracker] Error sending world delta: {ex.Message}");
            }
        }

        /// <summary>
        /// Flush any queued component removals as <see cref="MessageType.ComponentRemoved"/>
        /// messages (host only). Removals are grouped by element, one message per element.
        /// </summary>
        private void SendComponentRemovals()
        {
            List<PendingRemoval> removals;
            lock (_deltaLock)
            {
                if (_pendingRemovals.Count == 0) return;
                removals = new List<PendingRemoval>(_pendingRemovals);
                _pendingRemovals.Clear();
            }

            foreach (var group in removals.GroupBy(r => r.ElementId))
            {
                try
                {
                    var dto = new ComponentRemovalDTO
                    {
                        ElementId = group.Key,
                        WorldId = group.FirstOrDefault(r => r.WorldId != Guid.Empty).WorldId,
                        Timestamp = DateTime.UtcNow
                    };
                    foreach (var r in group)
                        dto.ComponentIds.Add(r.ComponentId);

                    _cables.SendData(new MessageDTO
                    {
                        Sender = _senderUri,
                        MessageType = MessageType.ComponentRemoved,
                        Message = AncientCompressor.Compress(dto)
                    });

                if (DebugLog)
                    Console.WriteLine($"[DirtyTracker] Sent {dto.ComponentIds.Count} component removal(s) for element {dto.ElementId}");
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[DirtyTracker] Error sending component removals: {ex.Message}");
                }
            }
        }

        private void SendComponentBatch(List<IComponent> components)
        {
            try
            {                var dto = new ComponentBatchDTO
                {
                    Timestamp = DateTime.UtcNow
                };

                foreach (var c in components)
                {
                    // If this component is a MeshComponent, ensure its SyncValues are
                    // published before serialization so the SyncManager path also carries
                    // the mesh vertex/index data to remote peers.
                    if (c is MeshComponent mc)
                    {
                        try { mc.PublishMeshToSyncAuthoritative(); } catch { }
                    }

                    byte[]? payload = null;
                    try
                    {
                        var csDto = AncientCompressor.CompressComponent(c);
                        if (csDto != null)
                            payload = AncientCompressor.Compress(csDto);
                    }
                    catch { /* non-serializable component: skip payload */ }

                    var owner = FindOwnerElement(c);
                    dto.Components.Add(new ComponentSnapshot
                    {
                        Id        = c.Id,
                        WorldId   = GetWorldIdFor(owner),
                        ElementId = owner?.Id ?? 0,
                        Name      = c.Name,
                        Payload   = payload
                    });
                }

                _cables.SendData(new MessageDTO
                {
                    Sender = _senderUri,
                    MessageType = MessageType.WorldUpdate,
                    Message = AncientCompressor.Compress(dto)
                });

                if (DebugLog)
                    Console.WriteLine($"[DirtyTracker] Sent {components.Count} dirty component(s)");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[DirtyTracker] Error sending component batch: {ex.Message}");
            }
        }

        /// <summary>
        /// Resolve the id of the element owning <paramref name="component"/> for the
        /// wire (<see cref="ComponentSnapshot.ElementId"/>). Prefers the tracked owner
        /// map, falling back to a recursive world scan for untracked components.
        /// </summary>
        private IWorldElement? FindOwnerElement(IComponent component)
        {
            if (component != null && _componentOwners.TryGetValue(component.Id, out var owner) && owner != null)
                return owner;
            if (component == null) return null;

            World[] worlds;
            lock (_trackLock)
                worlds = _worldAddedHandlers.Keys.ToArray();

            foreach (var world in worlds)
            {
                world.Lock.EnterReadLock();
                try
                {
                    foreach (var root in world.Root.ToArray())
                    {
                        var found = FindComponentOwner(root, component);
                        if (found != null) return found;
                    }
                }
                finally { world.Lock.ExitReadLock(); }
            }
            return null;
        }

        private static IWorldElement? FindComponentOwner(IWorldElement element, IComponent component)
        {
            if (element.Components != null &&
                element.Components.Any(c => c.Id == component.Id))
                return element;

            foreach (var child in element.Children)
            {
                var found = FindComponentOwner(child, component);
                if (found != null) return found;
            }
            return null;
        }

        private long FindOwnerElementId(IComponent component)
            => FindOwnerElement(component)?.Id ?? 0;

        private void SendElementBatch(List<IWorldElement> elements)
        {
            try
            {
                var dto = new ElementUpdateBatchDTO
                {
                    Timestamp = DateTime.UtcNow
                };

                foreach (var e in elements)
                {
                    if (IsPlayerRigElement(e)) continue;

                    // Only the simulating user authors an element's pose. On a host
                    // that means host-owned elements: an element delegated to a
                    // client is that client's to write, and sending a pose the host
                    // merely applied loops it back to the owner.
                    if (CanSendElement is not null && !CanSendElement(e)) continue;

                    var world = FindTrackedWorldFor(e);
                    bool hasGlobal = false;
                    double gx = 0, gy = 0, gz = 0;
                    if (world != null)
                    {
                        var worldPos = e.WorldTransform.Translation;
                        gx = world.Origin.X + worldPos.X;
                        gy = world.Origin.Y + worldPos.Y;
                        gz = world.Origin.Z + worldPos.Z;
                        hasGlobal = true;
                    }

                    dto.Elements.Add(new ElementUpdateDTO
                    {
                        Id          = e.Id,
                        WorldId     = world?.Id ?? Guid.Empty,
                        Uid         = e.Uid,
                        ParentId    = e.Parent?.Id ?? 0,
                        Name        = e.Name,
                        Description = e.Description,
                        Position    = e.LocalTransform.Position,
                        Rotation    = e.LocalTransform.Rotation,
                        Scale       = e.LocalTransform.Scale,
                        HasGlobalPosition = hasGlobal,
                        GlobalX     = gx,
                        GlobalY     = gy,
                        GlobalZ     = gz,
                        Timestamp   = DateTime.UtcNow
                    });
                }

                if (dto.Elements.Count == 0) return;

                _cables.SendData(new MessageDTO
                {
                    Sender = _senderUri,
                    MessageType = MessageType.WorldElementUpdate,
                    Message = AncientCompressor.Compress(dto)
                });

                if (DebugLog)
                    Console.WriteLine($"[DirtyTracker] Sent {dto.Elements.Count} dirty element update(s)");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[DirtyTracker] Error sending element update: {ex.Message}");
            }
        }

        /// <summary>
        /// Get the current number of pending dirty components.
        /// </summary>
        public int PendingComponentCount => _dirtyComponents.Count;

        /// <summary>
        /// Get the current number of pending dirty elements.
        /// </summary>
        public int PendingElementCount => _dirtyElements.Count;

        /// <summary>
        /// Clear all pending dirty state without sending.
        /// </summary>
        public void Clear()
        {
            _dirtyComponents.Clear();
            _dirtyElements.Clear();
        }

        /// <summary>
        /// Drain the dirty sets without pushing anything onto the cables. Used when
        /// there is no connected peer so the sets don't grow unbounded while offline
        /// but we also don't generate any outgoing traffic.
        /// </summary>
        private void DrainDirtyWithoutSending()
        {
            while (!_dirtyComponents.IsEmpty)
            {
                var key = _dirtyComponents.Keys.FirstOrDefault();
                if (key == 0) break;
                _dirtyComponents.TryRemove(key, out _);
            }

            while (!_dirtyElements.IsEmpty)
            {
                var key = _dirtyElements.Keys.FirstOrDefault();
                if (key == null) break;
                _dirtyElements.TryRemove(key, out _);
            }

            // Drain pending lifecycle deltas too (no peer → nothing to send, keep queues empty).
            lock (_deltaLock)
            {
                _pendingCreates.Clear();
                _pendingDeletes.Clear();
            }
        }

        public void Initialize(GameRoot g)
        {
    
        }
    }

    /// <summary>
    /// DTO for batching multiple component updates.
    /// </summary>
        // Serializable DTOs used on the wire. These contain only primitive fields
        // so they can be BSON-serialized without class-mapping for polymorphic types.
        public class ComponentBatchDTO
        {
            public List<ComponentSnapshot> Components { get; set; } = new();
            public DateTime Timestamp { get; set; }
        }

        public class ComponentSnapshot
        {
            public long Id { get; set; }
            /// <summary>World that owns the element. Empty on older payloads.</summary>
            public Guid WorldId { get; set; }
            /// <summary>Id of the element owning this component (0 if unknown). Used by the
            /// receiver to attach previously-unknown components to the right element.</summary>
            public long ElementId { get; set; }
            public string? Name { get; set; }
            // Future: include a payload blob for full state
            public byte[]? Payload { get; set; }
        }
}

using System;
using System.Collections.Generic;
using System.Linq;
using V12.Core.Core.Interfaces;
using V12.Core.Networking;

namespace V12.Core
{
    /// <summary>
    /// Owns the live <see cref="WorldSession"/> set for a <see cref="GameRoot"/>.
    /// Worlds are still stored in <see cref="GameRoot.Worlds"/> for compatibility;
    /// the manager keeps a session per world and derives what each session should
    /// do from its stored inputs.
    /// </summary>
    public sealed class WorldManager
    {
        private readonly GameRoot _root;
        private readonly List<WorldSession> _sessions = new();
        private readonly Dictionary<World, WorldSession> _byWorld =
            new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<Guid, WorldSession> _byId = new();
        private WorldSession? _focused;

        /// <summary>Raised after a session is created for a world (including the persistent world).</summary>
        public event Action<WorldSession>? WorldOpened;

        /// <summary>Raised after a session is removed from the manager (closed or dropped from Worlds).</summary>
        public event Action<WorldSession>? WorldClosed;

        /// <summary>Raised after a world's name changed: (session, oldName, newName).</summary>
        public event Action<WorldSession, string, string>? WorldRenamed;

        /// <summary>Raised after focus moved to another session, or to null.</summary>
        public event Action<WorldSession?>? FocusChanged;

        public WorldManager(GameRoot root)
        {
            _root = root ?? throw new ArgumentNullException(nameof(root));

            // The persistent world keeps its long-standing role as the shell world
            // for UI and legacy player content. It always ticks, but it is not
            // focused or rendered unless something explicitly targets it.
            EnsureSession(
                root.PersistentWorld,
                WorldAuthority.Local,
                HiddenWorldPolicy.Simulate,
                WorldSourceKind.Local,
                isPersistent: true);
        }

        /// <summary>Every session, including sessions whose world is not hydrated yet.</summary>
        public IReadOnlyList<WorldSession> Sessions
        {
            get
            {
                SyncWorlds();
                return _sessions;
            }
        }

        public WorldSession? FocusedSession => _focused;
        public World? FocusedWorld => _focused?.World;

        /// <summary>The simulated set. This keeps the old meaning of ActiveWorlds.</summary>
        public IEnumerable<World> ActiveWorlds =>
            Sessions.Where(s => s.Applied.Simulated).Select(s => s.World);

        /// <summary>The rendered set: focused or pinned sessions that are hydrated.</summary>
        public IEnumerable<World> VisibleWorlds =>
            Sessions.Where(s => s.Applied.Visible).Select(s => s.World);

        /// <summary>Every hydrated world, including hidden ones. Used to resolve views.</summary>
        public IEnumerable<World> LoadedWorlds =>
            Sessions.Where(s => s.Applied.Hydrated).Select(s => s.World);

        /// <summary>
        /// Add a world to the root and create its session. Focus is opt-in so a
        /// caller can load a background world without making it visible.
        /// </summary>
        public WorldSession OpenWorld(
            World world,
            bool focus = false,
            WorldAuthority authority = WorldAuthority.Local,
            HiddenWorldPolicy hiddenPolicy = HiddenWorldPolicy.Paused,
            WorldSourceKind source = WorldSourceKind.Local)
        {
            ArgumentNullException.ThrowIfNull(world);

            if (!_root.Worlds.Contains(world))
                _root.Worlds.Add(world);

            var session = EnsureSession(world, authority, hiddenPolicy, source);
            if (focus)
                FocusSession(session);

            return session;
        }

        /// <summary>Create or return the session for a world already in the root.</summary>
        public WorldSession EnsureSession(
            World world,
            WorldAuthority authority = WorldAuthority.Local,
            HiddenWorldPolicy hiddenPolicy = HiddenWorldPolicy.Paused,
            WorldSourceKind source = WorldSourceKind.Local,
            bool isPersistent = false)
        {
            ArgumentNullException.ThrowIfNull(world);

            if (_byWorld.TryGetValue(world, out var existing))
                return existing;

            var descriptor = new WorldDescriptor
            {
                WorldId = world.Id,
                Name = world.WorldName,
                Source = source,
            };

            var session = new WorldSession(world, descriptor, authority, hiddenPolicy, isPersistent);
            session.PhysicsMask = AllocatePhysicsMask();
            _sessions.Add(session);
            _byWorld[world] = session;
            _byId[session.Descriptor.WorldId] = session;
            world.NameChanged += OnWorldNameChanged;
            session.Reconcile();
            WorldOpened?.Invoke(session);
            return session;
        }

        /// <summary>
        /// Give an opening session a mask bit no other open session uses, so a
        /// body in one world never collides with another world's geometry unless
        /// the game asks for it. Past 32 open worlds the mask falls back to
        /// unrestricted and a warning names the world.
        /// </summary>
        private uint AllocatePhysicsMask()
        {
            uint used = 0;
            foreach (var existing in _sessions)
                used |= existing.PhysicsMask;

            for (int bit = 0; bit < 32; bit++)
            {
                uint candidate = 1u << bit;
                if ((used & candidate) == 0)
                    return candidate;
            }

            GameRoot.Log?.Warning(
                "[WorldManager] More than 32 worlds are open; the next session uses an unrestricted physics mask.");
            return ~0u;
        }

        private void OnWorldNameChanged(World world, string oldName, string newName)
        {
            if (!_byWorld.TryGetValue(world, out var session)) return;
            session.RenameDescriptor(newName);
            WorldRenamed?.Invoke(session, oldName, newName);
        }

        /// <summary>Every open session as a flat snapshot for debugging and tools.</summary>
        public IReadOnlyList<WorldInfo> ListWorlds()
        {
            var sessions = Sessions;
            var list = new List<WorldInfo>(sessions.Count);
            foreach (var session in sessions)
            {
                var world = session.World;
                list.Add(new WorldInfo(
                    Uri: WorldUri.ForWorld(world),
                    NameUri: WorldUri.ForWorldName(world.WorldName),
                    WorldId: world.Id,
                    Name: world.WorldName,
                    Authority: session.Authority,
                    Source: session.Descriptor.Source,
                    Visible: session.Applied.Visible,
                    Simulated: session.Applied.Simulated,
                    Subscribed: session.Applied.Subscribed,
                    Hydrated: session.Applied.Hydrated,
                    IsFocused: ReferenceEquals(_focused, session),
                    IsPinned: session.Pinned,
                    IsPersistent: session.IsPersistent,
                    PhysicsMask: session.PhysicsMask,
                    SyncEnabled: session.SyncEnabled,
                    HasLink: session.Link != null,
                    ElementCount: world.Root.Count,
                    EffectivePolicy: session.Applied.EffectivePolicy));
            }
            return list;
        }

        /// <summary>
        /// Resolve a world URI to a world. Pure read: never mutates, indexes or
        /// tracks. Accepts <c>world://</c> and <c>v12world://</c>; the key may be
        /// a world id, a world name (first match) or <c>@focused</c> /
        /// <c>@persistent</c>.
        /// </summary>
        public bool TryResolveWorldUri(string uri, out World? world)
        {
            world = null;
            if (!WorldUri.TryParse(uri, out var parsed)) return false;
            world = ResolveWorld(parsed);
            return world != null;
        }

        /// <summary>
        /// Resolve a world URI, optionally with an element segment. Pure read:
        /// returns the element with its owning world and never reparents, moves
        /// or re-indexes it; use <c>GameRoot.TransferElement</c> for an explicit
        /// cross-world move.
        /// </summary>
        public bool TryResolveUri(string uri, out WorldResolution resolution)
        {
            resolution = null!;
            if (!WorldUri.TryParse(uri, out var parsed)) return false;

            var world = ResolveWorld(parsed);
            if (world == null) return false;

            IWorldElement? element = null;
            if (parsed.ElementKey != null)
            {
                element = ResolveElement(world, parsed);
                if (element == null) return false;
            }

            resolution = new WorldResolution(parsed, world, element);
            return true;
        }

        private World? ResolveWorld(WorldUri uri)
        {
            if (uri.IsFocusedAlias) return _focused?.World;
            if (uri.IsPersistentAlias) return _root.PersistentWorld;
            if (uri.WorldId is Guid id) return FindSession(id)?.World;
            return FindSession(uri.WorldKey)?.World;
        }

        private static IWorldElement? ResolveElement(World world, WorldUri uri)
        {
            if (uri.ElementUid is Guid uid)
                return V12.Core.References.ReferenceResolver.FindElementByUid(world, uid);
            if (uri.ElementId is long id)
                return world.FindElementById(id);
            return null;
        }

        public WorldSession? FindSession(World? world)
        {
            if (world == null) return null;
            SyncWorlds();
            return _byWorld.TryGetValue(world, out var session) ? session : null;
        }

        public WorldSession? FindSession(Guid worldId)
        {
            if (worldId == Guid.Empty) return null;
            SyncWorlds();
            return _byId.TryGetValue(worldId, out var session) ? session : null;
        }

        public WorldSession? FindSession(string worldName)
        {
            if (string.IsNullOrWhiteSpace(worldName)) return null;
            SyncWorlds();
            return _sessions.FirstOrDefault(s =>
                string.Equals(s.World.WorldName, worldName, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// Adopt a host-assigned world id for a client session and keep the id
        /// index consistent.
        /// </summary>
        public void RebindWorldId(WorldSession? session, Guid worldId)
        {
            if (session == null || worldId == Guid.Empty) return;
            if (session.Descriptor.WorldId == worldId) return;

            var oldId = session.Descriptor.WorldId;
            if (_byId.TryGetValue(oldId, out var current) && ReferenceEquals(current, session))
                _byId.Remove(oldId);

            session.RebindWorldId(worldId);
            _byId[worldId] = session;
        }

        /// <summary>Focus a world already registered with the root. Returns false when unknown.</summary>
        public bool FocusWorld(World? world)
        {
            if (world == null)
                return FocusSession(null);

            if (!_root.Worlds.Contains(world))
                return false;

            var session = EnsureSession(world);
            return FocusSession(session);
        }

        public bool FocusWorld(string worldName)
        {
            var found = _root.Worlds.FirstOrDefault(w =>
                string.Equals(w.WorldName, worldName, StringComparison.OrdinalIgnoreCase));
            return found != null && FocusWorld(found);
        }

        /// <summary>
        /// Focus one session, clearing the previous focus. Focus only changes the
        /// stored input; <see cref="WorldSession.Reconcile"/> decides whether the
        /// session becomes visible, simulated, or subscribed.
        /// </summary>
        public bool FocusSession(WorldSession? session)
        {
            if (session != null && !_sessions.Contains(session))
                return false;

            if (ReferenceEquals(_focused, session))
            {
                ReconcileAll();
                return true;
            }

            if (_focused != null)
                _focused.IsFocused = false;

            _focused = session;

            if (_focused != null)
            {
                _focused.IsFocused = true;

                // A world focused after networking was set up still needs to be
                // tracked. Do not untrack the previous world: hidden worlds keep
                // their subscriptions and replication. The legacy global tracker
                // only sees sessions that opted into replication.
                if (_focused.SyncEnabled)
                {
                    var tracker = _root.Registry.Get<DirtyTracker>("DirtyTracker");
                    tracker?.TrackWorld(_focused.World);
                }
            }

            ReconcileAll();
            _root.MarkRenderDirty();
            FocusChanged?.Invoke(_focused);
            return true;
        }

        /// <summary>Recompute every session after a stored input changed.</summary>
        public void ReconcileAll()
        {
            SyncWorlds();
            foreach (var session in _sessions.ToArray())
                session.Reconcile();
        }

        /// <summary>
        /// Close a session. Hosted worlds with players require confirmation unless
        /// authority is handed off or moved to a headless host.
        /// </summary>
        public WorldCloseResult Close(WorldSession? session, WorldCloseOptions? options = null)
        {
            if (session == null) return WorldCloseResult.NotFound;
            if (session.IsPersistent) return WorldCloseResult.Unsupported;

            options ??= new WorldCloseOptions();

            if (options.Mode == WorldCloseMode.HandoffTo)
            {
                if (options.Handoff == null) return WorldCloseResult.Unsupported;
                options.Handoff(session);
            }
            else if (options.Mode == WorldCloseMode.MoveToHeadless)
            {
                if (options.MoveToHeadless == null) return WorldCloseResult.Unsupported;
                options.MoveToHeadless(session);
            }
            else if (session.Authority == WorldAuthority.Hosted &&
                     session.PlayersConnected > 0 &&
                     !options.Confirmed)
            {
                return WorldCloseResult.RequiresConfirmation;
            }

            var wasFocused = ReferenceEquals(_focused, session) || session.IsFocused;
            session.Link?.Close(session, options.Mode);
            if (session.Link is IDisposable link)
                link.Dispose();

            session.IsFocused = false;
            if (wasFocused)
                _focused = null;

            _sessions.Remove(session);
            _byWorld.Remove(session.World);
            _byId.Remove(session.Descriptor.WorldId);
            session.World.NameChanged -= OnWorldNameChanged;
            session.ClearAllReplicationSuppression();
            _root.Worlds.Remove(session.World);

            var tracker = _root.Registry.Get<DirtyTracker>("DirtyTracker");
            tracker?.UntrackWorld(session.World);
            session.Dirty.UntrackWorld(session.World);
            session.Sync.Dispose();

            // Detach before the tree loses its last reference: components own
            // event subscriptions, script runtimes and backend resources (Bepu
            // bodies) that must be released with the world.
            session.World.DetachAll();

            if (options.ClearWorld)
                session.World.ReplaceFrom(new World(session.World.WorldName));

            ReconcileAll();
            _root.MarkRenderDirty();
            WorldClosed?.Invoke(session);
            if (wasFocused)
                FocusChanged?.Invoke(_focused);

            return options.Mode == WorldCloseMode.Leave
                ? WorldCloseResult.Left
                : WorldCloseResult.Closed;
        }

        /// <summary>
        /// Keep sessions in sync with direct <see cref="GameRoot.Worlds"/> edits.
        /// A world added directly gets a paused local session; a world removed
        /// directly loses its session.
        /// </summary>
        private void SyncWorlds()
        {
            foreach (var world in _root.Worlds.ToArray())
            {
                if (!_byWorld.ContainsKey(world))
                    EnsureSession(world);
            }

            foreach (var session in _sessions.ToArray())
            {
                if (session.IsPersistent) continue;
                if (_root.Worlds.Contains(session.World)) continue;

                bool wasFocused = ReferenceEquals(_focused, session) || session.IsFocused;
                if (wasFocused)
                    _focused = null;
                session.IsFocused = false;

                _sessions.Remove(session);
                _byWorld.Remove(session.World);
                _byId.Remove(session.Descriptor.WorldId);
                session.World.NameChanged -= OnWorldNameChanged;
                session.ClearAllReplicationSuppression();
                _root.Registry.Get<DirtyTracker>("DirtyTracker")?.UntrackWorld(session.World);
                session.Dirty.UntrackWorld(session.World);
                if (session.Link is IDisposable link)
                    link.Dispose();
                session.Sync.Dispose();

                // Same teardown as Close: a world removed from GameRoot.Worlds
                // directly still has live components and backend bodies.
                session.World.DetachAll();
                WorldClosed?.Invoke(session);
                if (wasFocused)
                    FocusChanged?.Invoke(_focused);
            }
        }
    }
}

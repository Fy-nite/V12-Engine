using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Drawing;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Xml.Linq;
using System.IO;
using Serilog;
using V12.Core.Core.Interfaces;
using V12.Core.NetworkCable;
using V12.Core.Networking;
using V12.Core.Registry;
using V12.Core.Input;
using V12.Core.Introspection;
using V12.Core.Modules;
using V12.Core.Rendering;
using V12.Core.Timing;
using V12.Core.UI;
using V12.Components.UI;
using V12.Components;
using V12.Components.Renderables;
using V12.Core.GamePak;
using V12.Core.Diagnostics;
using V12.Core.Interfaces;
using V12.Core.Interfaces.Physics;
using V12.Core.Interfaces.Renderer;
using V12.Core.References;
using RenderLayers = V12.Rendering.RenderLayers;
using V12.WorldML;
namespace V12.Core
{
    /// <summary>
    /// The GameRoot class serves as the central entry point for the game, managing the overall game state and coordinating interactions between various components and systems. It is responsible for initializing the game world, handling game logic, and facilitating communication between different parts of the game architecture. The GameRoot class may also manage resources, handle user input, and oversee the main game loop to ensure smooth gameplay.
    /// </summary>
    public partial class GameRoot : IRenderFrameSource
    {
        /// <summary>
        /// Raised when a NetworkClient instance is registered via SetupNetworking.
        /// Handlers receive the registered NetworkClient.
        /// </summary>
        public event Action<V12.Core.NetworkCable.NetworkClient?>? OnNetworkClientRegistered;

        /// <summary>
        /// Serilog logger for the engine. Call <see cref="ConfigureLogging"/> once
        /// before creating the first GameRoot to set the minimum level and sinks.
        /// </summary>
        public static ILogger Log { get; private set; } = Serilog.Log.Logger;

        /// <summary>True once <see cref="ConfigureLogging"/> has been called; hosts can
        /// use this to avoid reconfiguring (and dropping) an existing sink setup.</summary>
        public static bool LoggingConfigured { get; private set; }

        /// <summary>
        /// Configure the global Serilog logger used by the engine. Call once at
        /// startup before creating a <see cref="GameRoot"/> instance.
        /// When not called, the default logger writes to the console at Information.
        /// </summary>
        /// <param name="minimumLevel">Global minimum log level.</param>
        /// <param name="configure">Optional extra configuration (add sinks, enrichers, etc.).</param>
        public static void ConfigureLogging(
            Serilog.Events.LogEventLevel minimumLevel = Serilog.Events.LogEventLevel.Information,
            Action<LoggerConfiguration>? configure = null)
        {
            var config = new LoggerConfiguration()
                .MinimumLevel.Is(minimumLevel)
                .WriteTo.Sink(V12.Core.Diagnostics.RecentLogSink.Instance)
                .WriteTo.Console(
                    outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] {Message:lj}{NewLine}{Exception}");

            configure?.Invoke(config);

            Log = config.CreateLogger();
            Serilog.Log.Logger = Log;
            LoggingConfigured = true;
        }

        public List<World> Worlds = new List<World>();
        public static GameRoot Instance { get; private set; }

        /// <summary>
        /// Owns the live session around each world. Worlds added directly to
        /// <see cref="Worlds"/> get a paused local session; use the manager to
        /// focus, pin, or close them.
        /// </summary>
        public WorldManager WorldManager { get; }

        /// <summary>
        /// The currently focused world. Focus decides input, UI, and the main
        /// camera; it does not decide whether a world ticks or is replicated.
        /// Kept as a compatibility alias for <see cref="FocusedWorld"/>.
        /// </summary>
        public World? SelectedWorld => WorldManager.FocusedWorld;
           //public World UserSpace = new World("UserSpace"); // always open and active no matter what, contains the UI for being able to control the game and select worlds, etc. This world is not meant to be used for actual game content, but rather for the user interface and control of the game.
           //public World HomeWorld = new World("HomeWorld");

        /// <summary>
        /// Central service registry. Networking, DirtyTracker, and other engine services are registered here.
        /// </summary>
        public RegistryController Registry { get; } = new RegistryController("GameRoot");

        /// <summary>User-owned render textures (CPU-writable and/or camera targets),
        /// resolvable by name from views and materials.</summary>
        public RenderTextureRegistry RenderTextures { get; } = new();

        private readonly HashSet<string> _warnedRenderTextures = new(StringComparer.OrdinalIgnoreCase);

        private void WarnMissingRenderTexture(string name)
        {
            if (_warnedRenderTextures.Add(name))
                Log?.Warning("[GameRoot] No render texture named '{Name}' is registered.", name);
        }

        /// <summary>Loader responsible for discovering and managing game paks.</summary>
        public GamepackLoader Gamepaks { get; } = new GamepackLoader();

        /// <summary>
        /// Live scene read/command surface for out-of-process tooling (the
        /// introspection probe, editor tooling, tests). Snapshots are built on
        /// the tick thread; mutations are queued and applied at the tick
        /// boundary, so no outside thread ever touches a live component.
        /// </summary>
        public SceneIntrospection Introspection { get; }

        /// <summary>
        /// Opt-in module loader for tooling that is not referenced by the engine
        /// or the renderer. Nothing is loaded until a host calls
        /// <see cref="ModuleHost.Load"/> or <see cref="ModuleHost.LoadDirectory"/>,
        /// so a game launched without the flag carries no module code.
        /// </summary>
        public ModuleHost Modules { get; }

        /// <summary>
        /// The NetworkCables message bus used by this game instance.
        /// </summary>
        public NetworkCables Cables { get; } = new NetworkCables();

        /// <summary>
        /// Elements that persist across all worlds â€” never touched by WorldSync.
        /// The Player and PlayerCamera3D live here so world switches don't lose them.
        /// </summary>
        public World PersistentWorld { get; } = new World("__Persistent__");

        /// <summary>Convenience accessor for the local Player element in PersistentWorld.</summary>
        public IWorldElement? Player => PersistentWorld.Root.FirstOrDefault(e => e.Name == "Player");

        /// <summary>Fixed-step simulation clock. Hosts feed real frame delta into
        /// <see cref="Update"/>; gameplay always receives a constant step.</summary>
        public FixedStepClock Simulation { get; } = new();

        /// <summary>Seeded random source for deterministic gameplay. Reset it with
        /// <see cref="SetSimulationSeed"/> and capture <see cref="DeterministicRandom.State"/>
        /// for replay or rollback.</summary>
        public DeterministicRandom Random { get; } = new();

        /// <summary>Fixed simulation step size. Defaults to 60 Hz.</summary>
        public float FixedDeltaTime
        {
            get => Simulation.FixedDeltaTime;
            set => Simulation.FixedDeltaTime = value;
        }

        /// <summary>When true, real time advances but fixed simulation steps do not.</summary>
        public bool SimulationPaused
        {
            get => Simulation.IsPaused;
            set => Simulation.IsPaused = value;
        }

        /// <summary>Simulation speed multiplier. 1 is normal speed.</summary>
        public float TimeScale
        {
            get => Simulation.TimeScale;
            set => Simulation.TimeScale = value;
        }

        /// <summary>Fraction of a fixed step left for render interpolation.</summary>
        public float InterpolationAlpha => Simulation.Alpha;

        /// <summary>
        /// Interpolate captured element transforms between fixed steps using
        /// <see cref="InterpolationAlpha"/>. Off by default so a host opts into
        /// the presentation cost and the one-step visual latency. Gameplay and
        /// picking always use <see cref="IWorldElement.WorldTransform"/>.
        /// </summary>
        public bool RenderInterpolation { get; set; }

        /// <summary>Number of fixed simulation steps executed so far.</summary>
        public long SimulationTick => Simulation.Tick;

        /// <summary>Total simulated time. Advances only when a fixed step runs.</summary>
        public double SimulationTime => Simulation.SimulationTime;

        /// <summary>Wall time of the last whole <see cref="V12Tick"/> call.</summary>
        public double LastTickMilliseconds { get; private set; }

        /// <summary>Wall time of the last <see cref="Update"/> call.</summary>
        public double LastUpdateMilliseconds { get; private set; }

        /// <summary>Wall time of the last <see cref="FixedUpdate"/> step. Includes
        /// world, physics, audio and gameplay systems, not render submission.</summary>
        public double LastFixedUpdateMilliseconds { get; private set; }

        /// <summary>Smoothed fixed-step wall time. Useful for a live performance panel.</summary>
        public double AverageFixedUpdateMilliseconds { get; private set; }

        private int _pendingFixedSteps;

        /// <summary>
        /// Ask the next host update to run exactly <paramref name="count"/> fixed
        /// steps. This is how debugging tools implement "advance 10 ticks";
        /// the request is consumed on the host thread, never stepped from the
        /// caller.
        /// </summary>
        public void RequestFixedSteps(int count)
        {
            if (count <= 0) return;
            Interlocked.Add(ref _pendingFixedSteps, Math.Min(count, 10_000));
        }

        /// <summary>Engine-side metrics. Hosts add frame/GPU/draw-call metrics through
        /// an optional <see cref="V12.Core.Diagnostics.IPerformanceStats"/> service.</summary>
        public V12.Core.Diagnostics.PerformanceStatsSnapshot CaptureEnginePerformance()
            => new(
                UpdateMs: LastUpdateMilliseconds,
                FixedUpdateMs: AverageFixedUpdateMilliseconds,
                ManagedBytes: GC.GetTotalMemory(forceFullCollection: false),
                Renderer: RenderPipeline?.GetType().Name ?? "headless",
                Tick: SimulationTick);

        /// <summary>Raised after every fixed simulation step, after worlds and
        /// registry services have updated.</summary>
        public event Action<float>? OnFixedUpdate;

        /// <summary>Reset the deterministic random sequence for a new replay or session.</summary>
        public void SetSimulationSeed(ulong seed) => Random.Reset(seed);

        /// <summary>Reset the clock and the deterministic random sequence together.</summary>
        public void ResetSimulation(ulong seed = 0ul)
        {
            Simulation.Reset();
            Random.Reset(seed);
        }

        /// <summary>
        /// The physics backend the engine should use. Selects the highest-priority
        /// registered <see cref="IPhysicsBackend"/>, so games only register their
        /// systems instead of switching backends manually. A host can register a
        /// fallback; the backend with the highest priority wins.
        /// </summary>
        public IPhysicsBackend? PhysicsBackend =>
            Registry.GetAll<IPhysicsBackend>().OrderByDescending(b => b.Priority).FirstOrDefault();

        /// <summary>
        /// The host's pointer-capture service, or null when the host cannot
        /// capture (headless, tests, web). Games call <see cref="V12.Rendering.IMouseCapture.Capture"/>
        /// for relative look and <see cref="V12.Rendering.IMouseCapture.Release"/>
        /// for menus; the host owns what that means per platform.
        /// </summary>
        public V12.Rendering.IMouseCapture? MouseCapture =>
            Registry.Get<V12.Rendering.IMouseCapture>();

        /// <summary>Host window chrome and size, when the host registers it.</summary>
        public IWindowService? Window => Registry.Get<IWindowService>();

        /// <summary>Renderer counters and screen size, when the backend reports them.</summary>
        public IRendererStatus? RendererStatus => Registry.Get<IRendererStatus>();

        /// <summary>Renderer-neutral FPS and vsync controls, when the host provides them.</summary>
        public IPerformanceSettings? PerformanceSettings => Registry.Get<IPerformanceSettings>();

        /// <summary>How the UI design surface is mapped into the window, when the host provides it.</summary>
        public V12.Rendering.IUiPresentation? UiPresentation =>
            Registry.Get<V12.Rendering.IUiPresentation>();

        // â”€â”€ ECS-style query API â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€

        /// <summary>
        /// The simulated set. This keeps the old meaning of ActiveWorlds: systems
        /// that tick, search, or capture use this. The persistent world is always
        /// included when its session is simulating.
        /// </summary>
        public IEnumerable<World> ActiveWorlds => WorldManager.ActiveWorlds;

        /// <summary>The rendered set: focused or pinned sessions that are hydrated.</summary>
        public IEnumerable<World> VisibleWorlds => WorldManager.VisibleWorlds;

        /// <summary>Every session, including hidden and unhydrated ones.</summary>
        public IReadOnlyList<WorldSession> WorldSessions => WorldManager.Sessions;

        public WorldSession? FocusedSession => WorldManager.FocusedSession;
        public World? FocusedWorld => WorldManager.FocusedWorld;

        /// <summary>Find a session by world identity. Returns null when unknown.</summary>
        public WorldSession? FindWorldSession(World? world) => WorldManager.FindSession(world);
        public WorldSession? FindWorldSession(Guid worldId) => WorldManager.FindSession(worldId);

        /// <summary>Find the first element matching a predicate across all active worlds (recursive).</summary>
        public IWorldElement? FindElement(Func<IWorldElement, bool> predicate)
        {
            foreach (var w in ActiveWorlds)
            {
                var result = FindInWorld(w, predicate);
                if (result != null) return result;
            }
            return null;
        }

        /// <summary>
        /// Find an element in any hydrated session, including a hidden or remote
        /// world. Unlike <see cref="FindElement(Func{IWorldElement,bool})"/> this
        /// does not depend on the world being in the simulated set.
        /// </summary>
        public IWorldElement? FindElementInLoadedWorlds(Func<IWorldElement, bool> predicate)
        {
            foreach (var session in WorldSessions)
            {
                if (!session.Applied.Hydrated) continue;
                var result = FindInWorld(session.World, predicate);
                if (result != null) return result;
            }
            return null;
        }

        /// <summary>
        /// Find the first element matching a predicate inside one world only.
        /// Use this once more than one world is loaded; the global overload above
        /// searches only the simulated set and can return an element from another
        /// world.
        /// </summary>
        public IWorldElement? FindElement(World world, Func<IWorldElement, bool> predicate)
            => world == null ? null : FindInWorld(world, predicate);

        /// <summary>Find all elements matching a predicate inside one world only.</summary>
        public List<IWorldElement> FindElements(World world, Func<IWorldElement, bool> predicate)
        {
            var results = new List<IWorldElement>();
            if (world != null)
                CollectInWorld(world, predicate, results);
            return results;
        }

        /// <summary>Find an element by its stable authored UID inside one world.</summary>
        public IWorldElement? FindElementByUid(World world, Guid uid)
            => ReferenceResolver.FindElementByUid(world, uid);

        /// <summary>
        /// Snapshot of every open world session: canonical URI, name, live state,
        /// physics mask and sync flags. A pure read for tools and game code.
        /// </summary>
        public IReadOnlyList<WorldInfo> ListWorlds() => WorldManager.ListWorlds();

        /// <summary>
        /// Resolve a world URI (<c>world://{id|name|@focused|@persistent}</c>, or the
        /// <c>v12world://</c> alias) to a world. Pure read: never moves or reparents.
        /// </summary>
        public bool TryResolveWorldUri(string uri, out World? world)
            => WorldManager.TryResolveWorldUri(uri, out world);

        /// <summary>
        /// Resolve a world URI with an optional entity / component / property
        /// segment. Returns the element with its owning world; never reparents
        /// implicitly. Use <see cref="TransferElement"/> for an explicit move.
        /// </summary>
        public bool TryResolveUri(string uri, out WorldResolution resolution)
            => WorldManager.TryResolveUri(uri, out resolution);

        /// <summary>
        /// Explicit cross-world move: take <paramref name="element"/> out of its
        /// owning world (untracks it and drops it from the old world's index) and
        /// add it to <paramref name="targetWorld"/>, optionally under a parent in
        /// that world. Component instances are preserved. Requires the element and
        /// the target (and parent, when given) to be known to this root.
        /// </summary>
        public bool TransferElement(IWorldElement element, World targetWorld, IWorldElement? parent = null)
        {
            if (element == null || targetWorld == null) return false;
            if (parent != null && !ReferenceEquals(FindOwningWorld(parent), targetWorld)) return false;

            var source = FindOwningWorld(element);
            if (source != null && ReferenceEquals(source, targetWorld))
            {
                if (parent != null)
                {
                    if (!ReferenceEquals(element.Parent, parent))
                        parent.AddChild(element);
                }
                else if (element.Parent != null)
                {
                    // Same world, no parent: promote the nested element to a root.
                    targetWorld.AddElement(element);
                }
                return true;
            }

            if (source != null)
            {
                if (element.Parent != null)
                    element.Parent.RemoveChild(element);
                else
                    source.RemoveElement(element);
            }

            if (parent != null)
                parent.AddChild(element);
            else
                targetWorld.AddElement(element);

            return ReferenceEquals(FindOwningWorld(element), targetWorld);
        }

        /// <summary>Find all elements matching a predicate across all active worlds (recursive).</summary>
        public List<IWorldElement> FindElements(Func<IWorldElement, bool> predicate)
        {
            var results = new List<IWorldElement>();
            foreach (var w in ActiveWorlds)
                CollectInWorld(w, predicate, results);
            return results;
        }

        /// <summary>Find the first element with a component of type T across all active worlds.</summary>
        public IWorldElement? FindElementWithComponent<T>() where T : IComponent
        {
            foreach (var w in ActiveWorlds)
            {
                var el = w.FindElementWithComponentRecursive<T>();
                if (el != null) return el;
            }
            return null;
        }

        /// <summary>Find all elements with a component of type T across all active worlds.</summary>
        public List<IWorldElement> FindElementsWithComponent<T>() where T : IComponent
        {
            return FindElements(e => e.GetComponent<T>() != null);
        }

        /// <summary>Find the first component of type T across all active worlds.</summary>
        public T? FindComponent<T>() where T : IComponent
        {
            var el = FindElementWithComponent<T>();
            return el != null ? el.GetComponent<T>() : default;
        }

        /// <summary>Find all components of type T across all active worlds.</summary>
        public List<T> FindComponents<T>() where T : IComponent
        {
            var results = new List<T>();
            foreach (var el in FindElementsWithComponent<T>())
            {
                var comp = el.GetComponent<T>();
                if (comp != null) results.Add(comp);
            }
            return results;
        }

        /// <summary>
        /// Keep every simulating session's own tracker aware of a component added
        /// at runtime. Session replication deliberately owns a separate
        /// <c>DirtyTracker</c> per session (not the one in the registry), so the
        /// registry lookup in <c>Element.AddComponent</c> alone left runtime
        /// components unreplicated in session mode.
        /// </summary>
        /// <summary>
        /// Whether the legacy process-wide DirtyTracker should observe this
        /// element's components: never for local-only subtrees, and never for a
        /// world session that opted out of replication (<c>SyncEnabled=false</c>).
        /// Detached elements stay eligible so composing a tree before attaching it
        /// behaves as before.
        /// </summary>
        internal bool AllowsLegacySyncTracking(IWorldElement element)
        {
            if (element == null) return false;
            if (V12.Components.LocalOnlyComponent.IsExcludedFromSync(element)) return false;
            var world = FindOwningWorld(element);
            if (world == null) return true;
            var session = FindWorldSession(world);
            return session is null || session.SyncEnabled;
        }

        internal void TrackComponentForSessions(IWorldElement owner, IComponent component)
        {
            try
            {
                // Strict ownership: a detached element belongs to no world and
                // must not be tracked into whichever world happens to be focused.
                var world = FindOwningWorld(owner);
                if (world == null) return;
                // Local-only subtrees never replicate, not even components added
                // after the subtree was attached.
                if (V12.Components.LocalOnlyComponent.IsExcludedFromSync(owner)) return;
                foreach (var session in WorldManager.Sessions)
                {
                    if (!ReferenceEquals(session.World, world)) continue;
                    if (session.Authority == WorldAuthority.Remote) continue;
                    if (!session.SyncEnabled) continue;
                    session.Dirty.TrackComponent(component, owner);
                }
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "TrackComponentForSessions failed for {Component}", component?.Name);
            }
        }

        /// <summary>Session-tracker twin of the registry tracker's removal broadcast.</summary>
        internal void RemoveComponentForSessions(IWorldElement owner, IComponent component)
        {
            try
            {
                var world = FindOwningWorld(owner);
                if (world == null) return;
                foreach (var session in WorldManager.Sessions)
                {
                    if (!ReferenceEquals(session.World, world)) continue;
                    if (session.Authority == WorldAuthority.Remote) continue;
                    session.Dirty.UntrackComponent(component);
                    if (!session.SyncEnabled) continue;
                    if (V12.Components.LocalOnlyComponent.IsExcludedFromSync(owner)) continue;
                    session.Dirty.NotifyComponentRemoved(owner, component);
                }
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "RemoveComponentForSessions failed for {Component}", component?.Name);
            }
        }

        /// <summary>Determine which world an element belongs to by checking its root.</summary>
        public World? GetWorldForElement(IWorldElement element)
        {
            if (element == null) return null;

            // Walk up to root
            var top = element;
            while (top.Parent != null)
                top = top.Parent;

            // Check _elementsById which indexes all elements (root + children)
            if (PersistentWorld._elementsById.ContainsKey(top.Id))
                return PersistentWorld;

            foreach (var w in Worlds)
            {
                if (w._elementsById.ContainsKey(top.Id))
                    return w;
            }

            return SelectedWorld;
        }

        /// <summary>
        /// The world that actually owns <paramref name="element"/>, or null when it
        /// is not attached to any world. Unlike <see cref="GetWorldForElement"/>
        /// this never falls back to the focused world, so callers can tell "not
        /// attached yet" from "belongs somewhere else".
        /// </summary>
        public World? FindOwningWorld(IWorldElement element)
        {
            if (element == null) return null;

            var top = element;
            while (top.Parent != null)
                top = top.Parent;

            if (PersistentWorld.ContainsElement(top)) return PersistentWorld;

            foreach (var world in Worlds)
                if (world.ContainsElement(top))
                    return world;

            return null;
        }

        private static IWorldElement? FindInWorld(World world, Func<IWorldElement, bool> predicate)
        {
            foreach (var el in world.Root)
            {
                if (predicate(el)) return el;
                var found = FindInChildren(el, predicate);
                if (found != null) return found;
            }
            return null;
        }

        private static IWorldElement? FindInChildren(IWorldElement parent, Func<IWorldElement, bool> predicate)
        {
            foreach (var child in parent.Children)
            {
                if (predicate(child)) return child;
                var found = FindInChildren(child, predicate);
                if (found != null) return found;
            }
            return null;
        }

        private static void CollectInWorld(World world, Func<IWorldElement, bool> predicate, List<IWorldElement> results)
        {
            foreach (var el in world.Root)
            {
                if (predicate(el)) results.Add(el);
                CollectInChildren(el, predicate, results);
            }
        }

        private static void CollectInChildren(IWorldElement parent, Func<IWorldElement, bool> predicate, List<IWorldElement> results)
        {
            foreach (var child in parent.Children)
            {
                if (predicate(child)) results.Add(child);
                CollectInChildren(child, predicate, results);
            }
        }

        private Thread? _networkingThread;
        private CancellationTokenSource? _networkingCts;
        // Core-managed desktop dashboard (frontend-agnostic)
        private IDashboard? _dashboard;
        private IInputHandler? _dashboardHandler;
        /// <summary>
        /// Host-supplied presentation step. <see cref="V12Tick"/> runs the
        /// simulation, then calls this exactly once per rendered frame. The
        /// engine owns no renderer and has no packet/UI feed of its own; a host
        /// that wants frames assigns a pipeline (NovaV2 does, and a snapshot
        /// backend such as TwoDog can too). Null means simulation only.
        /// </summary>
        public IRenderFramePipeline? RenderPipeline { get; set; }

        /// <summary>
        /// Set to true whenever a world element or component changes in a way
        /// that affects rendering (transform, mesh data, material, add/remove).
        /// V12Tick only builds and sends a RenderPacket when this is true.
        /// </summary>
        private bool _renderDirty = true;

        /// <summary>
        /// Set when something that affects the captured UI model changed. This is
        /// deliberately separate from <see cref="_renderDirty"/>: a moving camera
        /// needs a new 3D frame but must not force a full UI recapture. Hosts that
        /// cache the last <c>UIFrame</c> can reuse it while this stays false.
        /// </summary>
        private bool _uiDirty = true;

        /// <summary>Worlds updated by the current fixed step. Reused to keep the
        /// pose-capture pass and the update pass on one world list.</summary>
        private readonly List<World> _steppedWorlds = new();

        /// <summary>Remote worlds ticked by the replica pass this fixed step.
        /// They need their own pose capture: they never enter the simulated set,
        /// so without this the presented pose would stay at the last local step.</summary>
        private readonly List<World> _replicaWorlds = new();

        /// <summary>
        /// Mark the render snapshot as stale. Called by <see cref="Element.MarkDirty"/>
        /// and <see cref="ComponentBase.MarkDirty"/> on any render-affecting change.
        /// Safe to call from any thread; <see cref="ConsumeRenderDirty"/> is the
        /// single consumer that atomically clears it.
        /// </summary>
        public void MarkRenderDirty()
        {
            Interlocked.Exchange(ref _renderDirty, true);
            Interlocked.Exchange(ref _uiDirty, true);
        }

        /// <summary>
        /// Mark a 3D-only change that needs a new render frame but does not change
        /// the UI model. Transform, mesh, material and camera changes use this so
        /// a moving scene does not force every UI element to be captured again.
        /// </summary>
        public void MarkRenderOnlyDirty() => Interlocked.Exchange(ref _renderDirty, true);

        /// <summary>Explicit UI invalidation. Equivalent to <see cref="MarkRenderDirty"/>
        /// and kept as a named entry point so hosts and UI code read clearly.</summary>
        public void MarkUiDirty() => MarkRenderDirty();

        /// <summary>
        /// Atomically read and clear the render-dirty flag. Returns true when at
        /// least one render-affecting change happened since the previous call.
        /// Used by hosts (e.g. <c>V12Runtime</c>) to skip the full frame capture
        /// on idle/static frames.
        /// </summary>
        public bool ConsumeRenderDirty() => Interlocked.Exchange(ref _renderDirty, false);

        /// <summary>
        /// Atomically read and clear the UI-dirty flag. Hosts use this to decide
        /// whether to call <see cref="CaptureUI"/> and re-lay-out Paper, or reuse
        /// the previous captured frame while only the 3D scene changed.
        /// </summary>
        public bool ConsumeUiDirty() => Interlocked.Exchange(ref _uiDirty, false);

        /// <summary>
        /// Non-consuming peek at the UI-dirty flag. Hosts that coalesce UI
        /// rebuilds (see <c>FrameHost.UiRebuildMinIntervalSeconds</c>) check
        /// this to decide whether a capture is due without clearing the flag
        /// for a later frame.
        /// </summary>
        public bool UiDirty => Volatile.Read(ref _uiDirty);

        /// <summary>
        /// Command-line switches for this run. The host may replace this with a
        /// platform-specific view (Godot's user args, for example) before gamepaks
        /// initialize. Gamepaks read it through <c>GameRoot.Instance.LaunchArguments</c>.
        /// </summary>
        public LaunchArguments LaunchArguments { get; set; } = V12.Core.LaunchArguments.FromProcess();

        public GameRoot() {
            WorldManager = new WorldManager(this);
            Registry.Register("WorldManager", WorldManager);
            Introspection = new SceneIntrospection(this);
            Modules = new ModuleHost(this);

            //Worlds.Add(UserSpace);
            //Worlds.Add(HomeWorld);
            // Default to the first created world as the focused world
            //SelectedWorld = HomeWorld;
            Templates["empty"] = (name) => new World(name);
            //Templates["default"] = (name) => new V12.WorldML.WorldMLParser().Parse(ReadResource("V12.Templates.Default.xml"));
            //Templates["Gridspace"] = (name) => new V12.WorldML.WorldMLParser().Parse(ReadResource("V12.Templates.Gridspace.xml"));
            Templates["HotReload"] = (name) => {
                var world = new World(name);
                var reloader = new V12.Core.Networking.WorldXmlHotReloader(world);
                reloader.Initialize();
                Registry.Register($"HotReloader_{name}", reloader);
                return world;
            };

            Registry.Register("NetworkCables", Cables);
            // Register core InputService so glue code can forward platform input
            var inputService = new V12.Core.Input.InputService();
            Registry.Register("InputService", inputService);

            // Game-side audio bridge. It resolves "IAudioEngine" when Initialize runs;
            // hosts register their backend before calling GameRoot.Initialize().
            Registry.Register("AudioSystem", new V12.Core.Audio.AudioSystem());

            // C# DSP overlay. Managed sources render in managed code and feed one
            // native stream channel per bus, so native bus gain/mute/solo and the
            // master still apply without touching the backend's DSP.
            Registry.Register("ManagedAudioSystem", new V12.Core.Audio.ManagedAudioSystem());

            // Networked voice. It resolves "AudioSystem" and "IAudioEngine" when it
            // initializes, and stays idle until a world session has a NetworkWorldLink
            // and the scene has a VoiceMicrophoneComponent.
            Registry.Register("VoiceSystem", new V12.Core.Audio.VoiceSystem());
     
            // XRTrackingService is registered by the renderer (e.g. TwoDog)
            // when XR mode is active. PlayerComponent finds head/hand elements
            // by looking for XRHeadComponent / XRHandComponent on children.
            // Register a default in-engine UIBuilder so dashboards can build
            // UI as world elements which frontends will sync and render.
            try
            {
                var uiBuilder = new UIBuilder();
                Registry.Register("UIBuilder", uiBuilder);
            }
            catch { }

            // UI is opt-in: the Paper implementation lives in V12.Paper, which
            // the engine must not reference. Hosts register their own
            // "IUIRenderer" / IUiSource before Initialize.

            Instance = this;

            // Tracy: name the main thread and emit build info as soon as the first GameRoot
            // exists. V12Profiler is compile-time gated â€” these are no-ops unless TRACY is defined
            // (Debug / ExportDebug via pack-purr's TRACY constant).
            V12Profiler.SetThreadName("V12 Main");
            V12Profiler.AppInfo($"V12 Engine TRACY build - PID {Environment.ProcessId} - {DateTime.UtcNow:O}");
            if (V12Profiler.IsEnabled)
                Log.Information("[GameRoot] Tracy profiler enabled (IsEnabled=true) - connect with Tracy viewer");
        }

        public string ReadResource(string name)
        {
            using (Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(name))
            {
                if (stream == null)
                {
                    Log.Warning("Resource '{Name}' not found.", name);
                    return "";
                }
                using (StreamReader reader = new StreamReader(stream))
                {
                    string result = reader.ReadToEnd();
                    return result;
                }
            }
        }
        public void Initialize()
        {
            using var _zone = V12Profiler.BeginZone("GameRoot.Initialize", V12Profiler.Colors.Engine);
#if DEBUG
            foreach (var World in Worlds)
            {
                Log.Debug("Initializing world: {WorldName}", World.WorldName);
            }
            
#endif
            foreach (var service in Registry.GetAll<IGameService>().ToArray())
                service.Initialize(this);

            StartNetworkingThread();
            SetupUI();
        }

        /// <summary>
        /// Discover, initialize, and start game paks from the given directory.
        /// Call after <see cref="Initialize"/> so that platform services are already registered.
        /// </summary>
        public void LoadGamepacks(string directory)
        {
            using var _zone = V12Profiler.BeginZone("GameRoot.LoadGamepacks", V12Profiler.Colors.Engine);
            Log.Information("Loading gamepaks from '{Directory}'...", directory);
            var countBefore = Gamepaks.Gamepaks.Count;
            Gamepaks.LoadFromDirectory(directory);
            var discovered = Gamepaks.Gamepaks.Count - countBefore;
            if (discovered > 0)
            {
                Log.Information("Initializing {Count} newly discovered gamepak(s)...", discovered);
                Gamepaks.InitializeAll();
            }
            Log.Information("{Count} gamepak(s) loaded.", Gamepaks.Gamepaks.Count);
        }

        /// <summary>
        /// Load, initialize, and start all game paks from a .NET assembly in one call.
        /// Use this to embed a game pak directly in your application without scanning
        /// a directory of DLLs.
        /// </summary>
        /// <param name="assembly">The assembly containing IV12Gamepack implementations.</param>
        /// <returns>The number of game paks discovered and started.</returns>
        public int LoadGamepacksFromAssembly(Assembly assembly)
        {
            using var _zone = V12Profiler.BeginZone("GameRoot.LoadGamepacksFromAssembly", V12Profiler.Colors.Engine);
            Log.Information("Loading gamepaks from assembly '{Assembly}'...", assembly.GetName().Name);
            var count = Gamepaks.LoadAndStart(assembly);
            Log.Information("{Count} gamepak(s) loaded from assembly.", count);
            return count;
        }

        /// <summary>
        /// Load, initialize, and start a single game pak by name from an already-loaded assembly.
        /// </summary>
        /// <param name="assembly">The assembly to scan.</param>
        /// <param name="pakName">The exact or case-insensitive name of the game pak to load.</param>
        /// <returns>The game pak instance if found and started, null otherwise.</returns>
        public IV12Gamepack? LoadGamepackByName(Assembly assembly, string pakName)
        {
            using var _zone = V12Profiler.BeginZone("GameRoot.LoadGamepackByName", V12Profiler.Colors.Engine);
            Log.Information("Loading gamepak '{Name}' from assembly '{Assembly}'...", pakName, assembly.GetName().Name);
            Gamepaks.LoadFromAssembly(assembly);
            if (Gamepaks.InitializeAndStartByName(pakName))
            {
                var pak = Gamepaks.FindByName(pakName);
                Log.Information("Gamepak '{Name}' loaded and started successfully.", pakName);
                return pak;
            }
            Log.Warning("Gamepak '{Name}' not found or failed to start.", pakName);
            return null;
        }

        
        public void V12Tick(float deltaTime = 1f / 60f)
        {
            long started = Stopwatch.GetTimestamp();
            using var _tracyTick = V12Profiler.BeginZone("V12Tick", V12Profiler.Colors.Engine);

            // Run full game update (worlds, services, dashboard)
            using (V12Profiler.BeginZone("GameRoot.Update", V12Profiler.Colors.World))
                Update(deltaTime);
                
            // Presentation is a host concern. The engine orders the host's
            // pipeline after simulation; it never resolves or calls a renderer
            // itself. The pipeline owns capture, dirty checks, frame build and
            // submit (see IRenderFramePipeline).
            using (V12Profiler.BeginZone("GameRoot.RenderFrame", V12Profiler.Colors.Capture))
                RenderPipeline?.Render(deltaTime);

            V12Profiler.FrameMark();
            LastTickMilliseconds = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        }

        /// <summary>
        /// Build the legacy packet feed from the current world. The engine loop
        /// no longer calls this: a packet-based backend drives its own host loop
        /// and asks for a packet here. New backends consume <see cref="CaptureFrame"/>
        /// through an <see cref="IRenderFramePipeline"/>.
        /// </summary>
        public RenderPacket BuildRenderPacket()
        {
            using var _zone = V12Profiler.BeginZone("Build RenderPacket", V12Profiler.Colors.Capture);
            var packet = new RenderPacket();
            // One MeshDraw per element. GetAllRenderablesWithViewports
            // yields both a MeshRendererComponent and its wrapped MeshComponent;
            // drawing both double-submits the geometry.
            var meshEntries = GetAllRenderablesWithViewports()
                .Where(x => x.Renderable is IMeshRenderable)
                .GroupBy(x => x.Element.Id);

            foreach (var group in meshEntries)
            {
                var entry = group.FirstOrDefault(x => x.Renderable is V12.Components.Renderables.MeshRendererComponent);
                if (entry.Element == null) entry = group.First();
                var el = entry.Element;
                var mesh = (IMeshRenderable)entry.Renderable;
                var viewportId = entry.ViewportId;

                // Packet materials must carry the same data as the snapshot
                // path: a renderer that consumes only the packet would otherwise
                // never see the element's MaterialComponent.
                var mat = el.GetComponent<V12.Components.MaterialComponent>();
                var albedo = System.Drawing.Color.White;
                var metallic = 0.05f;
                var roughness = 0.75f;
                var uvOffset = System.Numerics.Vector2.Zero;
                var uvScale = System.Numerics.Vector2.One;
                string? texturePath = null;
                string? normalPath = null;
                string? metallicPath = null;
                string? roughnessPath = null;
                string? emissionPath = null;
                bool unlit = false;
                bool noDepthTest = false;
                var blend = MaterialBlendMode.Opaque;

                if (mat != null)
                {
                    albedo = System.Drawing.Color.FromArgb(
                        (int)Math.Round(mat.A * 255f),
                        (int)Math.Round(mat.R * 255f),
                        (int)Math.Round(mat.G * 255f),
                        (int)Math.Round(mat.B * 255f));
                    metallic = mat.Metallic;
                    roughness = mat.Roughness;
                    uvOffset = new System.Numerics.Vector2(mat.Uv1OffsetX, mat.Uv1OffsetY);
                    uvScale = new System.Numerics.Vector2(mat.Uv1ScaleX, mat.Uv1ScaleY);
                    texturePath = mat.AlbedoTexture ?? mat.TextureUrl;
                    normalPath = mat.NormalTexture;
                    metallicPath = mat.MetallicTexture;
                    roughnessPath = mat.RoughnessTexture;
                    emissionPath = mat.EmissionTexture;
                    unlit = mat.Unlit;
                    noDepthTest = mat.NoDepthTest;
                    if (mat.A < 0.999f)
                        blend = MaterialBlendMode.Transparent;
                }


                packet.Meshes.Add(new MeshDraw
                {
                    ElementId = el.Id,
                    Mesh = mesh,
                    ViewportId = viewportId,
                    Active = true,
                    HasWorld = true,
                    World = ElementPlacement.RenderWorldMatrix(el),
                    Albedo = albedo,
                    Metallic = metallic,
                    Roughness = roughness,
                    AmbientOcclusion = 1f,
                    Specular = 0.5f,
                    NormalScale = 1f,
                    AlphaCutoff = 0.5f,
                    BlendMode = blend,
                    Unlit = unlit,
                    NoDepthTest = noDepthTest,
                    UvOffset = uvOffset,
                    UvScale = uvScale,
                    TexturePath = texturePath,
                    NormalTexturePath = normalPath,
                    MetallicTexturePath = metallicPath,
                    RoughnessTexturePath = roughnessPath,
                    EmissionTexturePath = emissionPath,
                    CastShadows = true,
                    ReceiveShadows = true,
                });
            }

            // Hierarchy mirror: every element's local placement so renderers
            // mirror the V12 tree (placement decisions live here, never in
            // renderer code).
            void CollectNodes(IWorldElement element)
            {
                if (element == null) return;
                packet.Nodes.Add(new NodePlacement
                {
                    ElementId = element.Id,
                    ParentId = element.Parent?.Id ?? 0,
                    Local = ElementPlacement.ElementLocalMatrix(element),
                });
                if (element.Children != null)
                    foreach (var child in element.Children.ToArray())
                        CollectNodes(child);
            }
            foreach (var world in ActiveWorlds)
            {
                foreach (var rootEl in world.Root.ToArray())
                    CollectNodes(rootEl);
            }

            return packet;
        }

        /// <summary>
        /// Capture the current UI â€” screen-space <see cref="V12.Components.UI.CanvasComponent"/>
        /// subtrees and their widget components â€” into a <see cref="UIFrame"/> for
        /// the host's frame pipeline. Widgets are keyed by element id for backend
        /// reconciliation.
        /// </summary>
        public UIFrame CaptureUI()
        {
            using var _zone = V12Profiler.BeginZone("GameRoot.CaptureUI", V12Profiler.Colors.Runtime);
            var frame = new UIFrame();

            // Screen-space UI follows what is visible, not every simulated world.
            foreach (var world in VisibleAndPersistentWorlds())
            {
                world.Lock.EnterReadLock();
                try
                {
                    foreach (var root in world.Root.ToArray())
                        CaptureUICanvases(root, frame);
                }
                finally { world.Lock.ExitReadLock(); }
            }

            // The UIBuilder root is a free-standing element (never added to a World), so it is
            // not reached by the world walk above â€” include it explicitly.
            if (Registry.Get("UIBuilder")?.ServiceInstance is IUIBuilder builder && builder.Root is IWorldElement builderRoot)
                CaptureUICanvases(builderRoot, frame);

            return frame;
        }

        /// <summary>
        /// Capture one specific world's screen-space UI. Hosts that render a
        /// dedicated UI world into their own Paper instance use this instead of
        /// <see cref="CaptureUI()"/>.
        /// </summary>
        public UIFrame CaptureUI(World world)
        {
            using var _zone = V12Profiler.BeginZone("GameRoot.CaptureUI(world)", V12Profiler.Colors.Runtime);
            var frame = new UIFrame();
            if (world == null) return frame;
            world.Lock.EnterReadLock();
            try
            {
                foreach (var root in world.Root.ToArray())
                    CaptureUICanvases(root, frame);
            }
            finally { world.Lock.ExitReadLock(); }
            return frame;
        }

        private void CaptureUICanvases(IWorldElement element, UIFrame frame)
        {
            using var _zone = V12Profiler.BeginZone("GameRoot.CaptureUICanvases", V12Profiler.Colors.Runtime);
            if (element?.Components == null || !element.Active) return;

            var canvas = element.GetComponent<V12.Components.UI.CanvasComponent>();
            if (canvas != null)
            {
                if (canvas.Active)
                    CaptureCanvas(element, canvas, frame);
                return;
            }

            foreach (var child in element.Children.ToArray())
                CaptureUICanvases(child, frame);
        }

        private void CaptureCanvas(IWorldElement canvasElement, V12.Components.UI.CanvasComponent canvas, UIFrame frame)
        {
            using var _zone = V12Profiler.BeginZone("GameRoot.CaptureCanvas", V12Profiler.Colors.Runtime);
            frame.Nodes.Add(new UINode
            {
                Id = canvasElement.Id,
                ParentId = 0,
                Name = canvasElement.Name ?? "Canvas",
                Kind = UIWidgetKind.Canvas,
                ScreenSpace = canvas.ScreenSpace,
                Width = canvas.Width,
                Height = canvas.Height,
                AnchorX = canvas.AnchorX,
                AnchorY = canvas.AnchorY,
                Overlay = canvas.ScreenSpace && canvas.Overlay,
                Layer = canvas.Priority,
                Interactive = canvas.Interactive,
                WorldShader = canvas.WorldShader ?? string.Empty,
            });

            foreach (var child in canvasElement.Children.ToArray())
                CaptureUIWidgets(child, canvasElement.Id, frame);
        }

        private void CaptureUIWidgets(IWorldElement element, long parentId, UIFrame frame)
        {
            using var _zone = V12Profiler.BeginZone("GameRoot.CaptureUIWidgets", V12Profiler.Colors.Runtime);
            if (element?.Components == null || !element.Active) return;

            // A nested canvas starts its own root subtree.
            var nestedCanvas = element.GetComponent<V12.Components.UI.CanvasComponent>();
            if (nestedCanvas != null)
            {
                CaptureCanvas(element, nestedCanvas, frame);
                return;
            }

            long childParent = parentId;
            var node = BuildUINode(element);
            if (node != null)
            {
                node.ParentId = parentId;
                frame.Nodes.Add(node);
                childParent = node.Id;
            }

            foreach (var child in element.Children.ToArray())
                CaptureUIWidgets(child, childParent, frame);
        }

        private UINode? BuildUINode(IWorldElement element)
        {
            using var _zone = V12Profiler.BeginZone("GameRoot.BuildUINode", V12Profiler.Colors.Runtime);
            var node = new UINode { Id = element.Id, Name = element.Name ?? "" };

            var style = element.GetComponent<V12.Components.UI.UIStyleComponent>();
            if (style != null)
            {
                node.StyleHint = style.StyleHint ?? "";
                node.Flat = style.Flat;
                node.Anchor = style.Anchor ?? "";
                node.TranslateY = style.TranslateY;
            }

            var layout = element.GetComponent<V12.Components.UI.LayoutElementComponent>();
            if (layout != null)
            {
                node.MinWidth = layout.MinWidth; node.PreferredWidth = layout.PreferredWidth; node.FlexibleWidth = layout.FlexibleWidth;
                node.MinHeight = layout.MinHeight; node.PreferredHeight = layout.PreferredHeight; node.FlexibleHeight = layout.FlexibleHeight;
            }

            if (element.GetComponent<V12.Components.UI.TabPageComponent>() is { } tabPage)
            {
                node.TabIndex = tabPage.Index;
                node.TabTitle = tabPage.Title ?? "";
            }

            if (element.GetComponent<V12.Components.UI.AxisGizmoComponent>() is { } gizmo)
            {
                node.Kind = UIWidgetKind.AxisGizmo;
                node.GizmoAxes = gizmo.Axes;
                node.GizmoRadius = gizmo.Radius;
                return node;
            }
            if (element.GetComponent<V12.Components.UI.PieMenuComponent>() is { } pie)
            {
                node.Kind = UIWidgetKind.PieMenu;
                node.Width = pie.Width; node.Height = pie.Height;
                node.Absolute = pie.Absolute;
                node.OffsetX = pie.OffsetX;
                node.OffsetY = pie.OffsetY;
                node.PieColors.AddRange(pie.SliceColors);
                node.PieSelectedIndex = pie.SelectedIndex;
                node.PieStartAngleDegrees = pie.StartAngleDegrees;
                node.PieGapDegrees = pie.GapDegrees;
                node.PieCornerRadius = pie.CornerRadius;
                node.PieInnerRadius = pie.InnerRadius;
                node.PieOuterRadius = pie.OuterRadius;
                node.PieSliceColor = pie.SliceColor;
                node.PieSelectedColor = pie.SelectedColor;
                node.PieBorderColor = pie.BorderColor;
                node.PieSelectedBorderColor = pie.SelectedBorderColor;
                node.PieSelectedBorderWidth = pie.SelectedBorderWidth;
                node.BorderWidth = pie.BorderWidth;
                node.OnSelected = pie.SliceClicked;
                return node;
            }
            if (element.GetComponent<V12.Components.UI.ButtonComponent>() is { } button)
            {
                node.Kind = UIWidgetKind.Button;
                node.Text = button.Label;
                node.ExtrusionDepth = button.ExtrusionDepth;
                node.OnClick = button.InvokeClick;
                return node;
            }
            if (element.GetComponent<V12.Components.UI.ToggleComponent>() is { } toggle)
            {
                node.Kind = UIWidgetKind.Toggle;
                node.Text = toggle.Label;
                node.Bool = toggle.IsOn;
                // SetToggled writes the state back to the component, so the
                // toggle does not snap back on the next capture.
                node.OnToggled = toggle.SetToggled;
                return node;
            }
            if (element.GetComponent<V12.Components.UI.CheckboxComponent>() is { } check)
            {
                node.Kind = UIWidgetKind.Checkbox;
                node.Text = check.Label;
                node.Bool = check.Checked;
                node.OnToggled = check.SetChecked;
                return node;
            }
            if (element.GetComponent<V12.Components.UI.SliderComponent>() is { } slider)
            {
                node.Kind = UIWidgetKind.Slider;
                node.Text = slider.Label;
                node.Min = slider.Min; node.Max = slider.Max; node.Value = slider.Value; node.Step = slider.Step;
                node.OnValueChanged = slider.SetValue;
                return node;
            }
            if (element.GetComponent<V12.Components.UI.ProgressBarComponent>() is { } bar)
            {
                node.Kind = UIWidgetKind.ProgressBar;
                node.Value = bar.Value;
                node.Bool = bar.Indeterminate;
                return node;
            }
            if (element.GetComponent<V12.Components.UI.TextInputComponent>() is { } input)
            {
                node.Kind = UIWidgetKind.TextInput;
                node.Text = input.Value;
                node.Placeholder = input.Placeholder;
                node.OnTextChanged = input.InvokeChanged;
                node.OnInputFocusChanged = input.InvokeFocusChanged;
                return node;
            }
            if (element.GetComponent<V12.Components.UI.ImageComponent>() is { } image)
            {
                node.Kind = UIWidgetKind.Image;
                node.ImageSource = image.Source;
                node.PreserveAspect = image.PreserveAspect;
                node.Color = image.Tint;
                return node;
            }
            if (element.GetComponent<V12.Components.UI.IconComponent>() is { } icon)
            {
                node.Kind = UIWidgetKind.Icon;
                node.ImageSource = icon.Icon;
                node.Width = icon.Size; node.Height = icon.Size;
                node.Color = icon.Tint;
                node.OnClick = icon.OnClick;
                return node;
            }
            if (element.GetComponent<V12.Components.UI.LabelComponent>() is { } label)
            {
                node.Kind = UIWidgetKind.Label;
                node.Text = label.Text;
                node.FontSize = label.FontSize;
                return node;
            }
            if (element.GetComponent<V12.Components.UI.RectComponent>() is { } rect)
            {
                node.Kind = UIWidgetKind.Rect;
                node.Width = rect.Width; node.Height = rect.Height;
                node.Color = rect.BackgroundColor;
                node.CornerRadius = rect.CornerRadius;
                node.Absolute = rect.Absolute;
                node.OffsetX = rect.OffsetX;
                node.OffsetY = rect.OffsetY;
                node.BorderWidth = rect.BorderWidth;
                node.BorderColor = rect.BorderColor;
                node.OnClick = rect.OnClick;
                node.OnDragStart = rect.OnDragStart;
                node.OnDragging = rect.OnDragging;
                node.OnDragEnd = rect.OnDragEnd;
                return node;
            }
            // Viewport must win over plain layout components: an element like an editor's
            // GameView can carry BOTH a VLayoutComponent (panel sizing) and a
            // ViewportComponent (3D scene). Treating it as a layout would drop the
            // viewport, so check it first and ALSO lift its layout Expand/spacing into
            // the node so the renderer can size it correctly.
            if (element.GetComponent<V12.Components.UI.ViewportComponent>() is { } viewport)
            {
                node.Kind = UIWidgetKind.Viewport;
                node.Color = viewport.BackgroundColor;
                node.ViewId = viewport.ViewId != 0 ? viewport.ViewId : element.Id;
                if (element.GetComponent<V12.Components.UI.VLayoutComponent>() is { } v)
                { node.Spacing = v.Spacing; node.Padding = v.Padding; node.Expand = v.Expand; }
                else if (element.GetComponent<V12.Components.UI.HLayoutComponent>() is { } h)
                { node.Spacing = h.Spacing; node.Padding = h.Padding; node.Expand = h.Expand; }
                return node;
            }
            if (element.GetComponent<V12.Components.UI.TreeComponent>() is { } tree)
            {
                node.Kind = UIWidgetKind.Tree;
                node.Tree = tree;
                if (element.GetComponent<V12.Components.UI.VLayoutComponent>() is { } tv)
                { node.Spacing = tv.Spacing; node.Padding = tv.Padding; node.Expand = tv.Expand; }
                return node;
            }
            if (element.GetComponent<V12.Components.UI.SplitterComponent>() is { } splitter)
            {
                node.Kind = UIWidgetKind.Splitter;
                node.Spacing = splitter.Spacing;
                node.Vertical = splitter.Orientation == V12.Components.UI.SplitterOrientation.Vertical;
                node.Expand = splitter.Expand;
                return node;
            }
            // A scroll region wraps the sibling layout (Scroll+VLayout is the
            // editor's panel pattern): it must win over the plain VLayout check
            // below, or renderers lay the overflow out with no clipping.
            if (element.GetComponent<V12.Components.UI.ScrollComponent>() is { } scroll)
            {
                node.Kind = UIWidgetKind.Scroll;
                node.Vertical = scroll.Vertical;
                node.OnScroll = scroll.OnScroll;
                node.ScrollItems = scroll.ScrollItems;
                node.ScrollVisible = scroll.ScrollVisible;
                node.ScrollOffset = scroll.ScrollOffset;
                node.ShowScrollBar = scroll.ShowScrollBar;
                if (element.GetComponent<V12.Components.UI.VLayoutComponent>() is { } sv)
                { node.Spacing = sv.Spacing; node.Padding = sv.Padding; node.Expand = sv.Expand; }
                else if (element.GetComponent<V12.Components.UI.HLayoutComponent>() is { } sh)
                { node.Spacing = sh.Spacing; node.Padding = sh.Padding; node.Expand = sh.Expand; }
                return node;
            }
            if (element.GetComponent<V12.Components.UI.VLayoutComponent>() is { } vlayout)
            {
                node.Kind = UIWidgetKind.VLayout;
                node.Spacing = vlayout.Spacing; node.Padding = vlayout.Padding;
                node.Expand = vlayout.Expand;
                return node;
            }
            if (element.GetComponent<V12.Components.UI.HLayoutComponent>() is { } hlayout)
            {
                node.Kind = UIWidgetKind.HLayout;
                node.Spacing = hlayout.Spacing; node.Padding = hlayout.Padding;
                node.Expand = hlayout.Expand;
                return node;
            }

            // -- Origami widgets authored straight on the element (V12.Components.UI) --
            if (element.GetComponent<V12.Components.UI.PropertyGridComponent>() is { } propGrid)
            {
                node.Kind = UIWidgetKind.PropertyGrid;
                node.Targets = ResolveInspectTargets(element, propGrid.ResolveTargetElementId(element));
                node.Depth = propGrid.Depth;
                node.Bool = propGrid.ExpandByDefault;
                node.Text = propGrid.ShowHeader ? "1" : "";
                node.OnDirty = propGrid.NotifyChanged;
                return node;
            }
            if (element.GetComponent<V12.Components.UI.TabsComponent>() is { } tabs)
            {
                node.Kind = UIWidgetKind.Tabs;
                node.Items = new List<string>(tabs.Tabs);
                node.SelectedIndex = tabs.SelectedIndex;
                node.Bool = tabs.Pills;
                node.Height = tabs.TabHeight;
                node.OnSelected = tabs.InvokeSelected;
                return node;
            }
            if (element.GetComponent<V12.Components.UI.TableComponent>() is { } table)
            {
                node.Kind = UIWidgetKind.Table;
                node.Columns = table.Columns.Select(c => c.Header).ToList();
                node.Rows = table.Rows.Select(r => new List<string>(r.Cells)).ToList();
                node.RowHeight = table.RowHeight;
                node.Bordered = table.Bordered;
                node.Width = table.ScrollWidth;
                node.Height = table.ScrollHeight;
                node.SelectedIndex = table.SelectedIndex;
                node.OnSelected = table.InvokeSelected;
                return node;
            }
            if (element.GetComponent<V12.Components.UI.DropdownComponent>() is { } dropdown)
            {
                node.Kind = UIWidgetKind.Dropdown;
                node.Items = new List<string>(dropdown.Items);
                node.SelectedIndex = dropdown.SelectedIndex;
                node.Placeholder = dropdown.Placeholder;
                node.Bool = dropdown.Searchable;
                node.Width = dropdown.Width;
                node.OnSelected = dropdown.InvokeSelected;
                return node;
            }
            if (element.GetComponent<V12.Components.UI.SeparatorComponent>() != null)
            {
                node.Kind = UIWidgetKind.Separator;
                return node;
            }
            if (element.GetComponent<V12.Components.UI.SpinnerComponent>() is { } spinner)
            {
                node.Kind = UIWidgetKind.Spinner;
                node.Width = spinner.Size;
                node.Height = spinner.Size;
                return node;
            }
            if (node.TabIndex >= 0)
            {
                node.Kind = UIWidgetKind.VLayout;
                return node;
            }

            // â”€â”€ Origami widgets (V12.Basic.Components.Origami.*) â”€â”€â”€â”€â”€â”€â”€â”€â”€
            // Resolved by type name / reflection to avoid V12 -> V12.Basic circular dependency.
            // When these components are present the UI renderer uses them; the fallback
            // path treats them as plain VLayout containers so they still lay out.
            var origComp = element.Components.FirstOrDefault(c => c.GetType().Name is "CodeEditorComponent" or "DockSpaceComponent" or "DockPanelComponent" or "FileDialogComponent");
            if (origComp != null)
            {
                var t = origComp.GetType().Name;

                // Reflection helpers: V12 must not reference V12.Basic directly.
                string Str(string prop, string fallback) =>
                    origComp.GetType().GetProperty(prop)?.GetValue(origComp) as string ?? fallback;
                bool Bool(string prop, bool fallback) =>
                    origComp.GetType().GetProperty(prop)?.GetValue(origComp) is bool b ? b : fallback;
                float Float(string prop, float fallback) =>
                    origComp.GetType().GetProperty(prop)?.GetValue(origComp) is float f ? f : fallback;
                string[] Strings(string prop) =>
                    origComp.GetType().GetProperty(prop)?.GetValue(origComp) is IEnumerable<string> values
                        ? values.ToArray()
                        : Array.Empty<string>();

                switch (t)
                {
                    case "CodeEditorComponent":
                        node.Kind = UIWidgetKind.CodeEditor;
                        node.Text = (string)(origComp.GetType().GetProperty("Text")?.GetValue(origComp) ?? "");
                        node.Language = (string)(origComp.GetType().GetProperty("Language")?.GetValue(origComp) ?? "csharp");
                        node.ReadOnly = (bool)(origComp.GetType().GetProperty("ReadOnly")?.GetValue(origComp) ?? false);
                        node.TabSize = (int)(origComp.GetType().GetProperty("TabSize")?.GetValue(origComp) ?? 4);
                        node.FontSize = 0;
                        node.OnTextChanged = v => { try{ origComp.GetType().GetMethod("InvokeChanged")?.Invoke(origComp, new object[]{ v }); }catch{} };
                        return node;
                    case "DockSpaceComponent":
                        node.Kind = UIWidgetKind.DockSpace;
                        node.DockId = Str("DockSpaceId", "dock");
                        node.AllowSplitting = Bool("AllowSplitting", true);
                        node.AllowFloating = Bool("AllowFloating", true);
                        node.DockPadding = Float("DockPadding", 0f);
                        node.InsetTop = Float("InsetTop", 0f);
                        node.InsetBottom = Float("InsetBottom", 0f);
                        node.InsetLeft = Float("InsetLeft", 0f);
                        node.InsetRight = Float("InsetRight", 0f);
                        node.Width = Float("Width", 0f);
                        node.Height = Float("Height", 0f);
                        node.LayoutJson = Str("LayoutJson", "");
                        node.ActiveTab = Str("ActiveTab", "");
                        return node;
                    case "DockPanelComponent":
                        node.Kind = UIWidgetKind.DockPanel;
                        node.Text = Str("Title", node.Name);
                        node.DockId = Str("DockId", "dock");
                        node.Icon = Str("Icon", "");
                        node.Closable = Bool("Closable", true);
                        node.Floating = Bool("Floating", false);
                        node.DockSplit = origComp.GetType().GetProperty("Split")?.GetValue(origComp) is Enum e ? Convert.ToInt32(e) : 0;
                        node.SplitRatio = Float("SplitRatio", 0.5f);
                        node.FloatingX = Float("FloatingX", 80f);
                        node.FloatingY = Float("FloatingY", 80f);
                        node.FloatingWidth = Float("FloatingWidth", 520f);
                        node.FloatingHeight = Float("FloatingHeight", 360f);
                        return node;
                    case "FileDialogComponent":
                        node.Kind = UIWidgetKind.FileDialog;
                        node.DialogMode = origComp.GetType().GetProperty("Mode")?.GetValue(origComp) is Enum dm ? Convert.ToInt32(dm) : 0;
                        node.StartPath = Str("StartPath", "");
                        node.Filters = new List<string>(Strings("Filters"));
                        node.FilterLabels = new List<string>(Strings("FilterLabels"));                        node.DialogInline = Bool("Inline", false);
                        node.Width = Float("Width", 0f);
                        node.Height = Float("Height", 0f);
                        node.DialogRequestId = (long)(origComp.GetType().GetProperty("RequestId")?.GetValue(origComp) ?? 0L);
                        node.DialogCancel = Bool("RequestCancel", false);
                        node.DialogResult = Str("Result", "");
                        node.OnDialogResult = v =>
                        {
                            try { origComp.GetType().GetMethod("InvokeCompleted")?.Invoke(origComp, new object?[] { v }); }
                            catch { }
                        };
                        return node;
                }
            }

            return null;
        }

        /// <summary>
        /// Components a PropertyGrid inspects: the data components of
        /// <paramref name="targetElementId"/> (or of the owning element when 0).
        /// UI components are the grid's own plumbing, so they are skipped.
        /// </summary>
        private List<object> ResolveInspectTargets(IWorldElement owner, long targetElementId)
        {
            var targets = new List<object>();
            IWorldElement? subject = null;
            if (targetElementId != 0)
                subject = FindElement(e => e.Id == targetElementId);
            subject ??= owner;
            if (subject?.Components == null) return targets;

            foreach (var component in subject.Components.ToArray())
            {
                if (component == null) continue;
                if (component is NonPersistentComponent or LocalOnlyComponent) continue;
                if (component.GetType().Namespace == "V12.Components.UI") continue;
                targets.Add(component);
            }
            return targets;
        }

        public List<IRenderable> GetAllRenderables()
        {
            using var _zone = V12Profiler.BeginZone("GameRoot.GetAllRenderables", V12Profiler.Colors.Capture);
            var renderables = new List<IRenderable>();

            void CollectRenderables(IWorldElement element)
            {
                // Active is local presentation state. An inactive element and its
                // subtree are not drawn; this is how a client hides its own body.
                if (element == null || !element.Active)
                    return;

                if (element.Components != null)
                {
                    bool hasMeshRendererComponent = element.Components.Any(c => c is V12.Components.Renderables.MeshRendererComponent);

                    foreach (var component in element.Components.ToArray())
                    {
                        if (component is not IRenderable r) continue;

                        // A renderer component is the single draw entry; skip the
                        // bare mesh so it cannot shadow the wrapper.
                        if (hasMeshRendererComponent
                            && component is IMeshRenderable
                            && component is not V12.Components.Renderables.MeshRendererComponent)
                            continue;
                        renderables.Add(r);
                    }
                }

                if (element.Children != null)
                {
                    foreach (var child in element.Children.ToArray())
                        CollectRenderables(child);
                }
            }

            foreach (var world in ActiveWorlds)
            {
                foreach (var element in world.Root.ToArray())
                    CollectRenderables(element);
            }

            return renderables;
        }

        /// <summary>
        /// Legacy packet route: every renderable is reported against the main
        /// screen. Viewport ownership is gone; new renderers consume
        /// <see cref="GetAllRenderablesWithWorld"/> and build views explicitly.
        /// </summary>
        public List<(IWorldElement Element, IRenderable Renderable, long ViewportId)> GetAllRenderablesWithViewports()
        {
            var list = new List<(IWorldElement, IRenderable, long)>();
            foreach (var (element, renderable, _, _, _) in GetAllRenderablesWithWorld())
                list.Add((element, renderable, 0));
            return list;
        }

        /// <summary>
        /// Every renderable with the world it belongs to, its layer mask and an
        /// optional view restriction. Views filter by world and layer; a
        /// renderable is not owned by a viewport.
        /// </summary>
        /// <param name="includeLoaded">When true, walk every hydrated world
        /// (what the renderer can draw) instead of only the simulated set.
        /// Picking uses this so an edited, paused scene is still selectable;
        /// callers filter by world id afterwards.</param>
        public List<(IWorldElement Element, IRenderable Renderable, Guid WorldId, uint LayerMask, long ViewId)> GetAllRenderablesWithWorld(bool includeLoaded = false)
        {
            using var _zone = V12Profiler.BeginZone("GameRoot.GetAllRenderablesWithWorld", V12Profiler.Colors.Capture);
            var renderables = new List<(IWorldElement, IRenderable, Guid, uint, long)>();

            void CollectRenderables(IWorldElement element, Guid worldId)
            {
                if (element == null || !element.Active)
                    return;

                if (element.Components != null)
                {
                    bool hasMeshRendererComponent = element.Components.Any(c => c is V12.Components.Renderables.MeshRendererComponent);
                    var filter = element.GetComponent<RenderFilterComponent>();
                    uint layerMask = filter?.LayerMask ?? RenderLayers.Default;
                    long viewId = filter?.ViewId ?? 0;

                    foreach (var component in element.Components.ToArray())
                    {
                        if (component is not IRenderable r) continue;

                        // A renderer component is the single draw entry; skip the
                        // bare mesh so it cannot shadow the wrapper.
                        if (hasMeshRendererComponent
                            && component is IMeshRenderable
                            && component is not V12.Components.Renderables.MeshRendererComponent)
                            continue;
                        renderables.Add((element, r, worldId, layerMask, viewId));
                    }
                }

                if (element.Children != null)
                {
                    foreach (var child in element.Children.ToArray())
                        CollectRenderables(child, worldId);
                }
            }

            var worlds = includeLoaded ? LoadedWorldsForCapture() : ActiveWorlds;
            foreach (var world in worlds)
            {
                foreach (var element in world.Root.ToArray())
                    CollectRenderables(element, world.Id);
            }

            return renderables;
        }

        public FrameSnapshot CaptureFrame()
        {
            using var _zone = V12Profiler.BeginZone("GameRoot.CaptureFrame", V12Profiler.Colors.Capture);
            var snapshot = new FrameSnapshot();

            var captured = new HashSet<Guid>();
            void Capture(World? world)
            {
                if (world == null || !captured.Add(world.Id)) return;
                CaptureWorldFrame(snapshot, world);
            }

            // Views may target a world that is not visible itself (picture-in-picture,
            // editor previews), so collect them before deciding what to capture.
            CaptureViews(snapshot);

            foreach (var world in VisibleWorlds)
                Capture(world);

            foreach (var view in snapshot.Views)
            {
                var target = FindLoadedWorld(view.WorldId);
                if (target != null)
                    Capture(target);
            }

            // The persistent world owns shell content and legacy player/camera
            // elements. Keep capturing it even when it has no render view.
            Capture(PersistentWorld);

            return snapshot;
        }

        /// <summary>
        /// Every hydrated world plus the persistent world, deduplicated by id.
        /// Views are collected from all of these so a hidden world can still own
        /// a view that targets another world.
        /// </summary>
        private IEnumerable<World> LoadedWorldsForCapture()
        {
            var seen = new HashSet<Guid>();
            if (seen.Add(PersistentWorld.Id))
                yield return PersistentWorld;

            foreach (var session in WorldSessions)
            {
                if (!session.Applied.Hydrated) continue;
                if (seen.Add(session.World.Id))
                    yield return session.World;
            }
        }

        /// <summary>The persistent world plus every visible world, deduplicated.</summary>
        private IEnumerable<World> VisibleAndPersistentWorlds()
        {
            var seen = new HashSet<Guid>();
            if (seen.Add(PersistentWorld.Id))
                yield return PersistentWorld;

            foreach (var world in VisibleWorlds)
            {
                if (seen.Add(world.Id))
                    yield return world;
            }
        }

        /// <summary>Resolve a loaded world by the stable id carried in a view.</summary>
        private World? FindLoadedWorld(Guid worldId)
        {
            if (worldId == Guid.Empty) return null;
            if (PersistentWorld.Id == worldId) return PersistentWorld;

            foreach (var session in WorldSessions)
            {
                if (!session.Applied.Hydrated) continue;
                if (session.World.Id == worldId) return session.World;
            }

            return null;
        }

        /// <summary>
        /// Collect every loaded <see cref="RenderViewComponent"/> into the
        /// snapshot. Views are explicit; there is no implicit "first viewport
        /// claims the world" pass.
        /// </summary>
        private void CaptureViews(FrameSnapshot snapshot)
        {
            using var _zone = V12Profiler.BeginZone("GameRoot.CaptureViews", V12Profiler.Colors.Capture);
            var focused = FocusedWorld;

            void Collect(IWorldElement element)
            {
                if (element == null) return;

                if (element.GetComponent<RenderViewComponent>() is { } view && view.IsActive)
                {
                    var targetWorld = view.WorldId == Guid.Empty
                        ? focused
                        : FindLoadedWorld(view.WorldId);

                    if (targetWorld == null)
                    {
                        Log?.Warning("[CaptureViews] View '{View}' targets unknown world {WorldId}.",
                            element.Name, view.WorldId);
                    }
                    else
                    {
                        long cameraId = view.CameraId != 0
                            ? view.CameraId
                            : FindCurrentCamera(targetWorld);

                        Guid renderTextureId = Guid.Empty;
                        int rtWidth = 0, rtHeight = 0;
                        if (!string.IsNullOrWhiteSpace(view.RenderTextureName))
                        {
                            if (RenderTextures.TryGet(view.RenderTextureName, out var rt))
                            {
                                renderTextureId = rt.Id;
                                rtWidth = rt.Width;
                                rtHeight = rt.Height;
                            }
                            else
                            {
                                WarnMissingRenderTexture(view.RenderTextureName);
                            }
                        }

                        snapshot.Views.Add(new RenderViewSnapshot
                        {
                            ViewId = element.Id,
                            ViewportId = view.ViewportId != 0 ? view.ViewportId : element.Id,
                            CameraElementId = cameraId,
                            WorldId = targetWorld.Id,
                            LayerMask = view.LayerMask == 0 ? RenderLayers.Default : view.LayerMask,
                            Clear = view.Clear,
                            ClearColor = ParseHexColor(view.ClearColor, Color.FromArgb(26, 26, 32)),
                            Priority = view.Priority,
                            IsActive = true,
                            // An offscreen RT view has no UI rect; fall back to the
                            // texture's own size so the view still resolves a rect.
                            Width = view.Width != 0 ? view.Width : rtWidth,
                            Height = view.Height != 0 ? view.Height : rtHeight,
                            RenderTextureId = renderTextureId,
                        });
                    }
                }

                foreach (var child in element.Children)
                    Collect(child);
            }

            foreach (var world in LoadedWorldsForCapture())
            {
                foreach (var root in world.Root.ToArray())
                    Collect(root);
            }

            snapshot.Views.Sort((a, b) => a.Priority.CompareTo(b.Priority));
        }
        private static long FindCurrentCamera(World world)
        {
            foreach (var root in world.Root)
            {
                long found = FindCurrentCamera(root);
                if (found != 0) return found;
            }
            return 0;
        }

        private static long FindCurrentCamera(IWorldElement element)
        {
            if (element.GetComponent<CameraComponent>() is { IsCurrent: true })
                return element.Id;

            foreach (var child in element.Children)
            {
                long found = FindCurrentCamera(child);
                if (found != 0) return found;
            }
            return 0;
        }

        private static Color ParseHexColor(string? value, Color fallback)
        {
            if (string.IsNullOrWhiteSpace(value)) return fallback;
            var text = value.Trim();
            if (text.StartsWith('#')) text = text[1..];

            if (text.Length == 6 && int.TryParse(text, System.Globalization.NumberStyles.HexNumber, null, out var rgb))
            {
                return Color.FromArgb(255, (rgb >> 16) & 0xFF, (rgb >> 8) & 0xFF, rgb & 0xFF);
            }

            if (text.Length == 8 && uint.TryParse(text, System.Globalization.NumberStyles.HexNumber, null, out var argb))
            {
                return Color.FromArgb(
                    (int)((argb >> 24) & 0xFF),
                    (int)((argb >> 16) & 0xFF),
                    (int)((argb >> 8) & 0xFF),
                    (int)(argb & 0xFF));
            }

            return fallback;
        }

        /// <summary>
        /// Capture all renderables and audio sources from a single world into the snapshot.
        /// Thread-safe: acquires the world's read lock.
        /// </summary>
        private void CaptureWorldFrame(FrameSnapshot snapshot, World world)
        {
            using var _zone = V12Profiler.BeginZone("GameRoot.CaptureWorldFrame", V12Profiler.Colors.Capture);
            world.Lock.EnterReadLock();
            try
            {
                // Views are explicit (RenderViewComponent). Scene content is
                // captured once per world; renderers draw it into every view
                // whose world and layer mask match.

                // â”€â”€ Walk tree for renderables â”€â”€
                void CaptureRenderables(IWorldElement element, HashSet<long> renderedElementIds)
                {
                    // Inactive elements and their subtrees are not captured. A
                    // client uses this to hide its own replicated body.
                    if (element?.Components == null || !element.Active) return;

                    // Determine which components to snapshot (avoid duplicates per element)
                    bool hasMeshRendererComponent = element.Components.Any(c => c is V12.Components.Renderables.MeshRendererComponent);

                    IRenderable primaryRenderable = null;
                    foreach (var c in element.Components)
                    {
                        if (c is not IRenderable r) continue;
                        if (hasMeshRendererComponent
                            && c is IMeshRenderable
                            && c is not V12.Components.Renderables.MeshRendererComponent)
                            continue;
                        primaryRenderable = r;
                        break;
                    }

                    if (primaryRenderable != null)
                        EmitSnapshot(element, primaryRenderable, renderedElementIds);

                    // A particle emitter is its own snapshot node: it can sit on
                    // an element with a mesh or on a bare transform element, and
                    // the backend runs the simulation from these parameters.
                    if (element.GetComponent<V12.Components.ParticleEmitterComponent>() is { } emitter)
                        EmitParticleSnapshot(element, emitter);

                    if (element.Children != null)
                        foreach (var child in element.Children)
                            CaptureRenderables(child, renderedElementIds);
                }

                void EmitParticleSnapshot(
                    IWorldElement element,
                    V12.Components.ParticleEmitterComponent emitter)
                {
                    var filter = element.GetComponent<RenderFilterComponent>();
                    var ps = new RenderableSnapshot
                    {
                        ElementId = element.Id,
                        Name = element.Name ?? "",
                        WorldId = world.Id,
                        LayerMask = filter?.LayerMask ?? RenderLayers.Default,
                        ViewId = filter?.ViewId ?? 0,
                        ExcludedViewIds = ExcludedViews(filter),
                        NodeType = SnapshotNodeType.Particle,
                        Transform = ElementPlacement.RenderWorldMatrix(element),
                        LocalTransform = ElementPlacement.RenderLocalMatrix(element),
                        HasLocalTransform = true,
                        ParticleAmount = emitter.Amount,
                        ParticleLifetime = emitter.Lifetime,
                        ParticleEmissionRadius = emitter.EmissionRadius,
                        ParticleSpeedMin = emitter.SpeedMin,
                        ParticleSpeedMax = emitter.SpeedMax,
                        ParticleDirX = emitter.DirX,
                        ParticleDirY = emitter.DirY,
                        ParticleDirZ = emitter.DirZ,
                        ParticleSpread = emitter.SpreadAngle,
                        ParticleSize = emitter.Size,
                        ParticleColor = System.Drawing.Color.FromArgb(
                            ToByte(emitter.ColorA),
                            ToByte(emitter.ColorR),
                            ToByte(emitter.ColorG),
                            ToByte(emitter.ColorB)),
                        ParticleGravity = emitter.Gravity,
                        ParticleEmitting = emitter.Emitting,
                        ParticleOneShot = emitter.OneShot,
                    };
                    snapshot.Renderables.Add(ps);
                }

                static int ToByte(float value) =>
                    (int)Math.Clamp(value * 255f + 0.5f, 0f, 255f);

                // Copy, never hand the live list to the render thread: the
                // snapshot must be immutable once captured.
                static long[]? ExcludedViews(RenderFilterComponent? filter) =>
                    filter != null && filter.ExcludedViewIds.Count > 0
                        ? filter.ExcludedViewIds.ToArray()
                        : null;

                void EmitSnapshot(IWorldElement element, IRenderable renderable, HashSet<long> renderedElementIds)
                {
                    var rs = new RenderableSnapshot();
                    rs.ElementId = element.Id;
                    rs.Name = element.Name ?? "";
                    var filter = element.GetComponent<RenderFilterComponent>();
                    rs.WorldId = world.Id;
                    rs.LayerMask = filter?.LayerMask ?? RenderLayers.Default;
                    rs.ViewId = filter?.ViewId ?? 0;
                    rs.ExcludedViewIds = ExcludedViews(filter);
                    rs.ViewportId = 0;

                    if (element.Parent != null)
                        rs.ParentId = element.Parent.Id;

                    // World transform (for non-hierarchy renderers)
                    rs.Transform = ElementPlacement.RenderWorldMatrix(element);
                    rs.IsWorldLocked = renderable is ITransformRenderable itr && itr.IsWorldLocked;

                    // Local transform (for hierarchy-based renderers): single
                    // definition in ElementPlacement (folds ScaleComponent).
                    rs.LocalTransform = ElementPlacement.RenderLocalMatrix(element);
                    rs.HasLocalTransform = true;
                    rs.HasCollider = element.GetComponent<V12.Components.ColliderComponent>() != null;

                    // Emit parent-chain placeholders for non-renderable ancestors so
                    // hierarchy-based renderers can build transforms.
                    var ancestor = element.Parent;
                    while (ancestor != null)
                    {
                        if (!renderedElementIds.Add(ancestor.Id)) break;

                        bool hasAnyRenderable = false;
                        foreach (var comp in ancestor.Components)
                        {
                            if (comp is IRenderable) { hasAnyRenderable = true; break; }
                        }

                        if (!hasAnyRenderable)
                        {
                            var parentRs = new RenderableSnapshot();
                            parentRs.ElementId = ancestor.Id;
                            parentRs.Name = ancestor.Name ?? "";
                            parentRs.ParentId = ancestor.Parent?.Id ?? 0;
                            parentRs.WorldId = world.Id;
                            parentRs.LayerMask = RenderLayers.Default;
                            parentRs.ViewId = 0;
                            parentRs.NodeType = SnapshotNodeType.RawElement;
                            parentRs.Transform = ElementPlacement.RenderWorldMatrix(ancestor);
                            parentRs.LocalTransform = ElementPlacement.RenderLocalMatrix(ancestor);
                            parentRs.HasLocalTransform = true;
                            snapshot.Renderables.Add(parentRs);
                        }
                        ancestor = ancestor.Parent;
                    }

                    renderedElementIds.Add(element.Id);

                    // Light
                    if (renderable is ILightRenderable light)
                    {
                        switch (light.Type)
                        {
                            case LightType.Directional: rs.NodeType = SnapshotNodeType.LightDirectional; break;
                            case LightType.Spot:        rs.NodeType = SnapshotNodeType.LightSpot; break;
                            default:                    rs.NodeType = SnapshotNodeType.LightPoint; break;
                        }
                        rs.LightColor = light.Color;
                        rs.LightIntensity = light.Intensity;
                        rs.LightRange = light.Range;
                        rs.LightAngle = light.Angle;
                        rs.LightSpotSoftness = light.SpotSoftness;
                    }
                    // Mesh
                    else if (renderable is IMeshRenderable mesh)
                    {
                        MeshComponent mc = null;
                        if (mesh is MeshComponent mcDirect)
                            mc = mcDirect;
                        else if (mesh is MeshRendererComponent mr && mr.Mesh is MeshComponent mcWrap)
                            mc = mcWrap;

                        if (mc != null)
                        {
                            switch (mc.Shape)
                            {
                                case MeshShape.Box:      rs.NodeType = SnapshotNodeType.MeshBox; break;
                                case MeshShape.Sphere:   rs.NodeType = SnapshotNodeType.MeshSphere; break;
                                case MeshShape.Capsule:  rs.NodeType = SnapshotNodeType.MeshCapsule; break;
                                case MeshShape.Cylinder: rs.NodeType = SnapshotNodeType.MeshCylinder; break;
                                case MeshShape.Plane:    rs.NodeType = SnapshotNodeType.MeshPlane; break;
                                case MeshShape.Custom:   rs.NodeType = SnapshotNodeType.MeshCustom; break;
                                default:                 rs.NodeType = SnapshotNodeType.MeshBox; break;
                            }
                            rs.MeshWidth = mc.Width;
                            rs.MeshHeight = mc.Height;
                            rs.MeshDepth = mc.Depth;
                            rs.MeshPoints = mc.MeshPoints;
                            rs.MeshUvs = mc.MeshUvs;
                            // MeshComponent has no authored normals/tangents
                            // (interface defaults), so these stay null and the
                            // producer derives normals from winding.
                            rs.MeshNormals = ((IMeshRenderable)mc).MeshNormals;
                            rs.MeshColors = ((IMeshRenderable)mc).MeshColors;
                            rs.MeshTangents = ((IMeshRenderable)mc).MeshTangents;
                            rs.MeshIndices = mc.Indices;
                        }
                        else
                        {
                            // Any other IMeshRenderable (BoxMesh, CylinderMesh,
                            // â€¦): flat triangle soup through the MeshCustom
                            // path. Meshes carry no transforms â€” points are
                            // absolute and the element transform places them.
                            rs.NodeType = SnapshotNodeType.MeshCustom;
                            rs.MeshPoints = mesh.MeshPoints;
                            rs.MeshUvs = mesh.MeshUvs;
                            rs.MeshNormals = mesh.MeshNormals;
                            rs.MeshColors = mesh.MeshColors;
                            rs.MeshTangents = mesh.MeshTangents;
                            rs.MeshIndices = mesh.Indices;
                        }

                        // Capture MaterialComponent if present on the same element
                        var matComp = element.GetComponent<V12.Components.MaterialComponent>();
                        if (matComp != null)
                        {
                            rs.MatR = matComp.R;
                            rs.MatG = matComp.G;
                            rs.MatB = matComp.B;
                            rs.MatA = matComp.A;
                            rs.MatUnlit = matComp.Unlit;
                            rs.MatNoDepth = matComp.NoDepthTest;
                            rs.MatShaderUri = matComp.ShaderUri ?? "";
                            rs.MatMetallic = matComp.Metallic;
                            rs.MatRoughness = matComp.Roughness;
                            rs.MatEmissionR = matComp.EmissionR;
                            rs.MatEmissionG = matComp.EmissionG;
                            rs.MatEmissionB = matComp.EmissionB;
                            rs.MatEmissionEnergy = matComp.EmissionEnergy;
                            rs.MatNormalScale = matComp.NormalScale;
                            rs.MatAlphaCutoff = matComp.AlphaCutoff;
                            rs.MatDoubleSided = matComp.DoubleSided;
                            rs.MatTriplanar = matComp.Triplanar;
                            rs.MatTriplanarWorld = matComp.TriplanarWorld;
                            rs.MatTriplanarSharpness = matComp.TriplanarSharpness;
                            rs.MatTexturePath = matComp.PrimaryTexture ?? "";
                            rs.MatNormalTexturePath = matComp.NormalTexture ?? "";
                            rs.MatMetallicTexturePath = matComp.MetallicTexture ?? "";
                            rs.MatRoughnessTexturePath = matComp.RoughnessTexture ?? "";
                            rs.MatEmissionTexturePath = matComp.EmissionTexture ?? "";
                            rs.MatOcclusionTexturePath = matComp.OcclusionTexture ?? "";
                            rs.MatUvOffsetX = matComp.Uv1OffsetX;
                            rs.MatUvOffsetY = matComp.Uv1OffsetY;
                            rs.MatUvScaleX = matComp.Uv1ScaleX;
                            rs.MatUvScaleY = matComp.Uv1ScaleY;
                        }


                        if (renderable is V12.Core.Interfaces.Renderer.ISkinnedMeshRenderable skinned)
                        {
                            rs.SkinId = skinned.SkeletonId;
                            rs.SkinWorld = skinned.SkeletonWorld;
                            rs.SkinBoneParents = skinned.BoneParents;
                            rs.SkinBoneLocals = skinned.BoneLocals;
                            rs.SkinInverseBinds = skinned.InverseBindPoses;
                            rs.MeshBoneWeights = skinned.BoneWeights;
                            rs.MeshBoneIndices = skinned.BoneIndices;
                        }
                    }
                    // Camera
                    else if (renderable is ICameraRenderable cam)
                    {
                        rs.NodeType = SnapshotNodeType.Camera;
                        rs.Fov = cam.FieldOfView;
                        rs.NearClip = cam.NearClip;
                        rs.FarClip = cam.FarClip;
                        rs.IsCurrentCamera = cam.IsCurrent;
                        rs.Projection = cam.Projection;
                        rs.OrthoSize = cam.OrthoSize;
                    }
                    // Sprite
                    else if (renderable is ISpriteRenderable sprite)
                    {
                        rs.NodeType = SnapshotNodeType.Sprite;
                        rs.TextureSource = sprite.Texture?.Source ?? "";
                        rs.SizeX = sprite.Size.X;
                        rs.SizeY = sprite.Size.Y;
                        rs.Tint = sprite.Tint;
                        rs.SpriteBillboard = sprite.Billboard;
                    }
                    // SVG
                    else if (renderable is ISvgRenderable svg)
                    {
                        rs.NodeType = SnapshotNodeType.Svg;
                        rs.SvgContent = svg.SvgContent ?? "";
                        rs.SizeX = svg.Size.X;
                        rs.SizeY = svg.Size.Y;
                        rs.Tint = svg.Tint;
                        rs.SpriteBillboard = svg.Billboard;
                    }
                    // Text
                    else if (renderable is ITextRenderable text)
                    {
                        rs.NodeType = SnapshotNodeType.Text;
                        rs.TextContent = text.Text ?? "";
                        rs.TextColor = text.Color;
                        rs.FontSize = text.FontSize;
                    }
                    // Fallback
                    else
                    {
                        rs.NodeType = SnapshotNodeType.RawElement;
                    }

                    snapshot.Renderables.Add(rs);
                }

                var renderedIds = new HashSet<long>();
                foreach (var root in world.Root.ToArray())
                    CaptureRenderables(root, renderedIds);

                CaptureWorldCanvasesLocked(snapshot, world);
            }
            finally { world.Lock.ExitReadLock(); }
        }

        /// <summary>
        /// Captures placement for every world-space canvas. The UI model stays
        /// in <see cref="UIFrame"/>; the renderer contract only gets the surface
        /// size and the element transform it needs to place the canvas meshes.
        /// Caller holds the world's read lock.
        /// </summary>
        private static void CaptureWorldCanvasesLocked(FrameSnapshot snapshot, World world)
        {
            void Collect(IWorldElement element)
            {
                if (element?.Components == null || !element.Active) return;

                if (element.GetComponent<V12.Components.UI.CanvasComponent>() is { ScreenSpace: false } canvas
                    && canvas.Active)
                {
                    var (pixelWidth, pixelHeight) =
                        WorldCanvasSnapshot.ResolvePixelSize(canvas.Width, canvas.Height);

                    snapshot.Canvases.Add(WorldCanvasSnapshot.Create(
                        element.Id,
                        world.Id,
                        pixelWidth,
                        pixelHeight,
                        ElementPlacement.RenderWorldMatrix(element),
                        canvas.Priority,
                        canvas.Interactive,
                        canvas.WorldShader));
                }

                foreach (var child in element.Children.ToArray())
                    Collect(child);
            }

            foreach (var root in world.Root.ToArray())
                Collect(root);
        }



        private void SetupUI()
        {
            using var _zone = V12Profiler.BeginZone("GameRoot.SetupUI", V12Profiler.Colors.Engine);
            var input = Registry.Get<InputService>();

            // If a dashboard implementation is already registered in the
            // registry (key: "Dashboard" or by type), adopt it so the host
            // can supply its own implementation at any time.
            try
            {
                // Prefer named registration
                var named = Registry.Get<IDashboard>("Dashboard");
                if (named != null) _dashboard = named;
                // Fallback: first registered IDashboard instance
                if (_dashboard == null) _dashboard = Registry.Get<IDashboard>();

                if (input != null && _dashboard != null && _dashboardHandler == null)
                {
                    _dashboardHandler = new DashboardInputHandler(_dashboard);
                    input.RegisterHandler(_dashboardHandler);
                }
            }
            catch { }
            
        }
        /// <summary>
        /// Configure networking for this game instance. Call before <see cref="Initialize"/>.
        /// Registers <see cref="NetworkHost"/> or <see cref="NetworkClient"/> and a <see cref="DirtyTracker"/>
        /// in the <see cref="Registry"/> and hooks the tracker to the selected world.
        /// </summary>
        /// <param name="port">Port to listen on (server) or connect to (client).</param>
        /// <param name="connectHost">Host to connect to. If null, runs as server.</param>
        /// <param name="isServer">Explicitly force server mode even when <paramref name="connectHost"/> is null.</param>
        public void SetupNetworking(int port = 7777, string? connectHost = null, bool isServer = false, string? worldArchivePath = null)
        {
            using var _zone = V12Profiler.BeginZone("GameRoot.SetupNetworking", V12Profiler.Colors.Engine);
            bool isHost = isServer || connectHost == null;
            if (isHost)
            {
                var host = new NetworkHost(port, Cables);
                host.OnClientConnected += (playerId) =>
                {
                    var world = SelectedWorld;
                    if (world == null)
                    {
                        Log.Warning("Client connected but SelectedWorld is null â€“ no WorldSync sent.");
                        return;
                    }

                    // Send V12World archive first so the client can resolve asset URIs
                    if (worldArchivePath != null && File.Exists(worldArchivePath))
                    {
                        try
                        {
                            var archiveBytes = File.ReadAllBytes(worldArchivePath);
                            var archiveName = Path.GetFileName(worldArchivePath);
                            var payload = new byte[4 + archiveName.Length + archiveBytes.Length];
                            BitConverter.GetBytes(archiveName.Length).CopyTo(payload, 0);
                            System.Text.Encoding.UTF8.GetBytes(archiveName).CopyTo(payload, 4);
                            archiveBytes.CopyTo(payload, 4 + archiveName.Length);

                            Cables.SendData(new MessageDTO
                            {
                                Sender = new Uri("networkcables://server"),
                                MessageType = MessageType.WorldArchive,
                                Message = payload
                            });
                            Log.Information("Sent V12World archive '{ArchiveName}' ({Size} bytes)", archiveName, archiveBytes.Length);
                        }
                        catch (Exception ex)
                        {
                            Log.Error(ex, "Error sending V12World archive");
                        }
                    }

                    Log.Information("Client connected â†’ sending WorldSync '{WorldName}' ({Count} elements)", world.WorldName, world.Root.Count);
                    try
                    {
                        // Publish all MeshComponent data into SyncValues so the SyncManager
                        // batch path carries mesh data alongside the BSON-serialized world snapshot.
                        PublishWorldMeshSyncValues(world);

                        // Flush dirty SyncValues (mesh vertex/index data) immediately so the
                        // SyncBatch arrives alongside the BSON WorldSync, ensuring the remote
                        // client receives the full mesh data on both paths.
                        try { SyncManager.FlushDirty(); } catch { }

                        Cables.SendData(new MessageDTO
                        {
                            Sender = new Uri("networkcables://server"),
                            MessageType = MessageType.WorldSync,
                            Message = AncientCompressor.Compress(world)
                        });
                        Log.Information("WorldSync queued for send.");
                    }
                    catch (Exception ex)
                    {
                        Log.Error(ex, "Error serialising WorldSync");
                    }
                };
                Registry.Register("NetworkHost", host);
                Log.Information("NetworkHost registered on port {Port}.", port);
            }
            else
            {
                var client = new NetworkClient(connectHost, port, Cables);
                Registry.Register("NetworkClient", client);
                Log.Information("NetworkClient registered, targeting {Host}:{Port}.", connectHost, port);
                try { OnNetworkClientRegistered?.Invoke(client); } catch { }
            }

            var dirtyTracker = new DirtyTracker(Cables, "networkcables://gameroot")
            {
                ThrottleInterval = 0.033f, // ~30Hz cap: full-state batches are self-correcting, so a bounded rate keeps idle/live traffic sane
                // MaxBatchSize <= 0 means "drain everything queued each tick" in the
                // tracker's send loop. A bounded positive value keeps a single burst
                // from producing an oversized message (the remainder stays queued).
                MaxBatchSize = 50,
                // Hosts are authoritative for element lifecycle (spawns/despawns);
                // clients only apply the host's deltas and never broadcast their own.
                IsAuthority = isHost
            };

            // Track every hydrated local/hosted session that opted into
            // replication. Focus changes must not untrack a world; hidden worlds
            // keep their replication. A local-only session (SyncEnabled=false)
            // never enters the global tracker, so nothing in it travels here.
            foreach (var session in WorldManager.Sessions)
            {
                if (!session.Applied.Hydrated) continue;
                if (session.Authority == WorldAuthority.Remote) continue;
                if (!session.SyncEnabled) continue;
                dirtyTracker.TrackWorld(session.World);
            }

            Registry.Register("DirtyTracker", dirtyTracker);
            Log.Information("DirtyTracker registered.");

            // Wire up a connection-state predicate so the DirtyTracker stays quiet when
            // nobody is connected (server with no clients, or client with no live link).
            // The host/client are registered above/below in the Registry, so we resolve
            // them lazily on each check rather than capturing a possibly-null reference now.
            dirtyTracker.HasConnectedPeer = () =>
            {
                try
                {
                    var host = Registry.Get<NetworkHost>("NetworkHost");
                    if (host != null)
                        return host.ClientCount > 0;

                    var client = Registry.Get<NetworkClient>("NetworkClient");
                    if (client != null)
                        return client.IsConnected;
                }
                catch { /* registry not ready yet â€“ treat as no peer */ }

                return false;
            };

            // Wire SyncManager to the NetworkCables used by this GameRoot so SyncValues are transported
            try
            {
                var syncBridge = new V12.Core.Networking.SyncNetworkBridge(Cables, "networkcables://gameroot");
                Registry.Register("SyncNetworkBridge", syncBridge);
                Log.Information("SyncNetworkBridge registered.");
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Failed to create SyncNetworkBridge");
            }
        }

        /// <summary>
        /// Start networking: either host (<see cref="NetworkHost.StartAsync"/>) or client (<see cref="NetworkClient.ConnectAsync"/>).
        /// Uses the <paramref name="token"/> for clean shutdown. Call after <see cref="SetupNetworking"/>.
        /// </summary>
        public void StartNetworkingAsync(CancellationToken token = default)
        {
            using var _zone = V12Profiler.BeginZone("GameRoot.StartNetworkingAsync", V12Profiler.Colors.Runtime);
            var host = Registry.Get<NetworkHost>("NetworkHost");
            if (host != null)
            {
                _ = host.StartAsync(token);
                return;
            }

            var client = Registry.Get<NetworkClient>("NetworkClient");
            if (client != null)
                _ = client.ConnectAsync(token);
        }

        private void StartNetworkingThread()
        {
            using var _zone = V12Profiler.BeginZone("GameRoot.StartNetworkingThread", V12Profiler.Colors.Runtime);
            if (_networkingCts != null) return; // already running
            _networkingCts = new CancellationTokenSource();
            var token = _networkingCts.Token;

            _networkingThread = new Thread(() =>
            {
                V12Profiler.SetThreadName("V12 Networking");
                while (!token.IsCancellationRequested)
                {
                    using var _zone = V12Profiler.BeginZone("Cables.Update", V12Profiler.Colors.Runtime);
                    Cables.Update();
                    Thread.Sleep(10);
                }
            }) { IsBackground = true, Name = "V12NetworkingThread" };
            _networkingThread.Start();
        }

        /// <summary>
        /// Stop the internal networking thread and dispose networking resources registered in the registry.
        /// </summary>
        public void Shutdown()
        {
            using var _zone = V12Profiler.BeginZone("GameRoot.Shutdown", V12Profiler.Colors.Engine);
            Modules.DisposeAll();
            _networkingCts?.Cancel();
            Registry.Get<NetworkHost>("NetworkHost")?.Dispose();
            Registry.Get<NetworkClient>("NetworkClient")?.Dispose();
        }

        /// <summary>
        /// Feed real frame delta time into the fixed-step simulation. The clock
        /// runs zero or more fixed steps and calls <see cref="FixedUpdate"/> with
        /// a constant delta. Hosts should keep calling this once per rendered frame.
        /// </summary>
        public void Update(float deltaTime)
        {
            long started = Stopwatch.GetTimestamp();
            using var _zone = V12Profiler.BeginZone("GameRoot.Update(real)", V12Profiler.Colors.World);

            // Debugger-requested steps run on the host thread, before the normal
            // accumulator, so "advance N ticks" never re-enters the simulation
            // from an HTTP thread.
            int manualSteps = Interlocked.Exchange(ref _pendingFixedSteps, 0);
            for (int i = 0; i < manualSteps; i++)
                Simulation.StepOnce(FixedUpdate);

            if (manualSteps > 0)
                MarkRenderDirty();

            Simulation.Advance(deltaTime, FixedUpdate);

            // A paused clock runs no fixed steps, so queued scene edits would
            // otherwise never apply. Drain on the render tick instead; receipts
            // still record the (frozen) tick, so a replay can tell the two apart.
            if (Simulation.IsPaused || manualSteps > 0)
                Introspection.DrainCommands(Simulation.Tick, paused: true);

            LastUpdateMilliseconds = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        }

        /// <summary>
        /// Run exactly one deterministic simulation step. Worlds and registry
        /// services receive the same <paramref name="fixedDeltaTime"/>.
        /// </summary>
        public void FixedUpdate(float fixedDeltaTime)
        {
            long started = Stopwatch.GetTimestamp();
            using var _zone = V12Profiler.BeginZone("GameRoot.FixedUpdate", V12Profiler.Colors.World);

            // Recompute visibility/simulation so a focused or pinned session can
            // start ticking without a separate start call. ActiveWorlds keeps its
            // old meaning: the simulated set.
            WorldManager.ReconcileAll();

            // Snapshot the world set once so pose capture and the update pass
            // see the same list even if something toggles visibility mid-step.
            _steppedWorlds.Clear();
            foreach (var world in WorldManager.ActiveWorlds)
            {
                if (world.TickingEnabled)
                    _steppedWorlds.Add(world);
            }

            // Replicated worlds are not in the simulated set, so their components
            // never tick on their own. Collect the ones the replica pass below
            // will tick so they are captured too. A client that joins a host
            // moves its session from simulated to remote; without a fresh capture
            // the presented pose stays at the last local step and the client's
            // camera renders the spawn pose forever.
            _replicaWorlds.Clear();
            foreach (var session in WorldManager.Sessions)
            {
                if (!session.SimulateRemoteWorld) continue;
                if (session.Applied.Simulated || !session.Applied.Hydrated) continue;
                if (session.World.TickingEnabled)
                    _replicaWorlds.Add(session.World);
            }

            if (RenderInterpolation)
            {
                foreach (var world in _steppedWorlds)
                    world.BeginRenderPoseSnapshot();
                foreach (var world in _replicaWorlds)
                    world.BeginRenderPoseSnapshot();
            }

            // Scene edits land between two steps, before any world ticks, so the
            // tracker, netcode and capture all observe one coherent change.
            Introspection.DrainCommands(Simulation.Tick);

            foreach (var world in _steppedWorlds)
            {
                var session = WorldManager.FindSession(world);
                world.Update(
                    fixedDeltaTime,
                    session?.Authorities,
                    session?.LocalPlayerId ?? 0L,
                    isHost: session is null || session.Authority != WorldAuthority.Remote,
                    isReplicationSuppressed: session is null ? null : session.IsReplicationSuppressed);
            }

            // Replicated worlds are not in the simulated set, so their components
            // never tick on their own. Tick them for the elements this peer
            // simulates (its grabbed/owned objects) plus any replica-only
            // presentation components. This is a separate pass on purpose: it must
            // not pull a remote world into ActiveWorlds, which would also start
            // host-owned physics, audio and capture for it.
            foreach (var world in _replicaWorlds)
            {
                if (WorldManager.FindSession(world) is not { } session) continue;
                world.Update(fixedDeltaTime, session.Authorities, session.LocalPlayerId, isHost: false,
                    isReplicationSuppressed: session.IsReplicationSuppressed);
            }

            // Session-owned channels are independent of the legacy process-wide
            // SyncManager. No-op until a link attaches a sender.
            foreach (var session in WorldManager.Sessions)
                session.PumpReplication(fixedDeltaTime);

            Registry.Update(fixedDeltaTime);

            try { OnFixedUpdate?.Invoke(fixedDeltaTime); } catch { }

            // End-of-step pose is taken after physics and gameplay services have
            // written their transforms, so interpolation sees the final pose.
            // Remote worlds land here too, after replication has applied the
            // host's state for this step.
            if (RenderInterpolation)
            {
                foreach (var world in _steppedWorlds)
                    world.EndRenderPoseSnapshot();
                foreach (var world in _replicaWorlds)
                    world.EndRenderPoseSnapshot();
            }

            _steppedWorlds.Clear();
            _replicaWorlds.Clear();

            LastFixedUpdateMilliseconds = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            AverageFixedUpdateMilliseconds = AverageFixedUpdateMilliseconds <= 0
                ? LastFixedUpdateMilliseconds
                : AverageFixedUpdateMilliseconds * 0.9 + LastFixedUpdateMilliseconds * 0.1;
        }

        // Input handler that toggles the core Dashboard/Inspector on Escape or Dash.
        class DashboardInputHandler : IInputHandler
        {
            private readonly IDashboard _dash;

            public DashboardInputHandler(IDashboard dash) { _dash = dash; }

            public void OnInputEvent(InputEvent evt)
            {
                if (evt == null) return;
                try
                {
                    // Toggles Dashboard (which serves as the Inspector UI)
                    if (evt.Type == InputEventType.ButtonDown && (evt.Name == "Escape" || evt.Name == "dash"))
                    {
                        if (_dash.IsOpen)
                            _dash.Close();
                        else
                            _dash.Open();
                    }
                }
                catch { }
            }
        }

        /// <summary>Compatibility alias for <see cref="FocusWorld(World?)"/>.</summary>
        public void SelectWorld(World world)
        {
            using var _zone = V12Profiler.BeginZone("GameRoot.SelectWorld", V12Profiler.Colors.World);
            FocusWorld(world);
        }

        /// <summary>
        /// Focus a world for input, UI, and the main camera. Returns false when the
        /// world is not registered with the root.
        /// </summary>
        public bool FocusWorld(World? world)
        {
            using var _zone = V12Profiler.BeginZone("GameRoot.FocusWorld", V12Profiler.Colors.World);
            return WorldManager.FocusWorld(world);
        }

        /// <summary>Focus a world by name. Returns false when it is not loaded.</summary>
        public bool FocusWorld(string worldName)
        {
            using var _zone = V12Profiler.BeginZone("GameRoot.FocusWorld(name)", V12Profiler.Colors.World);
            return WorldManager.FocusWorld(worldName);
        }

        /// <summary>Focus one session directly. Pass null to clear focus.</summary>
        public bool FocusSession(WorldSession? session)
        {
            using var _zone = V12Profiler.BeginZone("GameRoot.FocusSession", V12Profiler.Colors.World);
            return WorldManager.FocusSession(session);
        }

        /// <summary>Close a session. See <see cref="WorldManager.Close"/>.</summary>
        public WorldCloseResult CloseWorld(WorldSession? session, WorldCloseOptions? options = null)
        {
            using var _zone = V12Profiler.BeginZone("GameRoot.CloseWorld", V12Profiler.Colors.World);
            return WorldManager.Close(session, options);
        }
        // TODO: remove this; it belongs in game-specific code.
        // /// <summary>
        // /// Teleport the local Player to the given world's SpawnPosition.
        // /// Resets position, rotation, and velocity. If no world is specified, uses SelectedWorld.
        // /// </summary>
        // public void TeleportPlayerToSpawn(World? world = null)
        // {
        //     using var _zone = V12Profiler.BeginZone("GameRoot.TeleportPlayerToSpawn", V12Profiler.Colors.World);
        //     world ??= SelectedWorld;
        //     if (world == null) return;

        //     var player = Player;
        //     if (player == null) return;

        //     var spawn = world.SpawnPosition;

        //     player.LocalTransform = new TRS
        //     {
        //         Position = spawn,
        //         Rotation = System.Numerics.Quaternion.Identity,
        //         Scale = System.Numerics.Vector3.One
        //     };

        //     // Notify the physics system so it reads the new transform immediately
        //     player.MarkDirty();
        // }

        public bool SelectWorldByName(string name)
        {
            using var _zone = V12Profiler.BeginZone("GameRoot.SelectWorldByName", V12Profiler.Colors.World);
            return FocusWorld(name);
        }

        public void DeselectWorld() => FocusSession(null);

        // Templates: mapping from template name -> factory that creates a World given the desired name
        public Dictionary<string, Func<string, World>> Templates { get; } = new Dictionary<string, Func<string, World>>(StringComparer.OrdinalIgnoreCase);

        public World CreateWorld(string worldName, string? templateName = null)
        {
            using var _zone = V12Profiler.BeginZone("GameRoot.CreateWorld", V12Profiler.Colors.World);
            if (string.IsNullOrWhiteSpace(worldName))
            {
                // generate a default name if none provided
                worldName = $"World_{Guid.NewGuid():N}";
            }

            // return existing world if name already used
            var existing = Worlds.Find(w => w.WorldName == worldName);
            if (existing != null)
            {
                FocusWorld(existing);
                return existing;
            }

            World world;
            if (!string.IsNullOrEmpty(templateName) && Templates.TryGetValue(templateName, out var factory))
            {
                world = factory(worldName);
            }
            else
            {
                world = new World(worldName);
            }

            

         

            WorldManager.OpenWorld(world, focus: true);
            return world;
        }

        public World LoadArchiveWorld(string path)
        {
            using var _zone = V12Profiler.BeginZone("GameRoot.LoadArchiveWorld", V12Profiler.Colors.World);
            var resolver = new V12AssetResolver();
            var templates = new WorldTemplateProvider();
            var result = WorldLoader.LoadFromArchive(path, resolver, templates);
            var world = result.World;

            Registry.Register("AssetResolver", resolver);
            Registry.Register("TemplateProvider", templates);
            world.ExtractPath = result.TempDirectory;
            world.MountPoint = result.MountPoint;

            WorldManager.OpenWorld(world, focus: true);
            return world;
        }

        /// <summary>
        /// Publish MeshComponent data into SyncValues for all meshes in a world (recursive).
        /// Call this on the authoritative side before sending WorldSync so clients receive
        /// both the BSON-serialized component (via AncientCompressor) AND the SyncValue-level
        /// mesh data (via SyncManager batches).
        /// </summary>
        public void PublishWorldMeshSyncValues(World world)
        {
            using var _zone = V12Profiler.BeginZone("GameRoot.PublishWorldMeshSyncValues", V12Profiler.Colors.World);
            if (world?.Root == null) return;
            foreach (var element in world.Root)
            {
                PublishElementMeshSyncValues(element);
            }
        }

        private void PublishElementMeshSyncValues(IWorldElement element)
        {
            using var _zone = V12Profiler.BeginZone("GameRoot.PublishElementMeshSyncValues", V12Profiler.Colors.World);
            var mesh = element.GetComponent<MeshComponent>();
            mesh?.PublishMeshToSyncAuthoritative();

            foreach (var child in element.Children)
            {
                PublishElementMeshSyncValues(child);
            }
        }
    }
    
}


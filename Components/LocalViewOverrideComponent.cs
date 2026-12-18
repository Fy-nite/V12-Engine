using System;
using System.Collections.Generic;
using V12.Core;
using V12.Core.Core.Interfaces;

namespace V12.Components;

/// <summary>
/// Hides chosen elements for this peer's own view only. The elements stay
/// visible in the world and on every other peer's screen; only the local
/// <see cref="IWorldElement.Active"/> state is changed, and that state is not
/// replicated.
/// <para>
/// Use it on a player body to drop the head for a first-person camera while
/// other players still see it, and to hide replicated hands while tracked XR
/// hands are drawn. <see cref="Targets"/> are always hidden locally;
/// <see cref="XrTargets"/> are hidden only while an XR tracking service is
/// registered.
/// </para>
/// <para>
/// Targets are element names or paths relative to this component's owner:
/// <c>Head</c> searches the owner's subtree, <c>XRRig/Head</c> is an exact
/// path, <c>../Avatar_1005/Head</c> walks up, and <c>/Avatar_1005/Head</c>
/// resolves from the world root. The component also works for skinned
/// characters: name the element that carries the
/// <c>SkinnedMeshRendererComponent</c> for the head part.
/// </para>
/// <para>
/// <see cref="OnlyForLocalOwner"/> defaults to true: the override applies only
/// on the peer that simulates the owner element, so a client hides its own
/// head while the host and other clients keep seeing it.
/// </para>
/// </summary>
[ComponentEntry("RENDER", "Local View Override", SingleInstance = true, SortOrder = 12, Icon = "eye-slash")]
public sealed class LocalViewOverrideComponent : ComponentBase
{
    private static readonly char[] TargetSeparators = { ';', ',', '\n', '\r' };
    private static readonly char[] PathSeparators = { '/', '\\' };

    private readonly Dictionary<IWorldElement, bool> _hidden = new();
    private readonly List<IWorldElement> _restore = new();
    private readonly HashSet<IWorldElement> _desired = new();
    private string _cachedTargets = string.Empty;
    private string _cachedXrTargets = string.Empty;
    private string[] _targetTokens = Array.Empty<string>();
    private string[] _xrTargetTokens = Array.Empty<string>();

    public LocalViewOverrideComponent()
    {
        // Presentation-only: every peer must run it so each local viewer can
        // decide what it hides. Authority is checked when OnlyForLocalOwner is on.
        SimulationScope = ComponentSimulationScope.Everywhere;
    }

    /// <summary>Disable the override without removing the component.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Element names or paths hidden for this peer, always.</summary>
    public string Targets { get; set; } = string.Empty;

    /// <summary>Extra names or paths hidden only while XR is active.</summary>
    public string XrTargets { get; set; } = string.Empty;

    /// <summary>
    /// When true (the default), only the peer that simulates the owner element
    /// (or one of its ancestors) applies the override. Other peers keep the full
    /// element visible.
    /// </summary>
    public bool OnlyForLocalOwner { get; set; } = true;

    public override string Name => "Local View Override";
    public override string Description => "Hides chosen elements for this peer's view only";

    public override void OnDetach(IWorldElement element)
    {
        RestoreAll();
        base.OnDetach(element);
    }

    public override void Update(float deltaTime)
    {
        var owner = Owner;
        if (owner is null) return;

        var root = GameRoot.Instance;
        bool xr = root?.Registry.Get("XRTrackingService") is not null;
        bool apply = Enabled && (!OnlyForLocalOwner || IsLocallySimulated(owner));

        _desired.Clear();
        if (apply)
        {
            EnsureTokens();
            ResolveInto(_targetTokens, owner, _desired);
            if (xr)
                ResolveInto(_xrTargetTokens, owner, _desired);
        }

        // Restore anything this component hid that no longer qualifies. Store
        // the value it had before we touched it so an already-inactive element
        // (hidden by game logic) stays inactive.
        if (_hidden.Count > 0)
        {
            _restore.Clear();
            foreach (var pair in _hidden)
                if (!_desired.Contains(pair.Key))
                    _restore.Add(pair.Key);

            foreach (var element in _restore)
            {
                SetActive(element, _hidden[element]);
                _hidden.Remove(element);
            }

            _restore.Clear();
        }

        foreach (var element in _desired)
        {
            if (_hidden.ContainsKey(element)) continue;

            _hidden[element] = element.Active;
            SetActive(element, false);
        }
    }

    private void RestoreAll()
    {
        foreach (var pair in _hidden)
            SetActive(pair.Key, pair.Value);

        _hidden.Clear();
    }

    private static bool IsLocallySimulated(IWorldElement element)
    {
        // Local-only subtrees never replicate, so they are always this peer's.
        if (LocalOnlyComponent.IsExcludedFromSync(element)) return true;

        var root = GameRoot.Instance;
        if (root is null) return true;

        var world = root.FindOwningWorld(element);
        if (world is null) return true;

        var session = root.FindWorldSession(world);
        if (session is null) return true;

        // Authority is assigned to a body root, not each child. Walk up to the
        // first explicit assignment so attaching the override directly to a
        // skinned head part still resolves to the avatar that owns it.
        bool hostSimulatesUnowned = session.Authority != WorldAuthority.Remote;
        long localPlayerId = session.LocalPlayerId;

        for (var current = element; current is not null; current = current.Parent)
        {
            long simulating = session.Authorities.GetSimulatingPlayer(world, current);
            if (simulating != 0)
                return simulating == localPlayerId;

            if (hostSimulatesUnowned)
                return true;
        }

        return false;
    }

    private static void SetActive(IWorldElement element, bool active)
    {
        if (element.Active != active)
            element.Active = active;
    }

    private void EnsureTokens()
    {
        if (!string.Equals(_cachedTargets, Targets, StringComparison.Ordinal))
        {
            _cachedTargets = Targets;
            _targetTokens = ParseTokens(Targets);
        }

        if (!string.Equals(_cachedXrTargets, XrTargets, StringComparison.Ordinal))
        {
            _cachedXrTargets = XrTargets;
            _xrTargetTokens = ParseTokens(XrTargets);
        }
    }

    private static string[] ParseTokens(string? spec)
    {
        if (string.IsNullOrWhiteSpace(spec))
            return Array.Empty<string>();

        var raw = spec.Split(TargetSeparators, StringSplitOptions.RemoveEmptyEntries);
        var tokens = new List<string>(raw.Length);
        foreach (var token in raw)
        {
            string trimmed = token.Trim();
            if (trimmed.Length > 0)
                tokens.Add(trimmed);
        }

        return tokens.ToArray();
    }

    private static void ResolveInto(IReadOnlyList<string> tokens, IWorldElement owner, HashSet<IWorldElement> output)
    {
        for (int i = 0; i < tokens.Count; i++)
        {
            var element = Resolve(tokens[i], owner);
            if (element is not null)
                output.Add(element);
        }
    }

    private static IWorldElement? Resolve(string token, IWorldElement owner)
    {
        if (token is "." || string.Equals(token, "self", StringComparison.OrdinalIgnoreCase))
            return owner;

        if (token[0] == '/')
            return ResolveAbsolute(token, owner);

        if (token.IndexOfAny(PathSeparators) >= 0)
            return ResolvePath(token, owner);

        // A plain name searches the owner's subtree, which covers imported model
        // parts and hand-made rigs alike.
        return owner.FindChildByNameRecursive(token)
            ?? (string.Equals(owner.Name, token, StringComparison.OrdinalIgnoreCase) ? owner : null);
    }

    private static IWorldElement? ResolvePath(string token, IWorldElement owner)
    {
        var current = owner;
        foreach (var segment in token.Split(PathSeparators, StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment is ".")
                continue;

            if (segment is "..")
            {
                current = current.Parent;
                if (current is null) return null;
                continue;
            }

            current = FindChild(current, segment);
            if (current is null) return null;
        }

        return current;
    }

    private static IWorldElement? ResolveAbsolute(string token, IWorldElement owner)
    {
        var root = owner.GetRoot();
        var segments = token.Split(PathSeparators, StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0) return root;

        IWorldElement current;
        int index = 0;

        if (string.Equals(segments[0], root.Name, StringComparison.OrdinalIgnoreCase))
        {
            current = root;
            index = 1;
        }
        else
        {
            current = FindChild(root, segments[0]);
            if (current is null) return null;
            index = 1;
        }

        for (; index < segments.Length; index++)
        {
            if (segments[index] is ".") continue;
            current = FindChild(current, segments[index]);
            if (current is null) return null;
        }

        return current;
    }

    private static IWorldElement? FindChild(IWorldElement parent, string name)
    {
        foreach (var child in parent.Children)
            if (string.Equals(child.Name, name, StringComparison.OrdinalIgnoreCase))
                return child;

        return null;
    }
}

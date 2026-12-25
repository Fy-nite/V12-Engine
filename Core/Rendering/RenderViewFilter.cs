using System;
using System.Collections.Generic;
using V12.Rendering;

namespace V12.Core.Rendering;

/// <summary>
/// Resolves per-view routing for renderables that opt out of specific views
/// (<see cref="RenderableSnapshot.ExcludedViewIds"/>). A renderable with
/// exclusions is emitted once per remaining matching view with that view's id,
/// which the renderer contract already routes as a single-view item.
/// </summary>
internal static class RenderViewFilter
{
    /// <summary>
    /// Returns true when the renderable carries view exclusions and
    /// <paramref name="allowedViews"/> holds the view ids it still renders in
    /// (possibly none, meaning it is hidden everywhere). False means the
    /// renderable has no exclusions and should be emitted once with its own
    /// <see cref="RenderableSnapshot.ViewId"/>.
    /// </summary>
    public static bool TryResolveAllowedViews(
        in RenderableSnapshot renderable,
        IReadOnlyList<RenderViewSnapshot> views,
        List<long> allowedViews)
    {
        allowedViews.Clear();

        if (renderable.ExcludedViewIds is not { Length: > 0 } excluded)
            return false;

        // No explicit views: the producer falls back to one implicit view, and
        // an exclusion naming a view element cannot apply to it.
        if (views.Count == 0)
            return false;

        // An explicit view restriction already names exactly one view.
        if (renderable.ViewId != 0)
        {
            if (Array.IndexOf(excluded, renderable.ViewId) < 0)
                allowedViews.Add(renderable.ViewId);
            return true;
        }

        uint itemMask = renderable.LayerMask == 0
            ? RenderLayers.Default
            : renderable.LayerMask;

        for (int i = 0; i < views.Count; i++)
        {
            var view = views[i];
            if (!view.IsActive) continue;

            // Scene content only routes into views of its own world. UI-style
            // renderables with no world keep their old any-view behavior.
            if (renderable.WorldId != Guid.Empty &&
                view.WorldId != Guid.Empty &&
                view.WorldId != renderable.WorldId)
            {
                continue;
            }

            uint viewMask = view.LayerMask == 0 ? RenderLayers.Default : view.LayerMask;
            if ((viewMask & itemMask) == 0) continue;
            if (Array.IndexOf(excluded, view.ViewId) >= 0) continue;

            allowedViews.Add(view.ViewId);
        }

        return true;
    }
}

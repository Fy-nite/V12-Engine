using System.Collections.Generic;
using V12.Core;
using V12.Core.Core.Interfaces;
using V12.Core.Persistence;
using V12.Rendering;

namespace V12.Components
{
    /// <summary>
    /// Per-element render routing. The layer mask controls which views see the
    /// element; <see cref="ViewId"/> restricts it to one explicit view (used by
    /// nested 3D UI), while 0 means every matching view.
    /// <see cref="ExcludedViewIds"/> is the complement: the element renders in
    /// every matching view except the listed ones.
    /// </summary>
    [ComponentEntry("RENDER", "Render Filter", SingleInstance = true, SortOrder = 6, Icon = "filter")]
    public class RenderFilterComponent : ComponentBase, IRemapElementIds
    {
        public override string Name => "Render Filter";
        public override string Description => "Layer and view routing for a renderable";

        public uint LayerMask { get; set; } = RenderLayers.Default;

        /// <summary>0 renders in every matching view; otherwise only this view.</summary>
        public long ViewId { get; set; }

        /// <summary>
        /// Views this element is hidden from, as RenderViewComponent element
        /// ids. The element keeps rendering in every other matching view, so
        /// one object can be invisible to a first-person camera while a mirror
        /// still shows it. Empty renders normally.
        /// </summary>
        public List<long> ExcludedViewIds { get; set; } = new();

        /// <summary>True when this element should not render in the given view.</summary>
        public bool ExcludesView(long viewId)
        {
            if (viewId == 0) return false;
            for (int i = 0; i < ExcludedViewIds.Count; i++)
                if (ExcludedViewIds[i] == viewId) return true;
            return false;
        }

        /// <summary>True when the filter routes exactly like no filter at all.
        /// A component that created one to add exclusions can remove it again
        /// once this holds.</summary>
        public bool IsDefaultRouting
            => LayerMask == RenderLayers.Default && ViewId == 0 && ExcludedViewIds.Count == 0;

        public void RemapElementIds(IReadOnlyDictionary<long, long> map)
        {
            if (ViewId != 0 && map.TryGetValue(ViewId, out long view))
                ViewId = view;

            for (int i = 0; i < ExcludedViewIds.Count; i++)
            {
                if (ExcludedViewIds[i] != 0 && map.TryGetValue(ExcludedViewIds[i], out long excluded))
                    ExcludedViewIds[i] = excluded;
            }
        }

        public override IWorldElement BuildUI()
        {
            return new Element();
        }

        public override void BuildInspector(V12.Core.UI.IInspector inspector)
        {
            inspector.Section("Render Filter");
            inspector.String("Layer Mask", () => LayerMask.ToString(), v =>
            {
                LayerMask = uint.TryParse(v, out var parsed) ? parsed : RenderLayers.Default;
            });
            inspector.String("View Id", () => ViewId.ToString(), v =>
            {
                ViewId = long.TryParse(v, out var parsed) ? parsed : 0;
            });
            inspector.String("Excluded View Ids", () => string.Join(",", ExcludedViewIds), v =>
            {
                ExcludedViewIds = ParseIdList(v);
            });
        }

        private static List<long> ParseIdList(string? text)
        {
            var ids = new List<long>();
            if (string.IsNullOrWhiteSpace(text)) return ids;

            foreach (var token in text!.Split(',', ';', ' ', '\n', '\r', '\t'))
            {
                if (long.TryParse(token.Trim(), out long id) && id != 0)
                    ids.Add(id);
            }

            return ids;
        }
    }
}

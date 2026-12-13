using System;
using System.Collections.Generic;

namespace V12.Core.Rendering
{
    /// <summary>What a <see cref="UINode"/> represents.</summary>
    public enum UIWidgetKind
    {
        Canvas,
        Panel,
        Label,
        Button,
        Toggle,
        Checkbox,
        Slider,
        ProgressBar,
        TextInput,
        Image,
        Icon,
        Rect,
        PieMenu,
        HLayout,
        VLayout,
        Viewport,
        Splitter,
        Tree,
        Scroll,
        // ── Origami widgets (engine-level, rendered by ProwlPaperRenderer) ──
        CodeEditor,
        DockSpace,
        DockPanel,
        PropertyGrid,
        Tabs,
        Table,
        Dropdown,
        Separator,
        Spinner,
        FileDialog,
        NodeGraph,
        AxisGizmo,
        Unknown,
    }

    /// <summary>
    /// One node of the UI tree V12 hands to an <c>IUIRenderer</c>. Nodes are keyed by
    /// <see cref="Id"/> (the owning element's id) so a retained backend can reconcile
    /// create/update/destroy across frames.
    /// </summary>
    public sealed class UINode
    {
        /// <summary>Element id — the reconciliation key.</summary>
        public long Id;

        /// <summary>Parent node id; 0 means "child of the canvas root".</summary>
        public long ParentId;

        public string Name = "";
        public UIWidgetKind Kind;

        // ── Canvas ──────────────────────────────────────────────────────────
        public bool ScreenSpace = true;
        public float AnchorX = 0.5f;
        public float AnchorY = 0.5f;

        /// <summary>Screen-space canvas draws as an absolute overlay, out of the
        /// root flow. Content is placed by AnchorX/AnchorY over the viewport.</summary>
        public bool Overlay;

        /// <summary>Canvas priority. Overlay canvases use it as extra layer weight.</summary>
        public int Layer;

        /// <summary>False makes the canvas a display-only surface: it still draws,
        /// but the backend must not use the canvas box as a pointer/focus target.
        /// Child widgets are still emitted normally.</summary>
        public bool Interactive = true;

        /// <summary>Optional world-canvas shader profile, e.g. <c>flat</c>.</summary>
        public string WorldShader = "";

        // ── Box / layout ────────────────────────────────────────────────────
        public float Width;
        public float Height;
        public float CornerRadius;
        public float Spacing;
        public float Padding;
        public bool Absolute;
        public float OffsetX, OffsetY;
        public float BorderWidth;
        public string BorderColor = "";

        public float MinWidth = -1f, PreferredWidth = -1f, FlexibleWidth;
        public float MinHeight = -1f, PreferredHeight = -1f, FlexibleHeight;

        /// <summary>VLayout/HLayout/Splitter Expand flag: this container absorbs leftover
        /// space along the axis its parent lays out.</summary>
        public bool Expand;

        /// <summary>Splitter orientation: true = Vertical (top-to-bottom). false = Horizontal.</summary>
        public bool Vertical;

        // ── Content ─────────────────────────────────────────────────────────
        public string Text = "";
        public string Placeholder = "";   // text-input hint
        public float FontSize;            // label/button font size (0 = backend default)
        public string ImageSource = "";
        public bool PreserveAspect = true;

        /// <summary>"#rrggbb" background/tint; empty = use the backend default/theme.</summary>
        public string Color = "";

        /// <summary>Style hint from <c>UIStyleComponent</c> (e.g. "muted","accent","title","danger").</summary>
        public string StyleHint = "";
        public bool Flat;

        /// <summary>Anchor within the parent from <c>UIStyleComponent.Anchor</c> (e.g. "center"). Empty = flow layout.</summary>
        public string Anchor = "";

        /// <summary>Button extrusion depth in pixels (0 = flat). Backends that
        /// support it draw a hard offset shadowblip wall below the button face
        /// and sink the face by this amount while pressed.</summary>
        public float ExtrusionDepth;

        /// <summary>Vertical translation from <c>UIStyleComponent.TranslateY</c>.</summary>
        public float TranslateY;

        // ── Value widgets ───────────────────────────────────────────────────
        public float Value;
        public float Min;
        public float Max = 1f;
        public float Step;
        public bool Bool;   // toggle/checkbox state, or progress Indeterminate

        /// <summary>Render view id for <see cref="UIWidgetKind.Viewport"/>.
        /// 0 means the owning element id is the view id.</summary>
        public long ViewId;

        // ── Origami widgets ─────────────────────────────────────────────────
        /// <summary>Language id for CodeEditor (csharp, hlsl, json...)</summary>
        public string Language = "csharp";
        public bool ReadOnly;
        public int TabSize = 4;
        public int SelectedIndex;
        public Action<int>? OnSelected;

        // ── Origami dock space / panels ─────────────────────────────────────
        /// <summary>Dock space id a panel belongs to.</summary>
        public string DockId = "";
        /// <summary>Panel tab icon key.</summary>
        public string Icon = "";
        /// <summary>Panel tab can be closed.</summary>
        public bool Closable = true;
        /// <summary>Panel floats in its own window.</summary>
        public bool Floating;
        /// <summary>How the panel joins the tree: 0 = tab, 1 = horizontal split, 2 = vertical split.</summary>
        public int DockSplit;
        /// <summary>Split share (0..1) for non-tab joins.</summary>
        public float SplitRatio = 0.5f;
        /// <summary>Dock area inset in pixels.</summary>
        public float DockPadding;

        /// <summary>Extra inset of the dock area from each screen edge, in pixels.
        /// Lets a shell reserve a menu bar / toolbar / status strip.</summary>
        public float InsetTop, InsetBottom, InsetLeft, InsetRight;
        public bool AllowSplitting = true;
        public bool AllowFloating = true;
        public float FloatingX, FloatingY, FloatingWidth = 520f, FloatingHeight = 360f;
        /// <summary>Serialized Origami layout JSON (optional).</summary>
        public string LayoutJson = "";
        /// <summary>Tab title to activate when the dock space is rebuilt.</summary>
        public string ActiveTab = "";

        // ── Origami data widgets ───────────────────────────────────────────
        /// <summary>Tab strip titles, dropdown options, or breadcrumb labels.</summary>
        public List<string> Items = new();
        /// <summary>Table column headers (one flex column each).</summary>
        public List<string> Columns = new();
        /// <summary>Table rows; each row holds one string per column.</summary>
        public List<List<string>> Rows = new();
        public float RowHeight;
        public bool Bordered = true;
        /// <summary>Tab page index (-1 = not a tab page) and its label.</summary>
        public int TabIndex = -1;
        public string TabTitle = "";
        /// <summary>Objects a PropertyGrid inspects (public fields), plus the sink that
        /// re-renders when a field is edited.</summary>
        public List<object> Targets = new();
        /// <summary>Tree model when Kind is Tree.</summary>
        public V12.Components.UI.TreeComponent? Tree;
        public Action? OnDirty;
        /// <summary>PropertyGrid nesting depth.</summary>
        public int Depth;

        /// <summary>Axis gizmo directions: X.xy, Y.xy, Z.xy in screen space.</summary>
        public float[] GizmoAxes = System.Array.Empty<float>();
        public float GizmoRadius = 26f;

        // ── Pie menu ─────────────────────────────────────────────────────────
        /// <summary>One fill colour per sector, in item order.</summary>
        public List<string> PieColors = new();
        public int PieSelectedIndex;
        public float PieStartAngleDegrees = -90f;
        public float PieGapDegrees = 3f;
        public float PieCornerRadius = 12f;
        public float PieInnerRadius = 0.56f;
        public float PieOuterRadius = 1f;
        public string PieSelectedColor = "";
        public string PieSliceColor = "";
        public string PieBorderColor = "";
        public string PieSelectedBorderColor = "";
        public float PieSelectedBorderWidth;

        // ── Origami file dialog ─────────────────────────────────────────────
        /// <summary>0 = open, 1 = save, 2 = select folder.</summary>
        public int DialogMode;
        /// <summary>Directory the browser starts in ("" = platform default).</summary>
        public string StartPath = "";
        /// <summary>Extension suffixes, e.g. ".txt".</summary>
        public List<string> Filters = new();
        /// <summary>Labels matching <see cref="Filters"/>.</summary>
        public List<string> FilterLabels = new();
        /// <summary>Increments on every open/cancel request from the component.</summary>
        public long DialogRequestId;
        /// <summary>True when the latest request is a cancel.</summary>
        public bool DialogCancel;
        /// <summary>Draw the browser inline instead of as a modal overlay.</summary>
        public bool DialogInline;
        /// <summary>Last chosen path; empty when nothing was chosen.</summary>
        public string DialogResult = "";
        /// <summary>Invoked with the chosen path, or null on cancel.</summary>
        public Action<string?>? OnDialogResult;

        // ── Interaction sinks (the backend invokes these) ───────────────────
        public Action? OnClick;

        /// <summary>Pointer drag on a rect, in the backend's layout space
        /// (post-layout units, so screen pixels at UI scale 1). Lets panels
        /// implement drag-and-drop without a bespoke widget.</summary>
        public Action<float, float>? OnDragStart;
        public Action<float, float>? OnDragging;
        public Action<float, float>? OnDragEnd;
        public Action<float>? OnScroll;
        /// <summary>Text input focus change (true = focused).</summary>
        public Action<bool>? OnInputFocusChanged;
        /// <summary>Scroll metrics for a drawn scrollbar.</summary>
        public int ScrollItems, ScrollVisible, ScrollOffset;
        public bool ShowScrollBar;
        public Action<float>? OnValueChanged;
        public Action<bool>? OnToggled;
        public Action<string>? OnTextChanged;
    }

    /// <summary>A captured UI description handed to <see cref="V12.Core.Interfaces.IUIRenderer"/>.</summary>
    public sealed class UIFrame
    {
        public List<UINode> Nodes = new();
    }
}

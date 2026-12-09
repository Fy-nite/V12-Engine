using System;
using System.Collections.Generic;
using V12.Components;

namespace V12.Components.UI
{
    /// <summary>
    /// A backend-neutral pie chart / radial menu surface. It carries only the
    /// geometry and slice colours; the frontend draws the sectors. Labels and
    /// hit targets stay ordinary sibling UI elements, so the pie works equally
    /// well in a screen-space canvas or a world-space canvas.
    ///
    /// <see cref="SliceColors"/> defines the sector count: add one entry per
    /// sector, or call <see cref="SetSlices"/>. Empty entries fall back to
    /// <see cref="SliceColor"/>.
    /// </summary>
    [ComponentEntry("UI", "Pie Menu", SortOrder = 68, Icon = "chart-pie")]
    public class PieMenuComponent : ComponentBase
    {
        public override string Name => "Pie Menu";
        public override string Description => "Pie chart sectors for charts and radial menus";

        private int _selectedIndex;
        private float _startAngleDegrees = -90f;
        private float _gapDegrees = 3f;
        private float _cornerRadius = 14f;
        private float _innerRadius = 0.45f;
        private float _outerRadius = 1f;
        private string _sliceColor = "#252A33";
        private string _selectedColor = "#C9973F";
        private string _borderColor = "";
        private string _selectedBorderColor = "";
        private float _borderWidth;
        private float _selectedBorderWidth;

        /// <summary>Explicit size. Zero stretches to the parent's content box.</summary>
        public float Width { get; set; }
        public float Height { get; set; }

        /// <summary>Place the pie at (OffsetX, OffsetY) inside its parent instead of
        /// letting the parent's layout position it.</summary>
        public bool Absolute { get; set; }
        public float OffsetX { get; set; }
        public float OffsetY { get; set; }

        /// <summary>One fill colour per sector, in item order.</summary>
        public List<string> SliceColors { get; } = new();

        /// <summary>Sector that is drawn with <see cref="SelectedColor"/>. -1 none.</summary>
        public int SelectedIndex
        {
            get => _selectedIndex;
            set
            {
                if (_selectedIndex == value) return;
                _selectedIndex = value;
                MarkDirty();
                MarkUiDirty();
            }
        }

        /// <summary>Angle of the first sector's centre, in degrees. -90 starts at
        /// the top of the chart and sectors run clockwise.</summary>
        public float StartAngleDegrees
        {
            get => _startAngleDegrees;
            set { if (_startAngleDegrees == value) return; _startAngleDegrees = value; MarkDirty(); MarkUiDirty(); }
        }

        /// <summary>Empty gap between sectors, in degrees.</summary>
        public float GapDegrees
        {
            get => _gapDegrees;
            set { if (_gapDegrees == value) return; _gapDegrees = value; MarkDirty(); MarkUiDirty(); }
        }

        /// <summary>Corner rounding inside each sector, in pixels. Large values
        /// clamp to the sector thickness, which gives pill-shaped caps.</summary>
        public float CornerRadius
        {
            get => _cornerRadius;
            set { if (_cornerRadius == value) return; _cornerRadius = value; MarkDirty(); MarkUiDirty(); }
        }

        /// <summary>Inner radius as a fraction of the outer radius. 0 is a full pie.</summary>
        public float InnerRadius
        {
            get => _innerRadius;
            set { if (_innerRadius == value) return; _innerRadius = value; MarkDirty(); MarkUiDirty(); }
        }

        /// <summary>Outer radius as a fraction of half the element's smaller side.</summary>
        public float OuterRadius
        {
            get => _outerRadius;
            set { if (_outerRadius == value) return; _outerRadius = value; MarkDirty(); MarkUiDirty(); }
        }

        /// <summary>Fill for slices without their own colour.</summary>
        public string SliceColor
        {
            get => _sliceColor;
            set { if (_sliceColor == value) return; _sliceColor = value; MarkDirty(); MarkUiDirty(); }
        }

        /// <summary>Fill for <see cref="SelectedIndex"/>.</summary>
        public string SelectedColor
        {
            get => _selectedColor;
            set { if (_selectedColor == value) return; _selectedColor = value; MarkDirty(); MarkUiDirty(); }
        }

        /// <summary>Outline around every slice. Empty with
        /// <see cref="BorderWidth"/> 0 draws none.</summary>
        public string BorderColor
        {
            get => _borderColor;
            set { if (_borderColor == value) return; _borderColor = value; MarkDirty(); MarkUiDirty(); }
        }

        /// <summary>Outline around each sector. 0 draws none.</summary>
        public float BorderWidth
        {
            get => _borderWidth;
            set { if (_borderWidth == value) return; _borderWidth = value; MarkDirty(); MarkUiDirty(); }
        }

        /// <summary>Extra outline around <see cref="SelectedIndex"/>, drawn on top
        /// of the slices. Empty draws none.</summary>
        public string SelectedBorderColor
        {
            get => _selectedBorderColor;
            set { if (_selectedBorderColor == value) return; _selectedBorderColor = value; MarkDirty(); MarkUiDirty(); }
        }

        /// <summary>Width of the selection outline. 0 draws none.</summary>
        public float SelectedBorderWidth
        {
            get => _selectedBorderWidth;
            set { if (_selectedBorderWidth == value) return; _selectedBorderWidth = value; MarkDirty(); MarkUiDirty(); }
        }

        /// <summary>Raised when a sector is clicked with a pointer. The index is
        /// passed through unchanged; the pie itself does not confirm or select.</summary>
        [MongoDB.Bson.Serialization.Attributes.BsonIgnore]
        public Action<int>? SliceClicked { get; set; }

        public void SetSlices(IReadOnlyList<string>? colors)
        {
            SliceColors.Clear();
            if (colors != null)
                SliceColors.AddRange(colors);
            MarkDirty();
            MarkUiDirty();
        }

        public void SetSelected(int index)
        {
            if (_selectedIndex == index) return;
            _selectedIndex = index;
            MarkDirty();
            MarkUiDirty();
        }
    }
}

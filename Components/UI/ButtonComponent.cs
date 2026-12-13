using System;
using MongoDB.Bson.Serialization.Attributes;
using V12.Core;
using V12.Core.Core.Interfaces;
using V12.Core.Networking;
using V12.Core.UI;

namespace V12.Components.UI
{
    /// <summary>
    /// A clickable button UI element. Frontends render this as a pressable widget.
    /// The <see cref="OnClick"/> delegate is invoked when the user activates the button.
    /// </summary>
    [ComponentEntry("UI", "Button", SingleInstance = true, SortOrder = 11, Icon = "hand-pointer")]
    public class ButtonComponent : ComponentBase
    {
        public override string Name => "Button";
        public override string Description => "Clickable button";

        /// <summary>Visible text on the button face.</summary>
        public string Label { get; set; } = "Button";

        /// <summary>
        /// Extrusion depth in pixels (0 = flat, the default). Backends that
        /// support it draw a hard offset "shadowblip" wall below the face and
        /// sink the face by this amount while pressed, so the button reads as
        /// a chunky physical key. Only applies to the default (accent) button
        /// style; flat/selected/ghost buttons ignore it. The wall is drawn
        /// below the button's layout box (like a CSS shadow), so leave room
        /// underneath extruded buttons in a stack.
        /// </summary>
        public float ExtrusionDepth { get; set; }

        /// <summary>
        /// Named action invoked when the button is clicked and no
        /// <see cref="OnClick"/> delegate is attached. Register the handler with
        /// <c>UiActions.Register("name", ...)</c>. This is what lets WorldML wire
        /// a button with no C# closure.
        /// </summary>
        public string Action { get; set; } = string.Empty;

        /// <summary>Called by the frontend when the button is clicked / activated.
        /// A code reference, never serialized — clicks are forwarded as RPCs.</summary>
        [BsonIgnore]
        public Action OnClick { get; set; }

        public ButtonComponent() { }

        public ButtonComponent(string label, Action onClick = null)
        {
            Label = label ?? "Button";
            OnClick = onClick;
        }

        /// <summary>Invoke the click handler safely.</summary>
        public void InvokeClick()
        {
            try
            {
                if (OnClick != null)
                    OnClick();
                else
                    UiActions.Invoke(Action, new UiActionArgs(Owner));
            }
            catch { }

            // A click almost always changes something visible.
            GameRoot.Instance?.MarkRenderDirty();
        }

        /// <summary>
        /// Remote-callable press handler: the WorldCanvasSystem invokes this locally and
        /// also broadcasts it, so every peer with a matching element runs the same handler.
        /// </summary>
        [Remote]
        public void Press() => InvokeClick();
        public override IWorldElement BuildUI()
        {
            return new Element();
        }
    }
}

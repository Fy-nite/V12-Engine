using System.Numerics;
using V12.Components;

namespace V12.Core.Input
{
    /// <summary>
    /// The OpenXR hand joint order (XR_EXT_hand_tracking): palm, wrist, then
    /// each finger's chain ending in its tip. Renderer hosts fill a joint
    /// sample array in this order; avatar code reads directions from it
    /// without depending on any renderer or OpenXR binding.
    /// </summary>
    public enum XRHandJoint
    {
        Palm = 0,
        Wrist = 1,
        ThumbMetacarpal = 2,
        ThumbProximal = 3,
        ThumbDistal = 4,
        ThumbTip = 5,
        IndexMetacarpal = 6,
        IndexProximal = 7,
        IndexIntermediate = 8,
        IndexDistal = 9,
        IndexTip = 10,
        MiddleMetacarpal = 11,
        MiddleProximal = 12,
        MiddleIntermediate = 13,
        MiddleDistal = 14,
        MiddleTip = 15,
        RingMetacarpal = 16,
        RingProximal = 17,
        RingIntermediate = 18,
        RingDistal = 19,
        RingTip = 20,
        LittleMetacarpal = 21,
        LittleProximal = 22,
        LittleIntermediate = 23,
        LittleDistal = 24,
        LittleTip = 25,
        Max = 26,
    }

    /// <summary>Where a runtime's hand skeleton comes from.</summary>
    public enum XRHandTrackingSource
    {
        Unknown = 0,
        /// <summary>Optical cameras, data gloves or another direct sensor.</summary>
        Unobstructed = 1,
        /// <summary>Inferred from a held controller's sensors and inputs (SteamVR / Index etc).</summary>
        Controller = 2,
    }

    /// <summary>One hand joint sample in the headset tracking space (XROrigin-local).</summary>
    public struct XRHandJointSample
    {
        public Vector3 Position;
        public Quaternion Rotation;
        public bool PositionValid;
        public bool OrientationValid;
    }

    public static class XRHandTracking
    {
        public const int JointCount = (int)XRHandJoint.Max;
    }

    /// <summary>
    /// Optional renderer-provided hand skeleton source. A host that supports
    /// OpenXR hand tracking registers an implementation under the
    /// <c>XRTrackingService</c> registry key next to its pose service, so the
    /// engine and gameplay packages can consume driver skeletal input without
    /// referencing the renderer.
    /// </summary>
    public interface IXRHandTrackingSource
    {
        /// <summary>
        /// Copies the current joint samples for <paramref name="side"/> into
        /// <paramref name="destination"/> (which must have at least
        /// <see cref="XRHandTracking.JointCount"/> entries). Returns false when
        /// no tracking data is currently available for that hand.
        /// </summary>
        bool TryGetHandJoints(HandSide side, XRHandJointSample[] destination, out XRHandTrackingSource source);
    }
}

using System;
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

    /// <summary>
    /// Driver hand pose in the same tracking-element space as the XR hand
    /// elements: <see cref="PalmPosition"/> is the tracked palm centre and
    /// <see cref="PartRotation"/> maps the canonical avatar hand part frame
    /// (+X thumb/index side on the right and the mirrored X on the left, +Y
    /// fingers, +Z palm normal) into tracking space.
    /// </summary>
    public readonly record struct XRHandTrackingPose(Vector3 PalmPosition, Quaternion PartRotation);

    public static class XRHandTracking
    {
        public const int JointCount = (int)XRHandJoint.Max;

        /// <summary>
        /// Computes the palm frame (fingers, thumb side and palm normal) and
        /// palm position from tracked hand joints. Returns false when the wrist
        /// or knuckle anchors are missing, matching the finger capture gate.
        /// </summary>
        public static bool TryGetPalmFrame(
            ReadOnlySpan<XRHandJointSample> joints,
            HandSide side,
            out Vector3 palmPosition,
            out Quaternion partRotation)
        {
            palmPosition = default;
            partRotation = Quaternion.Identity;
            if (joints.Length < JointCount
                || !TryGetPalmBasis(joints, side,
                    out Vector3 wrist, out Vector3 sideAxis, out Vector3 upAxis, out Vector3 palmAxis))
                return false;

            palmPosition = TryPosition(joints, XRHandJoint.Palm, out Vector3 palm)
                ? palm
                : wrist + upAxis * 0.04f;

            // The model's right hand part frame is the canonical hand frame.
            // The left hand model is mirrored across X, so its first basis
            // vector points from the index side toward the little side.
            Vector3 xAxis = side == HandSide.Left ? -sideAxis : sideAxis;
            var basis = Matrix4x4.Identity;
            basis.M11 = xAxis.X; basis.M12 = xAxis.Y; basis.M13 = xAxis.Z;
            basis.M21 = upAxis.X; basis.M22 = upAxis.Y; basis.M23 = upAxis.Z;
            basis.M31 = palmAxis.X; basis.M32 = palmAxis.Y; basis.M33 = palmAxis.Z;
            partRotation = Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(basis));
            return true;
        }

        private static bool TryGetPalmBasis(
            ReadOnlySpan<XRHandJointSample> joints,
            HandSide side,
            out Vector3 wrist,
            out Vector3 sideAxis,
            out Vector3 upAxis,
            out Vector3 palmAxis)
        {
            wrist = default;
            sideAxis = default;
            upAxis = default;
            palmAxis = default;
            if (!TryPosition(joints, XRHandJoint.Wrist, out wrist)
                || !TryPosition(joints, XRHandJoint.MiddleProximal, out Vector3 middleProximal)
                || !TryPosition(joints, XRHandJoint.IndexProximal, out Vector3 indexProximal)
                || !TryPosition(joints, XRHandJoint.LittleProximal, out Vector3 littleProximal))
                return false;

            Vector3 upRaw = middleProximal - wrist;
            Vector3 sideRaw = indexProximal - littleProximal;
            float upLength = upRaw.Length();
            if (!float.IsFinite(upLength) || upLength < 1e-4f || sideRaw.LengthSquared() < 1e-8f)
                return false;
            upAxis = upRaw / upLength;

            Vector3 sideOrtho = sideRaw - upAxis * Vector3.Dot(sideRaw, upAxis);
            float sideLength = sideOrtho.Length();
            if (sideLength < 1e-4f)
                return false;
            sideAxis = sideOrtho / sideLength;

            Vector3 cross = Vector3.Cross(sideAxis, upAxis);
            float crossLength = cross.Length();
            if (crossLength < 1e-4f)
                return false;
            // Right hands: side x up points out of the palm. Left hands mirror it.
            palmAxis = cross / crossLength * (side == HandSide.Right ? 1f : -1f);
            return true;
        }

        private static bool TryPosition(
            ReadOnlySpan<XRHandJointSample> joints,
            XRHandJoint joint,
            out Vector3 position)
        {
            int index = (int)joint;
            if (index < 0 || index >= joints.Length || !joints[index].PositionValid)
            {
                position = default;
                return false;
            }
            position = joints[index].Position;
            return float.IsFinite(position.X) && float.IsFinite(position.Y) && float.IsFinite(position.Z);
        }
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

        /// <summary>
        /// Returns the tracked palm pose for <paramref name="side"/> in the
        /// same tracking-element space as the XR hand elements (after any
        /// runtime floor-lift adjustment), or false when no complete palm
        /// frame is currently available.
        /// </summary>
        bool TryGetHandPose(HandSide side, out XRHandTrackingPose pose);
    }
}

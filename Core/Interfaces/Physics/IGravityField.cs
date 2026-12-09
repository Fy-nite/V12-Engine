using System;
using System.Numerics;

namespace V12.Core.Interfaces.Physics
{
    /// <summary>
    /// A single point-mass gravity source. Position is world space and <see cref="Mu"/>
    /// is the standard gravitational parameter (G * mass). <see cref="SurfaceRadius"/>
    /// is only used to keep the field finite inside the body; it is not a collision shape.
    /// </summary>
    public readonly struct GravitySource
    {
        public readonly Vector3 Position;
        public readonly float Mu;
        public readonly float SurfaceRadius;

        /// <summary>
        /// Radius of this source's patched-conic frame. Zero means a root source
        /// (normally the star) that applies outside every child frame. When a
        /// point is inside one or more frames, only the smallest frame's source
        /// acts; the full point-mass sum is used only by fields that author no
        /// frames at all. This keeps a body on rails from being dragged out of
        /// its local orbit by the primary's un-cancelled pull.
        /// </summary>
        public readonly float SphereOfInfluence;

        /// <summary>World-space acceleration of an on-rails source's frame. A
        /// scripted planet still accelerates (a circular track needs the
        /// primary's centripetal pull), but the physics backend does not
        /// integrate kinematic bodies. Add this to the local frame so a ship
        /// inside the frame follows the planet instead of drifting away from it.
        /// Zero for freely falling or fixed sources.</summary>
        public readonly Vector3 FrameAcceleration;

        public GravitySource(
            Vector3 position,
            float mu,
            float surfaceRadius = 0f,
            float sphereOfInfluence = 0f,
            Vector3 frameAcceleration = default)
        {
            Position = position;
            Mu = mu;
            SurfaceRadius = surfaceRadius;
            SphereOfInfluence = sphereOfInfluence;
            FrameAcceleration = frameAcceleration;
        }

        /// <summary>Acceleration this source produces at a world position.</summary>
        public Vector3 AccelerationAt(Vector3 position)
        {
            var delta = Position - position;
            float actualRadius = delta.Length();
            if (actualRadius <= 1e-6f) return Vector3.Zero;

            // Outside the body this is the usual mu/r^2. Inside, clamp to the
            // surface value instead of letting the singularity explode, while
            // keeping the direction toward the centre.
            float radius = MathF.Max(actualRadius, SurfaceRadius > 0f ? SurfaceRadius : 1e-4f);
            var direction = delta / actualRadius;
            return direction * (Mu / (radius * radius));
        }
    }

    /// <summary>
    /// A sampled gravity field. Implementations are read on the physics thread
    /// during integration, so they must be immutable for the duration of a step.
    /// </summary>
    public interface IGravityField
    {
        /// <summary>Number of sources currently in the field.</summary>
        int SourceCount { get; }

        /// <summary>
        /// Copies the current sources into <paramref name="destination"/>.
        /// Returns the number copied. The destination may be larger than the field.
        /// </summary>
        int CopySources(Span<GravitySource> destination);

        /// <summary>Acceleration at a world position, using the patched-conic
        /// frame selection described on <see cref="GravitySource.SphereOfInfluence"/>.</summary>
        Vector3 SampleAcceleration(Vector3 position);
    }

    /// <summary>
    /// Shared sampling for point-mass fields. A field with no authored
    /// spheres of influence keeps the old behaviour (sum every source); once a
    /// source authors one, the smallest containing frame owns the point and the
    /// rest of the field is ignored until the point leaves it.
    /// </summary>
    public static class GravitySources
    {
        public static Vector3 SampleAcceleration(
            ReadOnlySpan<GravitySource> sources,
            Vector3 position)
        {
            int patchedIndex = -1;
            float smallestSoi = float.MaxValue;
            bool hasPatchedFrame = false;

            for (int i = 0; i < sources.Length; i++)
            {
                float soi = sources[i].SphereOfInfluence;
                if (soi <= 0f || sources[i].Mu <= 0f)
                    continue;

                hasPatchedFrame = true;
                float distance = (sources[i].Position - position).Length();
                if (distance > soi || soi >= smallestSoi)
                    continue;

                smallestSoi = soi;
                patchedIndex = i;
            }

            if (patchedIndex >= 0)
            {
                // A patched conic is a two-body problem inside the local frame.
                // Only the local body's gravity acts, plus that body's own
                // frame acceleration when it is moved on rails. Ancestor tidal
                // gradients are intentionally not added: the projected orbit,
                // reset speed and telemetry all use the local mu, so including
                // a large third-body term here would make the drawn conic and
                // the real trajectory disagree.
                var local = sources[patchedIndex];
                return local.AccelerationAt(position) + local.FrameAcceleration;
            }

            var acceleration = Vector3.Zero;
            if (hasPatchedFrame)
            {
                // Outside every child frame, only roots (SOI == 0) act. If a
                // field forgot to author a root, fall through to the old sum so
                // gameplay still gets a field instead of free fall.
                bool appliedRoot = false;
                for (int i = 0; i < sources.Length; i++)
                {
                    if (sources[i].SphereOfInfluence > 0f)
                        continue;

                    acceleration += sources[i].AccelerationAt(position);
                    appliedRoot = true;
                }

                if (appliedRoot)
                    return acceleration;
            }

            for (int i = 0; i < sources.Length; i++)
                acceleration += sources[i].AccelerationAt(position);

            return acceleration;
        }
    }

    /// <summary>
    /// Optional physics-backend capability: a backend that can apply a point
    /// gravity field in addition to its uniform <see cref="IPhysicsBackend.Gravity"/>.
    /// Bepu implements this; a host fallback may not.
    /// </summary>
    public interface IGravityFieldBackend
    {
        IGravityField? GravityField { get; set; }
    }
}

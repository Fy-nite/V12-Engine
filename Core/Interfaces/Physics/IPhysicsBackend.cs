using System.Numerics;

namespace V12.Core.Interfaces.Physics
{
    public interface IPhysicsBackend
    {
        /// <summary>Selection priority when several backends are registered. Higher wins.</summary>
        int Priority { get; }

        /// <summary>When true the backend advances itself; the engine should not call <see cref="Step"/>.</summary>
        bool AutoStep { get; set; }

        /// <summary>
        /// Uniform gravity applied to dynamic bodies, in addition to any
        /// <see cref="IGravityField"/> the backend supports. Set to zero for a
        /// pure point-gravity scene.
        /// </summary>
        Vector3 Gravity { get; set; }

        IPhysicsBody CreateBody(in PhysicsBodyDesc desc);
        void DestroyBody(IPhysicsBody body);

        /// <summary>
        /// Change the collision mask of a live body. Metadata-only: no body or
        /// shape is recreated, so a mask swap does not disturb the simulation
        /// state. Backends without filtering ignore it.
        /// </summary>
        void SetCollisionMask(IPhysicsBody body, uint mask) { }

        bool Raycast(in Ray ray, out RaycastHit hit);

        /// <summary>
        /// Cast a ray while ignoring one body. Vehicle wheel probes cast from a
        /// mount that sits inside the chassis collider, so the chassis must be
        /// excluded or the suspension sees its own body at zero distance.
        /// <para>
        /// The default forwards to <see cref="Raycast(in Ray, out RaycastHit)"/>,
        /// so a backend that has no filtering keeps working; a backend that can
        /// filter should override it.
        /// </para>
        /// </summary>
        bool Raycast(in Ray ray, IPhysicsBody? ignore, out RaycastHit hit)
            => Raycast(ray, out hit);

        /// <summary>
        /// Cast a ray that only sees colliders whose <see cref="IPhysicsBody.CollisionMask"/>
        /// overlaps <paramref name="mask"/>. A backend that cannot filter falls
        /// back to the unmasked overload.
        /// </summary>
        bool Raycast(in Ray ray, IPhysicsBody? ignore, uint mask, out RaycastHit hit)
            => Raycast(ray, ignore, out hit);

        /// <summary>
        /// Advance the simulation by <paramref name="deltaTime"/>. The engine's
        /// fixed clock calls this with a constant step; backends should not use
        /// wall-clock time here.
        /// </summary>
        void Step(float deltaTime);

        /// <summary>
        /// Move a kinematic body by <paramref name="delta"/> (world units). The
        /// body's position is updated and the actual translation applied is
        /// returned. A backend that supports collide-and-slide may return less
        /// than <paramref name="delta"/>; a backend without it returns the full
        /// delta.
        /// </summary>
        Vector3 MoveKinematic(IPhysicsBody body, Vector3 delta);

        /// <summary>
        /// Move a kinematic body by <paramref name="delta"/> over <paramref name="deltaTime"/>
        /// (seconds) as continuous motion. Backends should publish
        /// <c>delta / deltaTime</c> as the body's linear velocity and let their
        /// integrator advance the pose, so contacts solve against the same surface
        /// velocity the body is actually moving at. Do not also write the pose:
        /// Bepu integrates kinematic velocities, and a pose write would double-move
        /// the body.
        /// <para>
        /// Use this for moving platforms, planets and other scripted kinematic
        /// bodies. Use <see cref="MoveKinematic(IPhysicsBody, Vector3)"/> for a
        /// teleport or a collide-and-slide move (XR player, grabbed props).
        /// </para>
        /// <para>
        /// The default forwards to <see cref="MoveKinematic(IPhysicsBody, Vector3)"/>
        /// so existing backends keep their behaviour.
        /// </para>
        /// </summary>
        Vector3 MoveKinematic(IPhysicsBody body, Vector3 delta, float deltaTime)
            => MoveKinematic(body, delta);

        /// <summary>
        /// Joint two bodies with a ball socket whose anchor points are pulled
        /// together by a spring, with a hard cap on the force it may apply.
        /// <para>
        /// This is the primitive behind physical gripping: put one body at the
        /// held point (a kinematic anchor) and constrain the player to it, and
        /// the solver drags the player toward the hold. The cap is what stops a
        /// yank from launching anyone, and saturation is the natural signal for
        /// "let go" (see <c>PlayerAnchorComponent</c>).
        /// </para>
        /// <para>
        /// Offsets are in each body's local space. A backend without joints
        /// returns null so callers can fall back to forces.
        /// </para>
        /// </summary>
        IPhysicsConstraint? CreateBallSocketServo(
            IPhysicsBody bodyA, Vector3 localOffsetA,
            IPhysicsBody bodyB, Vector3 localOffsetB,
            float frequency, float dampingRatio, float maximumForce)
            => null;

        /// <summary>
        /// Move the anchor offsets of a servo created by
        /// <see cref="CreateBallSocketServo"/>. Call it every tick while a grab
        /// is held: updating the player-side offset from the tracked hand is
        /// what turns arm movement into a pull on the body.
        /// </summary>
        void UpdateBallSocketServo(IPhysicsConstraint constraint,
            Vector3 localOffsetA, Vector3 localOffsetB)
        {
        }

        /// <summary>Remove a constraint created by this backend. Safe to call twice.</summary>
        void RemoveConstraint(IPhysicsConstraint constraint)
        {
        }
    }
}

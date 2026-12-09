using System.Numerics;

namespace V12.Core.Interfaces.Physics
{
    /// <summary>
    /// A joint between two physics bodies. The engine only promises the shape of
    /// the handle: backends decide what the joint actually is (Bepu's ball socket,
    /// a distance servo, and so on). A constraint is created through
    /// <see cref="IPhysicsBackend"/> and removed with
    /// <see cref="IPhysicsBackend.RemoveConstraint"/>.
    /// </summary>
    public interface IPhysicsConstraint
    {
        /// <summary>False once the backend has removed it or the body went away.</summary>
        bool IsValid { get; }
    }
}

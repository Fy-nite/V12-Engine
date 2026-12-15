using System.Numerics;

namespace V12.Core.Core.Interfaces
{
    /// <summary>
    /// A component whose element needs full-detail terrain around it even when
    /// the camera is somewhere else.
    ///
    /// <c>VoxelPlanetComponent</c> unions every active anchor in the world into
    /// its LOD selection, and <c>VoxelColliderComponent</c> builds static bodies
    /// around them. That keeps a vehicle (or a remote player, or a rolling prop)
    /// out of the coarse LOD ring it would otherwise drive on when the camera is
    /// not riding it.
    ///
    /// The contract is engine-level on purpose: the voxel packages must not
    /// reference gameplay packages, and gameplay packages must not reference the
    /// voxel packages. <c>VehicleComponent</c> implements it out of the box; a
    /// game can add a small adapter component to any other element.
    /// </summary>
    public interface ILodFocusAnchor : IComponent
    {
        /// <summary>
        /// False hides the anchor for this selection pass. Return false while the
        /// element is inert or its body has not spawned yet.
        /// </summary>
        bool IsLodFocusActive { get; }

        /// <summary>The world-space point that needs the detail, in metres.</summary>
        Vector3 LodFocusPosition { get; }

        /// <summary>
        /// Radius kept at the finest LOD, in metres. Zero asks the planet to use
        /// its own default anchor radius.
        /// </summary>
        float LodFocusRadius { get; }
    }
}

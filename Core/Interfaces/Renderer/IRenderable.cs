using Assimp;
using Assimp.Unmanaged;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Numerics;
using System.Text;
using V12.Core.Core.Interfaces;
using static System.Net.Mime.MediaTypeNames;

namespace V12.Core.Interfaces.Renderer
{


    public struct TRS
    {
        public Vector3 Position;
        public Quaternion Rotation = Quaternion.Identity;
        public Vector3 Scale = Vector3.One;
        
        public TRS(Vector3? position = null, Quaternion? rotation = null, Vector3? scale = null)
        {
            Position = position ?? Vector3.Zero;
            Rotation = rotation ?? Quaternion.Identity;
            Scale = scale ?? Vector3.One;
        }
    }
    public enum RenderType
    {
        PrimitiveModel,
        RawElement,
        Mesh,
        Sprite,
        Text,
        Svg,
        ParticleSystem,
        Light,
        Custom
    }

    public interface IRenderable : IComponent, ISpatial
    {
        public RenderType RenderType { get; }
    }
    public enum LightType
    {
        Point,
        Directional,
        Spot,
        AreaLight
    }
    public enum CameraProjection
    {
        Perspective,
        Orthographic
    }

    public interface ICameraRenderable : ITransformRenderable
    {
        public float FieldOfView { get; }
        public float AspectRatio { get; }
        public float NearClip { get; }
        public float FarClip { get; }
        public bool IsCurrent { get; }
        public CameraProjection Projection { get; }
        public float OrthoSize { get; }
    }
    public interface ILightRenderable : ITransformRenderable
    {
        public Color Color { get; }
        public float Intensity { get; }
        public float Range { get; }
        public LightType Type { get; }
        public float Angle { get; }
        public float SpotSoftness { get; }
    }

    public interface ITransformRenderable : IRenderable
    {
        /// <summary>Mesh-LOCAL matrix: dimensions plus the component's offset
        /// relative to its element. Never contains element or world placement â€”
        /// V12 composes the world matrix (mesh-local Ã— element
        /// <c>WorldTransform</c>, inner-to-outer row-vector order, like
        /// <c>local Ã— parent</c> everywhere else) and renderers consume that.
        /// See <see cref="ISpatial"/>.</summary>
        public Matrix4x4 Transform { get; }
        public bool IsWorldLocked { get; }  // true = world space, false = body/hand-locked for XR
    }

    /// <summary>Meshes never carry transforms: placement lives only on
    /// elements (<see cref="ISpatial"/> / element <c>WorldTransform</c>).
    /// A mesh is pure geometry (verts/indices) parameterized by dims.</summary>
    public interface IMeshRenderable : IRenderable
    {
        public string Name { get; }
        public double[] MeshPoints { get; }
        public uint[] Indices { get; }
        public Material Material { get; }

        /// <summary>
        /// Optional flat UV0 array [u0, v0, u1, v1, ...] parallel to
        /// <see cref="MeshPoints"/>. Null means the producer generates a
        /// fallback planar projection.
        /// </summary>
        public double[]? MeshUvs => null;

        /// <summary>
        /// Optional flat normals [x0, y0, z0, ...] parallel to
        /// <see cref="MeshPoints"/>. Null means the producer derives smooth
        /// normals from the triangle winding, so authored shading (the file's
        /// own normals) is only kept when a source actually publishes them.
        /// </summary>
        public double[]? MeshNormals => null;

        /// <summary>
        /// Optional flat vertex colours [r0, g0, b0, a0, r1, g1, b1, a1, ...]
        /// parallel to <see cref="MeshPoints"/>, in linear 0..1. Null means the
        /// producer fills opaque white, so a mesh only pays for this stream when
        /// it actually paints per-vertex (voxel strata, baked terrain shading).
        /// </summary>
        public double[]? MeshColors => null;

        /// <summary>
        /// Optional per-vertex tangents packed xyzw [x0, y0, z0, w0, ...]
        /// parallel to <see cref="MeshPoints"/>; w is the binormal sign, the
        /// usual per-vertex tangent layout. Null means the mesh has no tangents
        /// and normal maps are skipped rather than guessed.
        /// </summary>
        public double[]? MeshTangents => null;
    }


    public interface ISpriteRenderable : ITransformRenderable
    {
        public ITexture Texture { get; }
        public Vector2 Size { get; }
        public Color Tint { get; }
        public WorldBillboardMode Billboard => WorldBillboardMode.None;
    }

    public enum WorldBillboardMode
    {
        None,
        Enabled,
        YAxis,
    }

    public interface ITextRenderable : ITransformRenderable
    {
        public string Text { get; }
        public Font Font { get; }
        public Color Color { get; }
        public float FontSize { get; }
    }

    public interface ISvgRenderable : ITransformRenderable
    {
        public string SvgContent { get; }
        public Vector2 Size { get; }
        public Color Tint { get; }
        public WorldBillboardMode Billboard => WorldBillboardMode.None;
    }
}

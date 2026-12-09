using System;
using System.Collections.Generic;
using System.Numerics;

namespace V12.Components.Renderables
{
    /// <summary>One bone's local transform, as stored in a sampled clip.</summary>
    public readonly record struct BoneLocal(Vector3 Position, Quaternion Rotation, Vector3 Scale)
    {
        public static BoneLocal Identity => new(Vector3.Zero, Quaternion.Identity, Vector3.One);

        /// <summary>Decomposes a local matrix into TRS. A matrix that cannot be
        /// decomposed keeps its translation so the bone still lands somewhere
        /// sensible instead of collapsing to the origin.</summary>
        public static BoneLocal FromMatrix(Matrix4x4 matrix)
        {
            if (Matrix4x4.Decompose(matrix, out Vector3 scale, out Quaternion rotation, out Vector3 position))
                return new BoneLocal(position, rotation, scale);

            return new BoneLocal(
                new Vector3(matrix.M41, matrix.M42, matrix.M43),
                Quaternion.Identity,
                Vector3.One);
        }

        public Matrix4x4 ToMatrix() =>
            Matrix4x4.CreateScale(Scale) *
            Matrix4x4.CreateFromQuaternion(Rotation) *
            Matrix4x4.CreateTranslation(Position);
    }

    /// <summary>
    /// One uniformly sampled clip in a backend-neutral form. Frames are
    /// flattened as <c>frame * BoneCount + bone</c>.
    /// </summary>
    public sealed class SkeletalClipData
    {
        public required string Name { get; init; }

        public required float Duration { get; init; }

        /// <summary>Sampling rate used when the source curves were resampled.</summary>
        public required float SampleRate { get; init; }

        public required int BoneCount { get; init; }

        public required BoneLocal[] Frames { get; init; }

        public bool Loop { get; init; } = true;

        public int FrameCount => BoneCount <= 0 ? 0 : Frames.Length / BoneCount;

        public BoneLocal Get(int frame, int bone) => Frames[frame * BoneCount + bone];
    }

    /// <summary>
    /// One drawable piece of a skeletal model: a submesh in the model's vertex
    /// space, four skin weights per vertex, and the material authored for it.
    /// </summary>
    public sealed class SkeletalMeshPart
    {
        public required string Name { get; init; }

        /// <summary>Index in <see cref="ModelDocument.Parts"/> for the same
        /// geometry, when the part came through the shared model loader.</summary>
        public int ModelPartIndex { get; init; } = -1;

        /// <summary>Flat positions [x, y, z, ...].</summary>
        public required double[] Points { get; init; }

        public double[]? Uvs { get; init; }

        public double[]? Normals { get; init; }

        /// <summary>Flat tangents [x, y, z, w, ...].</summary>
        public double[]? Tangents { get; init; }

        public required uint[] Indices { get; init; }

        /// <summary>Four normalized weights per vertex.</summary>
        public required float[] BoneWeights { get; init; }

        /// <summary>Four bone indices per vertex, in the skeleton's bone order.</summary>
        public required int[] BoneIndices { get; init; }

        public required ModelMaterial Material { get; init; }
    }

    /// <summary>
    /// Imported, backend-neutral skeletal asset. Bones are identified by name in
    /// authoring and by index at runtime; vertex bone indices and inverse binds
    /// use the same order.
    /// </summary>
    public sealed class SkeletonAsset
    {
        public required IReadOnlyList<string> BoneNames { get; init; }

        /// <summary>Parent bone index per bone, or -1 for a root.</summary>
        public required IReadOnlyList<int> BoneParents { get; init; }

        /// <summary>Reference (bind) parent-space transform per bone.</summary>
        public required IReadOnlyList<Matrix4x4> ReferenceLocals { get; init; }

        /// <summary>Inverse bind pose per bone, in skeleton space.</summary>
        public required IReadOnlyList<Matrix4x4> InverseBindPoses { get; init; }

        public required IReadOnlyList<SkeletalClipData> Clips { get; init; }

        public required IReadOnlyList<SkeletalMeshPart> Parts { get; init; }

        /// <summary>Bounds of the reference pose after skinning.</summary>
        public required Vector3 BoundsMin { get; init; }

        public required Vector3 BoundsMax { get; init; }

        /// <summary>Non-fatal import messages.</summary>
        public required IReadOnlyList<string> Warnings { get; init; }

        public string? SourcePath { get; init; }

        public int BoneCount => BoneNames.Count;

        public float Height => MathF.Max(0f, BoundsMax.Y - BoundsMin.Y);

        /// <summary>Offset that puts the model's lowest point on y = 0.</summary>
        public float GroundOffset => -BoundsMin.Y;

        /// <summary>Bone index for a name, or -1.</summary>
        public int IndexOfBone(string? name)
        {
            if (string.IsNullOrWhiteSpace(name))
                return -1;

            for (int i = 0; i < BoneNames.Count; i++)
            {
                if (string.Equals(BoneNames[i], name, StringComparison.OrdinalIgnoreCase))
                    return i;
            }
            return -1;
        }

        public SkeletalClipData? FindClip(string? name)
        {
            if (string.IsNullOrWhiteSpace(name))
                return null;

            foreach (SkeletalClipData clip in Clips)
            {
                if (string.Equals(clip.Name, name, StringComparison.OrdinalIgnoreCase))
                    return clip;
            }
            return null;
        }
    }
}

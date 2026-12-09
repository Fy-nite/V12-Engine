using Assimp;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using NMatrix4x4 = System.Numerics.Matrix4x4;
using NQuaternion = System.Numerics.Quaternion;
using NVector3 = System.Numerics.Vector3;

namespace V12.Components.Renderables
{
    /// <summary>
    /// Attaches the skeletal data Assimp already imported: bone parent table,
    /// inverse binds, per-vertex weights and node-channel animations. The parts
    /// themselves come from <see cref="ModelDocument.Parts"/>, so the static and
    /// skinned paths share one geometry read.
    /// </summary>
    internal static class SkeletalModelImport
    {
        public static SkeletonAsset? Build(Scene scene, ModelDocument document, string sourcePath)
        {
            var skinnedMeshes = new HashSet<int>();
            for (int i = 0; i < scene.Meshes.Count; i++)
            {
                if (scene.Meshes[i].HasBones && scene.Meshes[i].BoneCount > 0)
                    skinnedMeshes.Add(i);
            }

            if (skinnedMeshes.Count == 0)
                return null;

            var warnings = new List<string>();
            var table = BuildBoneTable(scene, skinnedMeshes, warnings);

            var parts = new List<SkeletalMeshPart>();
            foreach (var part in document.Parts)
            {
                if (part.MeshIndex < 0 || !skinnedMeshes.Contains(part.MeshIndex))
                    continue;

                part.IsSkinned = true;
                var skinned = BuildPart(scene.Meshes[part.MeshIndex], part, document, table, warnings);
                if (skinned is not null)
                    parts.Add(skinned);
            }

            if (parts.Count == 0)
                return null;

            if (table.Names.Count > 255)
            {
                warnings.Add(
                    $"Skeleton has {table.Names.Count} bones; the skin index format is 8-bit, " +
                    "so bone indices above 255 cannot be represented.");
            }

            var clips = BuildClips(scene, table, warnings);
            ComputeBounds(parts, table, out var boundsMin, out var boundsMax);

            return new SkeletonAsset
            {
                BoneNames = table.Names,
                BoneParents = table.Parents,
                ReferenceLocals = table.ReferenceLocals,
                InverseBindPoses = table.InverseBinds,
                Clips = clips,
                Parts = parts,
                BoundsMin = boundsMin,
                BoundsMax = boundsMax,
                Warnings = warnings,
                SourcePath = sourcePath,
            };
        }

        // ── Bone table ──────────────────────────────────────────────────────

        private sealed class BoneTable
        {
            public required List<string> Names { get; init; }
            public required int[] Parents { get; init; }
            public required NMatrix4x4[] ReferenceLocals { get; init; }
            public required NMatrix4x4[] InverseBinds { get; init; }
            public required NMatrix4x4[] Ancestors { get; init; }
            public required BoneLocal[] Defaults { get; init; }
            public required Dictionary<string, int> ByName { get; init; }
        }

        private static BoneTable BuildBoneTable(
            Scene scene,
            HashSet<int> skinnedMeshes,
            List<string> warnings)
        {
            var parentOf = new Dictionary<Node, Node>();
            var nodeByName = new Dictionary<string, Node>(StringComparer.OrdinalIgnoreCase);

            void Walk(Node node)
            {
                if (!string.IsNullOrWhiteSpace(node.Name))
                    nodeByName.TryAdd(node.Name, node);

                foreach (var child in node.Children)
                {
                    parentOf[child] = node;
                    Walk(child);
                }
            }

            if (scene.RootNode is not null)
                Walk(scene.RootNode);

            // First appearance order across the skinned meshes keeps the table
            // deterministic and matches the authoring order in most exporters.
            var names = new List<string>();
            var byName = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var offsetByBone = new Dictionary<string, NMatrix4x4>(StringComparer.OrdinalIgnoreCase);

            foreach (int meshIndex in skinnedMeshes.OrderBy(i => i))
            {
                foreach (var bone in scene.Meshes[meshIndex].Bones)
                {
                    string raw = string.IsNullOrWhiteSpace(bone.Name) ? $"bone_{names.Count}" : bone.Name;
                    if (!byName.ContainsKey(raw))
                    {
                        string unique = raw;
                        int suffix = 1;
                        while (!used.Add(unique))
                            unique = $"{raw}_{suffix++}";

                        byName[raw] = names.Count;
                        names.Add(unique);
                        offsetByBone[unique] = bone.OffsetMatrix;
                    }
                }
            }

            int count = names.Count;
            var parents = new int[count];
            var referenceLocals = new NMatrix4x4[count];
            var inverseBinds = new NMatrix4x4[count];
            var ancestors = new NMatrix4x4[count];
            var defaults = new BoneLocal[count];

            // A name-to-index map that accepts both the raw bone name and the
            // unique table name.
            var lookup = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < count; i++)
            {
                lookup.TryAdd(names[i], i);
                lookup.TryAdd(StripSuffix(names[i]), i);
            }

            for (int bone = 0; bone < count; bone++)
            {
                string name = names[bone];
                if (!nodeByName.TryGetValue(name, out var node) &&
                    !nodeByName.TryGetValue(StripSuffix(name), out node))
                {
                    warnings.Add($"Bone '{name}' has no matching node; using an identity bind.");
                    parents[bone] = -1;
                    referenceLocals[bone] = NMatrix4x4.Identity;
                    inverseBinds[bone] = offsetByBone.TryGetValue(name, out var orphanOffset)
                        ? NMatrix4x4.Transpose(orphanOffset)
                        : NMatrix4x4.Identity;
                    ancestors[bone] = NMatrix4x4.Identity;
                    defaults[bone] = BoneLocal.Identity;
                    continue;
                }

                var chain = Local(node);
                var ancestorChain = NMatrix4x4.Identity;
                var ancestor = parentOf.TryGetValue(node, out var parent) ? parent : null;
                int parentBone = -1;

                while (ancestor is not null)
                {
                    // The imported root element carries the scene root's
                    // transform, so folding it into the bones as well would
                    // apply it twice.
                    if (ReferenceEquals(ancestor, scene.RootNode))
                        break;

                    if (ByName(ancestor.Name, lookup, out int found))
                    {
                        parentBone = found;
                        break;
                    }

                    var local = Local(ancestor);
                    chain *= local;
                    ancestorChain *= local;
                    ancestor = parentOf.TryGetValue(ancestor, out var next) ? next : null;
                }

                parents[bone] = parentBone;
                referenceLocals[bone] = chain;
                inverseBinds[bone] = offsetByBone.TryGetValue(name, out var offset)
                    ? NMatrix4x4.Transpose(offset)
                    : NMatrix4x4.Identity;
                ancestors[bone] = ancestorChain;
                defaults[bone] = BoneLocal.FromMatrix(Local(node));
            }

            return new BoneTable
            {
                Names = names,
                Parents = parents,
                ReferenceLocals = referenceLocals,
                InverseBinds = inverseBinds,
                Ancestors = ancestors,
                Defaults = defaults,
                ByName = lookup,
            };

            static bool ByName(string? nodeName, Dictionary<string, int> lookup, out int index)
            {
                if (!string.IsNullOrWhiteSpace(nodeName) && lookup.TryGetValue(nodeName, out index))
                    return true;

                index = -1;
                return false;
            }
        }

        private static NMatrix4x4 Local(Node node) => NMatrix4x4.Transpose(node.Transform);

        private static string StripSuffix(string name)
        {
            int at = name.LastIndexOf('_');
            if (at <= 0 || at == name.Length - 1)
                return name;
            return int.TryParse(name[(at + 1)..], out _) ? name[..at] : name;
        }

        // ── Parts ───────────────────────────────────────────────────────────

        private static SkeletalMeshPart? BuildPart(
            Mesh mesh,
            ModelMeshPart source,
            ModelDocument document,
            BoneTable table,
            List<string> warnings)
        {
            int vertexCount = mesh.VertexCount;
            if (vertexCount == 0 || !mesh.HasBones)
                return null;

            var weights = new float[vertexCount * 4];
            var indices = new int[vertexCount * 4];

            // Assimp names bones per mesh. Map each mesh bone to the shared
            // table, then fill the four slots with LimitBoneWeights applied.
            foreach (var bone in mesh.Bones)
            {
                if (!table.ByName.TryGetValue(bone.Name, out int boneIndex) &&
                    !table.ByName.TryGetValue(StripSuffix(bone.Name), out boneIndex))
                {
                    warnings.Add($"Mesh '{mesh.Name}' references unknown bone '{bone.Name}'.");
                    continue;
                }

                foreach (var weight in bone.VertexWeights)
                {
                    int vertex = weight.VertexID;
                    if (vertex < 0 || vertex >= vertexCount || weight.Weight <= 0f)
                        continue;

                    int offset = vertex * 4;
                    int slot = -1;
                    for (int i = 0; i < 4; i++)
                    {
                        if (weights[offset + i] <= 0f)
                        {
                            slot = i;
                            break;
                        }
                    }

                    if (slot < 0)
                    {
                        warnings.Add(
                            $"Mesh '{mesh.Name}' has more than four influences on vertex {vertex}; extras dropped.");
                        continue;
                    }

                    weights[offset + slot] = weight.Weight;
                    indices[offset + slot] = boneIndex;
                }
            }

            for (int vertex = 0; vertex < vertexCount; vertex++)
            {
                int offset = vertex * 4;
                float sum = weights[offset] + weights[offset + 1] + weights[offset + 2] + weights[offset + 3];
                if (sum <= 1e-6f)
                {
                    weights[offset] = 1f;
                    continue;
                }

                weights[offset] /= sum;
                weights[offset + 1] /= sum;
                weights[offset + 2] /= sum;
                weights[offset + 3] /= sum;
            }

            return new SkeletalMeshPart
            {
                Name = string.IsNullOrWhiteSpace(source.Name) ? (string.IsNullOrWhiteSpace(mesh.Name) ? "Mesh" : mesh.Name) : source.Name,
                ModelPartIndex = source.PartIndex,
                Points = source.Points,
                Uvs = source.Uvs,
                Normals = source.Normals,
                Tangents = source.Tangents,
                Indices = source.Indices,
                BoneWeights = weights,
                BoneIndices = indices,
                Material = source.MaterialIndex >= 0 && source.MaterialIndex < document.Materials.Count
                    ? document.Materials[source.MaterialIndex]
                    : new ModelMaterial(),
            };
        }

        // ── Clips ───────────────────────────────────────────────────────────

        private static List<SkeletalClipData> BuildClips(
            Scene scene,
            BoneTable table,
            List<string> warnings)
        {
            var clips = new List<SkeletalClipData>();
            var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            for (int a = 0; a < scene.AnimationCount; a++)
            {
                var animation = scene.Animations[a];
                float duration = animation.DurationInTicks > 0
                    ? (float)(animation.DurationInTicks / Math.Max(animation.TicksPerSecond, 1.0))
                    : 0f;

                if (duration <= 0f)
                    continue;

                var channels = new Dictionary<int, NodeAnimationChannel>();
                foreach (var channel in animation.NodeAnimationChannels)
                {
                    if (string.IsNullOrWhiteSpace(channel.NodeName))
                        continue;
                    if (table.ByName.TryGetValue(channel.NodeName, out int bone) ||
                        table.ByName.TryGetValue(StripSuffix(channel.NodeName), out bone))
                    {
                        channels[bone] = channel;
                    }
                }

                if (channels.Count == 0)
                    continue;

                float sampleRate = 30f;
                int frameCount = Math.Max(2, (int)MathF.Ceiling(duration * sampleRate) + 1);
                var frames = new BoneLocal[frameCount * table.Names.Count];
                double ticksPerSecond = Math.Max(animation.TicksPerSecond, 1.0);

                for (int frame = 0; frame < frameCount; frame++)
                {
                    float time = Math.Min(frame / sampleRate, duration);
                    double ticks = time * ticksPerSecond;

                    for (int bone = 0; bone < table.Names.Count; bone++)
                    {
                        var local = table.Defaults[bone];

                        if (channels.TryGetValue(bone, out var channel))
                        {
                            if (channel.HasPositionKeys)
                                local = local with { Position = SampleVector(channel.PositionKeys, ticks, local.Position) };
                            if (channel.HasRotationKeys)
                                local = local with { Rotation = SampleQuaternion(channel.RotationKeys, ticks, local.Rotation) };
                            if (channel.HasScalingKeys)
                                local = local with { Scale = SampleVector(channel.ScalingKeys, ticks, local.Scale) };
                        }

                        var nodeMatrix = local.ToMatrix();
                        var world = nodeMatrix * table.Ancestors[bone];
                        frames[frame * table.Names.Count + bone] = BoneLocal.FromMatrix(world);
                    }
                }

                string rawName = string.IsNullOrWhiteSpace(animation.Name) ? $"clip_{a}" : animation.Name;
                string name = rawName;
                int suffix = 1;
                while (!usedNames.Add(name))
                    name = $"{rawName}_{suffix++}";

                if (frameCount > 4096)
                {
                    warnings.Add(
                        $"Clip '{name}' sampled to {frameCount} frames at {sampleRate} Hz; " +
                        "consider a lower sample rate.");
                }

                clips.Add(new SkeletalClipData
                {
                    Name = name,
                    Duration = duration,
                    SampleRate = sampleRate,
                    BoneCount = table.Names.Count,
                    Frames = frames,
                    Loop = true,
                });
            }

            return clips;

            static NVector3 SampleVector(List<VectorKey> keys, double time, NVector3 fallback)
            {
                if (keys.Count == 0)
                    return fallback;
                if (time <= keys[0].Time)
                    return keys[0].Value;
                if (time >= keys[^1].Time)
                    return keys[^1].Value;

                for (int i = 0; i + 1 < keys.Count; i++)
                {
                    if (time > keys[i + 1].Time)
                        continue;

                    double span = keys[i + 1].Time - keys[i].Time;
                    float t = span <= 1e-9 ? 0f : (float)((time - keys[i].Time) / span);
                    return NVector3.Lerp(keys[i].Value, keys[i + 1].Value, t);
                }

                return keys[^1].Value;
            }

            static NQuaternion SampleQuaternion(List<QuaternionKey> keys, double time, NQuaternion fallback)
            {
                if (keys.Count == 0)
                    return fallback;
                if (time <= keys[0].Time)
                    return SafeNormalize(keys[0].Value, fallback);
                if (time >= keys[^1].Time)
                    return SafeNormalize(keys[^1].Value, fallback);

                for (int i = 0; i + 1 < keys.Count; i++)
                {
                    if (time > keys[i + 1].Time)
                        continue;

                    double span = keys[i + 1].Time - keys[i].Time;
                    float t = span <= 1e-9 ? 0f : (float)((time - keys[i].Time) / span);
                    var a = SafeNormalize(keys[i].Value, fallback);
                    var b = SafeNormalize(keys[i + 1].Value, fallback);
                    return NQuaternion.Slerp(a, b, t);
                }

                return SafeNormalize(keys[^1].Value, fallback);
            }

            static NQuaternion SafeNormalize(NQuaternion value, NQuaternion fallback) =>
                value.LengthSquared() > 1e-8f ? NQuaternion.Normalize(value) : fallback;
        }

        // ── Bounds ──────────────────────────────────────────────────────────

        private static void ComputeBounds(
            IReadOnlyList<SkeletalMeshPart> parts,
            BoneTable table,
            out NVector3 min,
            out NVector3 max)
        {
            var model = new NMatrix4x4[table.Names.Count];
            var skin = new NMatrix4x4[table.Names.Count];
            for (int bone = 0; bone < table.Names.Count; bone++)
            {
                int parent = table.Parents[bone];
                model[bone] = parent >= 0
                    ? table.ReferenceLocals[bone] * model[parent]
                    : table.ReferenceLocals[bone];
                skin[bone] = model[bone] * table.InverseBinds[bone];
            }

            min = new NVector3(float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity);
            max = new NVector3(float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity);

            foreach (var part in parts)
            {
                int vertexCount = part.Points.Length / 3;
                for (int vertex = 0; vertex < vertexCount; vertex++)
                {
                    var point = new NVector3(
                        (float)part.Points[vertex * 3],
                        (float)part.Points[vertex * 3 + 1],
                        (float)part.Points[vertex * 3 + 2]);

                    var skinned = NVector3.Zero;
                    float total = 0f;
                    for (int influence = 0; influence < 4; influence++)
                    {
                        float weight = part.BoneWeights[vertex * 4 + influence];
                        if (weight <= 0f)
                            continue;

                        int bone = part.BoneIndices[vertex * 4 + influence];
                        if (bone < 0 || bone >= table.Names.Count)
                            continue;

                        skinned += NVector3.Transform(point, skin[bone]) * weight;
                        total += weight;
                    }

                    skinned = total > 0f ? skinned / total : point;
                    min = NVector3.Min(min, skinned);
                    max = NVector3.Max(max, skinned);
                }
            }
        }
    }
}

using System;
using System.Collections.Generic;
using V12.Rendering;

namespace V12.Core.Rendering;

/// <summary>
/// Owns every live <see cref="RenderTexture"/> by name and id. The frame
/// producer uploads dirty textures each frame and sweeps GPU resources of
/// unregistered textures; views and materials resolve textures through here.
/// </summary>
public sealed class RenderTextureRegistry
{
    private readonly Dictionary<Guid, RenderTexture> _byId = new();
    private readonly Dictionary<string, RenderTexture> _byName =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly List<RenderTexture> _all = new();
    private readonly List<RenderTexture> _orphans = new();

    public IReadOnlyList<RenderTexture> All => _all;

    public void Register(RenderTexture texture)
    {
        ArgumentNullException.ThrowIfNull(texture);

        if (_byName.TryGetValue(texture.Name, out var replaced)
            && !ReferenceEquals(replaced, texture))
        {
            Unregister(replaced);
        }

        if (_byId.TryGetValue(texture.Id, out var existing)
            && ReferenceEquals(existing, texture))
            return;

        _byId[texture.Id] = texture;
        _byName[texture.Name] = texture;
        _all.Add(texture);
    }

    public void Unregister(RenderTexture texture)
    {
        ArgumentNullException.ThrowIfNull(texture);

        if (!_byId.Remove(texture.Id))
            return;

        if (_byName.TryGetValue(texture.Name, out var named)
            && ReferenceEquals(named, texture))
        {
            _byName.Remove(texture.Name);
        }

        _all.Remove(texture);
        if (texture.HasGpu)
            _orphans.Add(texture);
    }

    public bool TryGet(string name, out RenderTexture texture)
    {
        texture = null!;
        return !string.IsNullOrWhiteSpace(name)
            && _byName.TryGetValue(name.Trim(), out texture!);
    }

    public bool TryGet(Guid id, out RenderTexture texture)
    {
        texture = null!;
        return id != Guid.Empty && _byId.TryGetValue(id, out texture!);
    }

    /// <summary>Upload every dirty texture, then destroy GPU resources of
    /// textures unregistered since the last sweep.</summary>
    public void UploadAllDirty(IRenderer renderer)
    {
        ArgumentNullException.ThrowIfNull(renderer);

        foreach (var texture in _all)
            texture.UploadDirty(renderer);

        SweepOrphans(renderer);
    }

    public void SweepOrphans(IRenderer renderer)
    {
        ArgumentNullException.ThrowIfNull(renderer);
        foreach (var orphan in _orphans)
            orphan.DestroyGpu(renderer);
        _orphans.Clear();
    }

    public void DestroyAllGpu(IRenderer renderer)
    {
        ArgumentNullException.ThrowIfNull(renderer);
        foreach (var texture in _all)
            texture.DestroyGpu(renderer);
        SweepOrphans(renderer);
    }
}

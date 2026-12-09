using System;
using System.Numerics;
using V12.Core.Core.Interfaces;
using V12.Core.Interfaces.Renderer;

namespace V12.Core.Audio;

/// <summary>Snapshot of where the scene is being listened from.</summary>
internal struct AudioListenerState
{
    public Vector3 Position;
    public Vector3 Forward;
    public Vector3 Up;
    public Vector3 Right;
    public bool HasValue;

    public readonly Vector3 GetRight()
    {
        if (Right.LengthSquared() > 0.0001f)
            return Right;

        var right = Vector3.Cross(Forward, Up);
        return right.LengthSquared() > 0.0001f ? Vector3.Normalize(right) : Vector3.UnitX;
    }
}

/// <summary>
/// Distance attenuation and stereo pan, shared by the component-driven
/// <see cref="AudioSystem"/> and by network voice. Keeping one implementation means a
/// voice speaker and an audio source two metres away behave the same way.
/// </summary>
internal static class AudioSpatialMath
{
    /// <summary>
    /// Resolves the active listener: an <see cref="IAudioListener"/> if the scene has
    /// one, otherwise the active camera.
    /// </summary>
    public static AudioListenerState FindListener(GameRoot? gameRoot)
    {
        if (gameRoot is null)
            return default;

        var listenerElement = gameRoot.FindElementWithComponent<IAudioListener>();
        if (listenerElement is not null)
        {
            var listener = listenerElement.GetComponent<IAudioListener>();
            if (listener is not null)
            {
                return new AudioListenerState
                {
                    Position = listener.Position,
                    Forward = listener.Forward,
                    Up = listener.Up,
                    HasValue = true,
                };
            }
        }

        var cameraElement = gameRoot.SelectedWorld?.FindElementWithComponentRecursive<ICameraRenderable>();
        if (cameraElement is null)
        {
            foreach (var world in gameRoot.ActiveWorlds)
            {
                cameraElement = world.FindElementWithComponentRecursive<ICameraRenderable>();
                if (cameraElement is not null)
                    break;
            }
        }

        if (cameraElement is null)
            return default;

        var matrix = cameraElement.WorldTransform;
        var position = new Vector3(matrix.M41, matrix.M42, matrix.M43);
        var forward = -new Vector3(matrix.M31, matrix.M32, matrix.M33);
        var up = new Vector3(matrix.M21, matrix.M22, matrix.M23);

        if (forward.LengthSquared() < 0.0001f)
            forward = -Vector3.UnitZ;
        else
            forward = Vector3.Normalize(forward);

        if (up.LengthSquared() < 0.0001f)
            up = Vector3.UnitY;
        else
            up = Vector3.Normalize(up);

        var right = Vector3.Cross(forward, up);
        if (right.LengthSquared() < 0.0001f)
            right = Vector3.UnitX;
        else
            right = Vector3.Normalize(right);

        return new AudioListenerState
        {
            Position = position,
            Forward = forward,
            Up = up,
            Right = right,
            HasValue = true,
        };
    }

    public static float Attenuate(
        AudioAttenuationModel model,
        float distance,
        float minDistance,
        float maxDistance)
    {
        if (model == AudioAttenuationModel.None)
            return 1f;

        if (distance <= minDistance)
            return 1f;

        if (maxDistance <= minDistance || distance >= maxDistance)
            return 0f;

        return model switch
        {
            AudioAttenuationModel.Linear =>
                1f - ((distance - minDistance) / (maxDistance - minDistance)),
            AudioAttenuationModel.InverseDistance =>
                minDistance / distance,
            AudioAttenuationModel.Exponential =>
                MathF.Pow(minDistance / distance, 2f),
            _ => 1f,
        };
    }

    /// <summary>
    /// Computes gain and pan for a point relative to the listener.
    /// </summary>
    public static void Spatialize(
        in AudioListenerState listener,
        Vector3 position,
        float volume,
        float pan,
        float minDistance,
        float maxDistance,
        AudioAttenuationModel attenuation,
        float spatialBlend,
        out float gain,
        out float outPan)
    {
        gain = volume;
        outPan = pan;

        if (!listener.HasValue || spatialBlend <= 0f)
            return;

        var toSource = position - listener.Position;
        float distance = toSource.Length();
        gain *= Attenuate(attenuation, distance, minDistance, maxDistance);

        if (distance > 0.0001f)
        {
            var direction = toSource / distance;
            float spatialPan = Vector3.Dot(direction, listener.GetRight());
            outPan = Math.Clamp(outPan + spatialPan * spatialBlend, -1f, 1f);
        }
    }
}

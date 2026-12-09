using System;

namespace V12.Core.Diagnostics;

/// <summary>
/// One performance sample. Every field is nullable because the engine, the
/// host and the renderer know different parts; a panel should show what is
/// present instead of inventing zeros.
/// </summary>
public sealed record PerformanceStatsSnapshot(
    double? FrameCpuMs = null,
    double? FrameWallMs = null,
    double? Fps = null,
    double? UpdateMs = null,
    double? FixedUpdateMs = null,
    double? PhysicsMs = null,
    double? RenderCpuMs = null,
    double? GpuMs = null,
    long? AllocatedBytesPerFrame = null,
    int? DrawCalls = null,
    int? Objects = null,
    long? ManagedBytes = null,
    long? VideoMemoryBytes = null,
    string? Renderer = null,
    long? Tick = null);

/// <summary>
/// Optional host/renderer performance source. The probe merges it with the
/// engine's own timings; a headless host can omit it entirely.
/// <para>
/// <see cref="Capture"/> is called from the probe's HTTP thread. Implementations
/// must not touch renderer/main-thread-only APIs there; cache those values on the
/// main thread and return the cache.
/// </para>
/// </summary>
public interface IPerformanceStats
{
    PerformanceStatsSnapshot Capture();
}

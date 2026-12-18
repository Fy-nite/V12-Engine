using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using V12.Audio;
using V12.Components;
using V12.Core.Core.Interfaces;

namespace V12.Core.Audio;

/// <summary>
/// C# DSP overlay on top of the native audio engine. Managed sources render in C#,
/// run their effect chains, sum into managed bus stems, run the bus chains, and then
/// write one native Stream channel per bus. The native buses still own gain, mute,
/// solo and the master, so the existing mixer group controls keep working.
///
/// This is deliberately backend-neutral: it only needs IAudioEngine stream channels
/// and IAudioChannel.Write. No native DSP changes are involved.
/// </summary>
public sealed class ManagedAudioSystem : IGameService, IDisposable
{
    private sealed class SourceCandidate
    {
        public ManagedAudioSourceComponent Source = null!;
        public string Bus = "Sfx";
        public ManagedAudioEffectChainComponent? Chain;
    }

    private sealed class SourceRuntime
    {
        public ManagedAudioSourceComponent Source = null!;
        public string Bus = "Sfx";
        public BusRuntime? BusRuntime;
        public ManagedEffectChainRuntime Chain = null!;
        public float[] Buffer = Array.Empty<float>();
    }

    private sealed class BusRuntime
    {
        public string Name = "";
        public IAudioChannel Channel = null!;
        public ManagedEffectChainRuntime Chain = null!;
        public float[] Buffer = Array.Empty<float>();
    }

    private sealed class GraphSnapshot : IDisposable
    {
        public readonly List<SourceRuntime> Sources = new();
        public readonly List<BusRuntime> Buses = new();
        public int Channels = 2;
        public int Frames = 256;
        public bool HasSources => Sources.Count > 0;

        public void Dispose()
        {
            foreach (var source in Sources)
                source.Chain.Dispose();
            foreach (var bus in Buses)
                bus.Chain.Dispose();
            Sources.Clear();
            Buses.Clear();
        }
    }

    private GameRoot? _root;
    private AudioSystem? _audio;
    private IAudioEngine? _engine;
    private Thread? _pump;
    private CancellationTokenSource? _cancel;
    private readonly ConcurrentQueue<GraphSnapshot> _incoming = new();
    private GraphSnapshot? _current;
    private readonly Dictionary<string, IAudioChannel> _busChannels =
        new(StringComparer.OrdinalIgnoreCase);

    private string _signature = "";
    private int _sampleRate = 48000;
    private int _channels = 2;
    private int _blockFrames = 256;
    private bool _disposed;

    public bool IsRunning => _pump is { IsAlive: true };
    public int SampleRate => _sampleRate;
    public int Channels => _channels;
    public int BlockFrames => _blockFrames;

    public void Initialize(GameRoot g)
    {
        _root = g;
        ResolveServices(g);
    }

    public void Update(float deltaTime)
    {
        if (_root != null)
            Update(_root);
    }

    public void Update(GameRoot gameRoot)
    {
        if (_disposed || gameRoot == null) return;
        _root = gameRoot;

        ResolveServices(gameRoot);
        var engine = _engine;
        if (engine is null || !engine.IsRunning)
        {
            StopPump();
            _signature = "";
            return;
        }

        var info = engine.Info;
        int rate = info.SampleRate > 0 ? info.SampleRate : 48000;
        int channels = info.Channels > 0 ? Math.Clamp(info.Channels, 1, 2) : 2;
        int block = info.LatencyFrames > 0 ? info.LatencyFrames : 256;
        block = Math.Clamp(block, 64, 1024);

        if (rate != _sampleRate || channels != _channels || block != _blockFrames)
        {
            StopPump();
            DisposeBusChannels();
            _sampleRate = rate;
            _channels = channels;
            _blockFrames = block;
            _signature = "";
        }

        var sources = new List<SourceCandidate>();
        var busChains = new Dictionary<string, ManagedAudioEffectChainComponent>(
            StringComparer.OrdinalIgnoreCase);

        foreach (var world in gameRoot.ActiveWorlds)
        {
            foreach (var root in world.Root)
                Visit(root, sources, busChains);
        }

        bool hasSources = sources.Count > 0;
        string signature = BuildSignature(sources, busChains);

        if (!hasSources)
        {
            _signature = signature;
            StopPump();
            return;
        }

        if (!string.Equals(signature, _signature, StringComparison.Ordinal))
        {
            _signature = signature;
            var snapshot = BuildSnapshot(sources, busChains);
            _incoming.Enqueue(snapshot);
        }

        if (_pump == null)
            StartPump();
    }

    private void ResolveServices(GameRoot gameRoot)
    {
        _engine ??= gameRoot.Registry.Get<IAudioEngine>("IAudioEngine")
                    ?? gameRoot.Registry.Get<IAudioEngine>();
        _audio ??= gameRoot.Registry.Get<AudioSystem>("AudioSystem");
    }

    private static void Visit(
        IWorldElement element,
        List<SourceCandidate> sources,
        Dictionary<string, ManagedAudioEffectChainComponent> busChains)
    {
        if (element == null) return;
        if (V12.Components.LocalOnlyComponent.IsExcludedFromSync(element))
            return;

        foreach (var component in element.Components)
        {
            if (component is ManagedAudioSourceComponent source)
            {
                sources.Add(new SourceCandidate
                {
                    Source = source,
                    Bus = string.IsNullOrWhiteSpace(source.Bus) ? "Sfx" : source.Bus.Trim(),
                    Chain = ManagedAudioEffectChainComponent.FindForSource(element),
                });
            }
            else if (component is ManagedAudioEffectChainComponent chain
                     && chain.Target == ManagedAudioChainTarget.Bus
                     && !string.IsNullOrWhiteSpace(chain.BusName))
            {
                busChains.TryAdd(chain.BusName.Trim(), chain);
            }
        }

        foreach (var child in element.Children)
            Visit(child, sources, busChains);
    }

    private string BuildSignature(
        List<SourceCandidate> sources,
        Dictionary<string, ManagedAudioEffectChainComponent> busChains)
    {
        var sb = new StringBuilder(256);
        sb.Append(_sampleRate).Append('|').Append(_channels).Append('|').Append(_blockFrames).Append('|');

        foreach (var source in sources)
        {
            sb.Append("S:").Append(source.Source.Id).Append(':').Append(source.Bus).Append('|');
            AppendChainSignature(sb, source.Chain);
        }

        foreach (var pair in busChains.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
        {
            sb.Append("B:").Append(pair.Key).Append('|');
            AppendChainSignature(sb, pair.Value);
        }

        return sb.ToString();
    }

    private static void AppendChainSignature(StringBuilder sb, ManagedAudioEffectChainComponent? chain)
    {
        if (chain == null || !chain.Enabled)
        {
            sb.Append("none|");
            return;
        }

        foreach (var effect in ManagedAudioEffectChainComponent.EnumerateEffects(chain.Owner!))
        {
            sb.Append(effect.EffectId).Append(':')
              .Append(effect.Enabled ? '1' : '0').Append(':')
              .Append(effect.Mix.ToString("R", System.Globalization.CultureInfo.InvariantCulture))
              .Append(':').Append(effect.ParameterCount).Append('{');

            int count = effect.ParameterCount;
            for (int i = 0; i < count; i++)
            {
                sb.Append(effect.ParameterName(i)).Append('=')
                  .Append(effect.ParameterValue(i).ToString("R", System.Globalization.CultureInfo.InvariantCulture))
                  .Append(';');
            }

            sb.Append("}|");
        }
    }

    private GraphSnapshot BuildSnapshot(
        List<SourceCandidate> sources,
        Dictionary<string, ManagedAudioEffectChainComponent> busChains)
    {
        var snapshot = new GraphSnapshot
        {
            Channels = _channels,
            Frames = _blockFrames,
        };

        // Ensure AudioSystem has created its built-in buses before we ask for them.
        try { _audio?.EnsureBuses(); } catch { }

        var buses = new Dictionary<string, BusRuntime>(StringComparer.OrdinalIgnoreCase);
        var busNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var source in sources)
            busNames.Add(source.Bus);

        foreach (var name in busNames)
        {
            IAudioChannel channel;
            try
            {
                channel = GetOrCreateBusChannel(name);
            }
            catch (Exception ex)
            {
                GameRoot.Log?.Warning(ex, "[ManagedAudio] Could not create bus stream '{Bus}'", name);
                continue;
            }

            var chain = BuildChain(busChains.TryGetValue(name, out var busChain) ? busChain : null);
            var bus = new BusRuntime
            {
                Name = name,
                Channel = channel,
                Chain = chain,
                Buffer = new float[_blockFrames * _channels],
            };
            buses[name] = bus;
            snapshot.Buses.Add(bus);
        }

        foreach (var candidate in sources)
        {
            var source = candidate.Source;
            if (!buses.TryGetValue(candidate.Bus, out var bus))
                continue;

            try
            {
                source.Configure(_sampleRate, _channels);
            }
            catch (Exception ex)
            {
                GameRoot.Log?.Warning(ex, "[ManagedAudio] Source '{Name}' failed to configure", source.Name);
                continue;
            }

            var chain = BuildChain(candidate.Chain);
            var runtime = new SourceRuntime
            {
                Source = source,
                Bus = candidate.Bus,
                BusRuntime = bus,
                Chain = chain,
                Buffer = new float[_blockFrames * _channels],
            };
            snapshot.Sources.Add(runtime);
        }

        return snapshot;
    }

    private ManagedEffectChainRuntime BuildChain(ManagedAudioEffectChainComponent? chain)
    {
        var runtime = new ManagedEffectChainRuntime();
        runtime.Configure(_sampleRate, _channels, _blockFrames);

        if (chain == null || !chain.Enabled)
            return runtime;

        foreach (var definition in ManagedAudioEffectChainComponent.EnumerateEffects(chain.Owner!))
        {
            if (!ManagedAudioEffectRegistry.TryCreate(definition.EffectId, out var effect))
            {
                GameRoot.Log?.Warning(
                    "[ManagedAudio] Unknown managed effect id '{EffectId}' on '{Element}'",
                    definition.EffectId, definition.Owner?.Name ?? "element");
                continue;
            }

            if (effect is IManagedAudioEffectControl control)
            {
                int count = definition.ParameterCount;
                for (int i = 0; i < count; i++)
                {
                    try { control.SetParameter(definition.ParameterName(i), definition.ParameterValue(i)); }
                    catch { }
                }
            }

            try
            {
                runtime.Add(new ManagedEffectSlot(effect, definition.Enabled, definition.Mix));
            }
            catch (Exception ex)
            {
                try { effect.Dispose(); } catch { }
                GameRoot.Log?.Warning(ex, "[ManagedAudio] Effect '{EffectId}' failed to initialize", definition.EffectId);
            }
        }

        return runtime;
    }

    private IAudioChannel GetOrCreateBusChannel(string busName)
    {
        if (_busChannels.TryGetValue(busName, out var existing))
            return existing;

        var engine = _engine ?? throw new InvalidOperationException("The audio engine is not available.");
        IAudioBus? bus = null;
        try { bus = _audio?.GetBus(busName); } catch { }

        var channel = engine.CreateChannel(new AudioChannelDesc
        {
            Name = "Managed " + busName,
            Kind = AudioChannelKind.Stream,
            Bus = bus?.Handle ?? default,
            OutputChannels = _channels,
            Gain = 1f,
            Pan = 0f,
        });

        channel.Play();
        _busChannels[busName] = channel;
        return channel;
    }

    private void StartPump()
    {
        if (_pump != null || _disposed) return;

        _cancel = new CancellationTokenSource();
        var token = _cancel.Token;
        _pump = new Thread(() => PumpLoop(token))
        {
            IsBackground = true,
            Name = "V12 Managed Audio",
            Priority = ThreadPriority.AboveNormal,
        };
        _pump.Start();
    }

    private void StopPump()
    {
        _cancel?.Cancel();
        var pump = _pump;
        _pump = null;
        if (pump != null && pump != Thread.CurrentThread)
            pump.Join(250);

        _cancel?.Dispose();
        _cancel = null;

        while (_incoming.TryDequeue(out var pending))
        {
            ResetPeaks(pending);
            pending.Dispose();
        }

        var current = Interlocked.Exchange(ref _current, null);
        if (current != null)
        {
            ResetPeaks(current);
            current.Dispose();
        }
    }

    private static void ResetPeaks(GraphSnapshot snapshot)
    {
        foreach (var source in snapshot.Sources)
        {
            source.Source.PeakLeft = 0f;
            source.Source.PeakRight = 0f;
        }
    }

    private void PumpLoop(CancellationToken token)
    {
        long ticksPerBlock = Math.Max(1, (long)(Stopwatch.Frequency * (double)_blockFrames / _sampleRate));
        long next = Stopwatch.GetTimestamp();

        while (!token.IsCancellationRequested)
        {
            while (_incoming.TryDequeue(out var incoming))
            {
                var old = Interlocked.Exchange(ref _current, incoming);
                old?.Dispose();
            }

            var snapshot = Volatile.Read(ref _current);
            if (snapshot == null)
            {
                Thread.Sleep(2);
                continue;
            }

            try
            {
                Render(snapshot);
            }
            catch (Exception ex)
            {
                // A broken user source/effect must not kill the audio thread.
                GameRoot.Log?.Debug(ex, "[ManagedAudio] Render failed");
                foreach (var bus in snapshot.Buses)
                {
                    try { Array.Clear(bus.Buffer); } catch { }
                }
            }

            next += ticksPerBlock;
            long now = Stopwatch.GetTimestamp();
            if (now < next)
            {
                double ms = (next - now) * 1000.0 / Stopwatch.Frequency;
                if (ms >= 1.0)
                    Thread.Sleep((int)ms);
                else
                    Thread.Yield();
            }
            else if (now - next > Stopwatch.Frequency / 2)
            {
                // A debugger pause or load spike must not be repaid as a burst.
                next = now;
            }
        }
    }

    private static void Render(GraphSnapshot snapshot)
    {
        int frames = snapshot.Frames;
        int channels = snapshot.Channels;

        foreach (var bus in snapshot.Buses)
            Array.Clear(bus.Buffer);

        foreach (var source in snapshot.Sources)
        {
            var bus = source.BusRuntime;
            if (bus == null) continue;

            var buffer = source.Buffer;
            Array.Clear(buffer);

            try
            {
                source.Source.Render(buffer, frames);
                source.Chain.Process(buffer, frames);
            }
            catch
            {
                continue;
            }

            float gain = Math.Clamp(source.Source.Gain, 0f, 2f);
            float pan = Math.Clamp(source.Source.Pan, -1f, 1f);
            float angle = (pan + 1f) * (MathF.PI * 0.25f);
            float leftGain = MathF.Cos(angle) * gain;
            float rightGain = MathF.Sin(angle) * gain;

            float peakL = 0f;
            float peakR = 0f;
            var outBuffer = bus.Buffer;

            if (channels == 1)
            {
                for (int i = 0; i < frames; i++)
                {
                    float sample = buffer[i] * gain;
                    outBuffer[i] += sample;
                    float abs = MathF.Abs(sample);
                    if (abs > peakL) peakL = abs;
                }
            }
            else
            {
                for (int frame = 0; frame < frames; frame++)
                {
                    int at = frame * 2;
                    float l = buffer[at] * leftGain;
                    float r = buffer[at + 1] * rightGain;
                    outBuffer[at] += l;
                    outBuffer[at + 1] += r;
                    float absL = MathF.Abs(l);
                    float absR = MathF.Abs(r);
                    if (absL > peakL) peakL = absL;
                    if (absR > peakR) peakR = absR;
                }
            }

            source.Source.PeakLeft = peakL;
            source.Source.PeakRight = channels == 1 ? peakL : peakR;
        }

        foreach (var bus in snapshot.Buses)
        {
            try
            {
                bus.Chain.Process(bus.Buffer, frames);

                // Write is sample-count based. Retry the remainder if the native
                // ring is momentarily full so effect state and audible audio stay
                // aligned instead of dropping a tail of the block.
                int offset = 0;
                while (offset < bus.Buffer.Length)
                {
                    int written = bus.Channel.Write(bus.Buffer.AsSpan(offset));
                    if (written <= 0)
                    {
                        Thread.Sleep(1);
                        continue;
                    }
                    offset += written;
                }
            }
            catch
            {
                // Skip a bus that failed; other buses keep playing.
            }
        }
    }

    private void DisposeBusChannels()
    {
        foreach (var channel in _busChannels.Values)
        {
            try { channel.Stop(); } catch { }
            try { _engine?.DestroyChannel(channel); } catch { }
        }
        _busChannels.Clear();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopPump();
        DisposeBusChannels();
    }
}

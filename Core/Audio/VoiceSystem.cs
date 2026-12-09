using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using V12.Audio;
using V12.Components;
using V12.Core.Core.Interfaces;
using V12.Voice;

namespace V12.Core.Audio;

/// <summary>
/// Networked voice for the focused world session.
/// <para>
/// Transmit: the first <see cref="VoiceMicrophoneComponent"/> in the active worlds
/// drives one capture stream. A dedicated thread reads captured samples, mixes them
/// to mono, gates and encodes them with Opus, and hands one packet per frame to the
/// <see cref="NetworkWorldLink"/>. This is deliberately off the fixed-step game
/// tick: a 20 ms cadence has no business fighting a 60 Hz simulation.
/// </para>
/// <para>
/// Receive: packets arrive on the LiteNetLib poll thread, are buffered per speaker,
/// and a second thread decodes exactly one frame per interval into that speaker's
/// <see cref="AudioChannelKind.Stream"/> channel. The game tick only does the cheap
/// part: create/destroy channels and write gain/pan from
/// <see cref="VoiceSpeakerComponent"/>.
/// </para>
/// <para>
/// Star relay only. A client sends to the host; the host relays to the other clients.
/// There is no peer-to-peer path and no encryption yet (trusted session), and no echo
/// cancellation: a headset is the supported configuration.
/// </para>
/// </summary>
public sealed class VoiceSystem : IGameService, IDisposable
{
    private sealed class SpeakerBinding
    {
        public uint PlayerId;
        public VoiceReceiver Receiver = null!;
        public IAudioChannel? Channel;
        public float Gain = 1f;
        public float Pan;
        public bool Muted;
    }

    private readonly VoiceSettings _settings = new();
    private readonly ConcurrentDictionary<uint, VoiceReceiver> _receivers = new();
    private readonly ConcurrentQueue<uint> _pendingSpeakers = new();
    private readonly object _receiverLock = new();

    // Game-thread owned.
    private readonly Dictionary<uint, SpeakerBinding> _bindings = new();

    // Published for the playback thread.
    private SpeakerBinding[] _bindingSnapshot = Array.Empty<SpeakerBinding>();

    private GameRoot? _root;
    private IAudioEngine? _engine;
    private IAudioCaptureProvider? _captureProvider;
    private AudioSystem? _audioSystem;
    private NetworkWorldLink? _link;
    private VoiceSender? _sender;
    private IAudioCapture? _capture;
    private IAudioBus? _voiceBus;
    private IAudioChannel? _monitorChannel;

    private Thread? _captureThread;
    private Thread? _playbackThread;
    private CancellationTokenSource? _cts;

    private long _localPlayerId;
    private long _frame;
    private bool _voiceSupported;
    private bool _captureWarned;
    private bool _bindingsDirty;
    private bool _disposed;
    private volatile bool _wantTransmit;
    private volatile float _inputGain = 1f;
    private volatile float _gateThresholdDb = -50f;

    /// <summary>Master switch for receiving and transmitting voice.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Local mute. Independent of the component, so a UI toggle needs no scene edit.</summary>
    public bool MicrophoneMuted { get; set; }

    /// <summary>
    /// Plays the local microphone back into the Voice bus. Off by default; useful
    /// for checking a microphone, but it will feed back on open speakers. Set with
    /// <c>--voice-monitor</c>.
    /// </summary>
    public bool MonitorMicrophone { get; set; }

    /// <summary>Level of the most recent captured frame in dBFS, for a talking indicator.</summary>
    public float LastInputLevelDb => _sender?.LastLevelDb ?? float.NegativeInfinity;

    /// <summary>Number of speakers currently being decoded.</summary>
    public int SpeakerCount => _bindings.Count;

    /// <summary>True while a capture stream is open.</summary>
    public bool IsCapturing => _capture is not null;

    /// <summary>The settings in force. Read-only use; change before the first session.</summary>
    public VoiceSettings Settings => _settings;

    public void Initialize(GameRoot g)
    {
        _root = g;
        _engine = g.Registry.Get<IAudioEngine>("IAudioEngine") ?? g.Registry.Get<IAudioEngine>();
        _audioSystem = g.Registry.Get<AudioSystem>("AudioSystem");
        _captureProvider = _engine as IAudioCaptureProvider;
        MonitorMicrophone = g.LaunchArguments.GetBool("voice-monitor");

        if (_engine is null)
        {
            GameRoot.Log?.Warning("[Voice] No audio engine registered; voice is disabled.");
            return;
        }

        // Opus only synthesises its own rates. Feeding a 44.1 kHz mixer with 48 kHz
        // frames would play back sharp, so refuse rather than sound wrong.
        int rate = _engine.Info.SampleRate;
        if (rate is 8000 or 12000 or 16000 or 24000 or 48000)
        {
            _settings.SampleRate = rate;
            _settings.Validate();
            _voiceSupported = true;
        }
        else
        {
            GameRoot.Log?.Warning(
                "[Voice] Audio engine runs at {Rate} Hz; voice needs 8000, 12000, 16000, 24000 or 48000 Hz.",
                rate);
        }
    }

    public void Update(float deltaTime)
    {
        if (_root is not null)
            Update(_root);
    }

    public void Update(GameRoot gameRoot)
    {
        if (_disposed || gameRoot is null)
            return;

        _frame++;
        if (_engine is null || !_voiceSupported)
            return;

        if (!_engine.IsRunning)
        {
            // A stopped device would leave the capture thread spinning on read errors.
            StopCapture();
            return;
        }

        ReconcileLink(gameRoot);
        if (_link is null)
        {
            StopCapture();
            _wantTransmit = false;
            return;
        }

        _localPlayerId = FindSession(gameRoot)?.LocalPlayerId ?? 0L;

        // The host is a player too, and its id lives on the link. Without this the
        // host would transmit as speaker 0 and every client would drop the frame.
        if (_localPlayerId == 0 && _link is { IsHost: true })
            _localPlayerId = _link.HostPlayerId;

        _audioSystem ??= gameRoot.Registry.Get<AudioSystem>("AudioSystem");
        _audioSystem?.EnsureBuses();
        _voiceBus ??= _audioSystem?.GetBus("Voice");

        UpdateMicrophone(gameRoot);
        CreatePendingSpeakers();
        UpdateSpatial(gameRoot);
        PruneSpeakers();
        PublishBindings();
    }

    // ── Link and session ───────────────────────────────────────────────────────

    private WorldSession? FindSession(GameRoot root)
    {
        var selected = root.SelectedWorld;
        if (selected is not null)
        {
            var session = root.FindWorldSession(selected);

            // Only prefer the focused world when it is actually networked; otherwise
            // fall through to whichever session owns the connection.
            if (session?.Link is NetworkWorldLink)
                return session;
        }

        foreach (var session in root.WorldManager.Sessions)
        {
            if (session.Link is NetworkWorldLink)
                return session;
        }

        return null;
    }

    private void ReconcileLink(GameRoot root)
    {
        var session = FindSession(root);
        var link = session?.Link as NetworkWorldLink;

        if (ReferenceEquals(link, _link))
            return;

        if (_link is not null)
        {
            _link.VoiceFrameReceived -= OnVoiceFrame;
            ResetSpeakers();
        }

        _link = link;
        if (_link is not null)
            _link.VoiceFrameReceived += OnVoiceFrame;
    }

    // ── Transmit ───────────────────────────────────────────────────────────────

    private void UpdateMicrophone(GameRoot root)
    {
        var mic = FindFirst<VoiceMicrophoneComponent>(root);

        // The device stays open while the microphone is enabled, even with
        // push-to-talk: opening and closing a capture device every key press costs
        // tens of milliseconds and burps the first syllable. PTT only gates packets.
        bool wanted = Enabled && mic is not null && !MicrophoneMuted;

        _inputGain = mic?.Gain ?? 1f;
        _gateThresholdDb = mic?.GateThresholdDb ?? _settings.GateThresholdDb;
        _wantTransmit = wanted && mic!.IsTransmitting;

        if (wanted)
        {
            if (_captureProvider is null && !_captureWarned)
            {
                _captureWarned = true;
                GameRoot.Log?.Warning(
                    "[Voice] The audio backend does not implement IAudioCaptureProvider; the microphone is unavailable.");
            }

            EnsureCapture();
        }
        else
        {
            StopCapture();
        }

        if (_sender is not null && Math.Abs(_sender.GateThresholdDb - _gateThresholdDb) > 0.1f)
            _sender.GateThresholdDb = _gateThresholdDb;
    }

    private void EnsureCapture()
    {
        if (_capture is not null || _captureProvider is null)
            return;

        try
        {
            _capture = _captureProvider.OpenCapture(new AudioCaptureDesc
            {
                SampleRate = _settings.SampleRate,
                Channels = 1,
                BufferFrames = 0,
            });
            _capture.Start();
            _settings.GateThresholdDb = _gateThresholdDb;
            _sender = new VoiceSender(_settings);

            GameRoot.Log?.Information(
                "[Voice] Capture started: {Rate} Hz, {Channels} channel(s), gate {Gate:0} dBFS, monitor={Monitor}",
                _capture.SampleRate, _capture.Channels, _gateThresholdDb, MonitorMicrophone);

            if (MonitorMicrophone)
                EnsureMonitorChannel();

            StartThreads();
        }
        catch (Exception ex)
        {
            _capture?.Dispose();
            _capture = null;
            _sender?.Dispose();
            _sender = null;

            if (!_captureWarned)
            {
                _captureWarned = true;
                GameRoot.Log?.Warning(ex, "[Voice] Could not open the microphone capture stream");
            }
        }
    }

    private void EnsureMonitorChannel()
    {
        if (_monitorChannel is not null || _engine is null || !_engine.IsRunning)
            return;

        try
        {
            _monitorChannel = _engine.CreateChannel(new AudioChannelDesc
            {
                Name = "Voice Monitor",
                Kind = AudioChannelKind.Stream,
                Bus = _voiceBus?.Handle ?? default,
                OutputChannels = 0,
                Gain = 0.5f,
            });
            _monitorChannel.Play();
        }
        catch (Exception ex)
        {
            _monitorChannel = null;
            GameRoot.Log?.Warning(ex, "[Voice] Could not open the local monitor channel");
        }
    }

    private void StopCapture()
    {
        if (_capture is null && _captureThread is null)
            return;

        StopThreads();

        try { _capture?.Stop(); } catch { }
        try { _capture?.Dispose(); } catch { }
        _capture = null;

        try { _monitorChannel?.Stop(); } catch { }
        try { _monitorChannel?.Dispose(); } catch { }
        _monitorChannel = null;

        _sender?.Dispose();
        _sender = null;
    }

    // ── Receive ────────────────────────────────────────────────────────────────

    private void OnVoiceFrame(ReadOnlyMemory<byte> frame)
    {
        if (!Enabled || !_voiceSupported)
            return;

        if (!VoicePacket.TryRead(frame.Span, out var header, out var payload))
            return;

        if (header.SpeakerId == 0)
            return;

        long local = Volatile.Read(ref _localPlayerId);
        if (local != 0 && header.SpeakerId == (uint)local)
            return;

        var receiver = _receivers.GetOrAdd(
            header.SpeakerId,
            static (id, settings) => new VoiceReceiver(settings, id),
            _settings);

        _pendingSpeakers.Enqueue(header.SpeakerId);

        lock (_receiverLock)
        {
            receiver.Push(header, payload);
        }
    }

    private void CreatePendingSpeakers()
    {
        while (_pendingSpeakers.TryDequeue(out uint playerId))
        {
            if (_bindings.ContainsKey(playerId))
                continue;

            if (!_receivers.TryGetValue(playerId, out var receiver))
                continue;

            IAudioChannel? channel = null;
            try
            {
                channel = _engine!.CreateChannel(new AudioChannelDesc
                {
                    Name = $"Voice {playerId}",
                    Kind = AudioChannelKind.Stream,
                    Bus = _voiceBus?.Handle ?? default,
                    OutputChannels = 0,
                    Gain = 1f,
                    Pan = 0f,
                });
                channel.Play();
            }
            catch (Exception ex)
            {
                channel?.Dispose();
                channel = null;
                GameRoot.Log?.Warning(ex, "[Voice] Could not create a channel for player {PlayerId}", playerId);
            }

            _bindings[playerId] = new SpeakerBinding
            {
                PlayerId = playerId,
                Receiver = receiver,
                Channel = channel,
            };
            _bindingsDirty = true;
        }
    }

    private void UpdateSpatial(GameRoot root)
    {
        var listener = AudioSpatialMath.FindListener(root);
        var speakers = FindSpeakers(root);

        // Clear the presentation flag first; only a speaker with live packets or
        // the local capture gets it back below. This runs even with no remote
        // speakers so the host can see its own transmission while testing alone.
        foreach (var candidate in speakers.Values)
            candidate.IsSpeaking = false;

        if (_localPlayerId != 0 && speakers.TryGetValue(_localPlayerId, out var localSpeaker))
            localSpeaker.IsSpeaking = _sender is { LastFrameTransmitted: true };

        foreach (var binding in _bindings.Values)
        {
            var channel = binding.Channel;
            if (channel is null)
                continue;

            if (speakers.TryGetValue(binding.PlayerId, out var speaker))
            {
                AudioSpatialMath.Spatialize(
                    listener,
                    speaker.Position,
                    speaker.Volume,
                    0f,
                    speaker.MinDistance,
                    speaker.MaxDistance,
                    speaker.Attenuation,
                    speaker.SpatialBlend,
                    out float gain,
                    out float pan);

                binding.Gain = Math.Clamp(gain, 0f, 1f);
                binding.Pan = Math.Clamp(pan, -1f, 1f);
                binding.Muted = speaker.Muted;

                // Presentation: a demo (or a UI) can light up the speaker while
                // packets are arriving. Read-only for gameplay, never replicated.
                long sincePacket = Stopwatch.GetTimestamp() - binding.Receiver.LastActivityTicks;
                speaker.IsSpeaking = sincePacket < Stopwatch.Frequency * 4 / 10;
            }
            else
            {
                // No authoring for this player yet: play centred at full volume rather
                // than drop the audio. A missing speaker element should not mute chat.
                binding.Gain = 1f;
                binding.Pan = 0f;
                binding.Muted = false;
            }

            try
            {
                channel.Gain = binding.Gain;
                channel.Pan = binding.Pan;
                channel.Muted = binding.Muted;
            }
            catch
            {
                // Channel torn down underneath us; the prune pass will finish the job.
            }
        }
    }

    private void PruneSpeakers()
    {
        List<uint>? stale = null;
        long now = Stopwatch.GetTimestamp();
        long timeout = Stopwatch.Frequency * 5; // five seconds without a packet

        foreach (var pair in _bindings)
        {
            if (now - pair.Value.Receiver.LastActivityTicks < timeout)
                continue;

            (stale ??= new List<uint>()).Add(pair.Key);
        }

        if (stale is null)
            return;

        foreach (uint playerId in stale)
        {
            var binding = _bindings[playerId];
            _bindings.Remove(playerId);

            try { binding.Channel?.Stop(); } catch { }
            try { binding.Channel?.Dispose(); } catch { }

            _receivers.TryRemove(playerId, out _);
            lock (_receiverLock)
            {
                binding.Receiver.Dispose();
            }

            _bindingsDirty = true;
        }
    }

    private void PublishBindings()
    {
        if (!_bindingsDirty)
            return;

        _bindingsDirty = false;

        var snapshot = new SpeakerBinding[_bindings.Count];
        _bindings.Values.CopyTo(snapshot, 0);
        Volatile.Write(ref _bindingSnapshot, snapshot);
    }

    private void ResetSpeakers()
    {
        Volatile.Write(ref _bindingSnapshot, Array.Empty<SpeakerBinding>());

        foreach (var binding in _bindings.Values)
        {
            try { binding.Channel?.Stop(); } catch { }
            try { binding.Channel?.Dispose(); } catch { }
        }
        _bindings.Clear();

        lock (_receiverLock)
        {
            foreach (var receiver in _receivers.Values)
            {
                try { receiver.Dispose(); } catch { }
            }
            _receivers.Clear();
        }

        while (_pendingSpeakers.TryDequeue(out _)) { }
        _bindingsDirty = true;
        PublishBindings();
    }

    // ── Threads ────────────────────────────────────────────────────────────────

    private void StartThreads()
    {
        if (_cts is not null)
            return;

        _cts = new CancellationTokenSource();
        var token = _cts.Token;

        _captureThread = new Thread(() => CaptureLoop(token))
        {
            IsBackground = true,
            Name = "V12 Voice Capture",
            Priority = ThreadPriority.AboveNormal,
        };

        _playbackThread = new Thread(() => PlaybackLoop(token))
        {
            IsBackground = true,
            Name = "V12 Voice Playback",
            Priority = ThreadPriority.AboveNormal,
        };

        _captureThread.Start();
        _playbackThread.Start();
    }

    private void StopThreads()
    {
        var cts = _cts;
        if (cts is null)
            return;

        _cts = null;
        try { cts.Cancel(); } catch { }

        try { _captureThread?.Join(250); } catch { }
        try { _playbackThread?.Join(250); } catch { }

        _captureThread = null;
        _playbackThread = null;
        cts.Dispose();
    }

    private void CaptureLoop(CancellationToken token)
    {
        var capture = _capture;
        var sender = _sender;
        if (capture is null || sender is null)
            return;

        int channels = Math.Max(1, capture.Channels);
        int frameSamples = _settings.SamplesPerFrame;

        var scratch = new float[frameSamples * channels * 2];
        var monoScratch = new float[frameSamples * 4];
        var ring = new VoiceSampleRing(frameSamples * 8);
        var frame = new float[frameSamples];
        var packet = new byte[VoicePacket.HeaderSize + VoicePacket.MaxPayloadSize];

        int monitorChannels = Math.Clamp(_engine?.Info.Channels ?? 1, 1, 2);
        var monitorFrame = new float[frameSamples * monitorChannels];
        bool wasTransmitting = false;

        // Emit at most one frame per interval. A buffered input stream may hand
        // back a burst; without this the encoder would run flat out and burn a
        // core on audio nobody can hear yet.
        long frameTicks = Stopwatch.Frequency * _settings.FrameMilliseconds / 1000;
        long nextFrame = Stopwatch.GetTimestamp();

        while (!token.IsCancellationRequested)
        {
            int read;
            try
            {
                read = capture.Read(scratch);
            }
            catch
            {
                break;
            }

            if (read > 0)
            {
                int frames = read / channels;
                if (frames > 0)
                {
                    if (monoScratch.Length < frames)
                        monoScratch = new float[frames];

                    for (int f = 0; f < frames; f++)
                    {
                        int baseIndex = f * channels;
                        float sum = 0f;
                        for (int c = 0; c < channels; c++)
                            sum += scratch[baseIndex + c];
                        monoScratch[f] = sum / channels;
                    }

                    ring.Write(monoScratch.AsSpan(0, frames));
                }
            }

            if (ring.Count < frameSamples)
            {
                Thread.Sleep(1);
                continue;
            }

            long now = Stopwatch.GetTimestamp();
            if (now < nextFrame)
            {
                Thread.Sleep(1);
                continue;
            }

            ring.Read(frame);

            if (_wantTransmit != wasTransmitting)
            {
                wasTransmitting = _wantTransmit;
                GameRoot.Log?.Information("[Voice] Transmit {State}", _wantTransmit ? "on" : "off");
            }

            if (_wantTransmit)
            {
                float gain = _inputGain;
                if (Math.Abs(gain - 1f) > 0.001f)
                {
                    for (int i = 0; i < frame.Length; i++)
                        frame[i] = Math.Clamp(frame[i] * gain, -1f, 1f);
                }

                WriteMonitor(monitorFrame, frame, monitorChannels);

                int length;
                try
                {
                    length = sender.Encode(frame, (uint)Volatile.Read(ref _localPlayerId), packet);
                }
                catch
                {
                    length = 0;
                }

                if (length > 0)
                {
                    var link = Volatile.Read(ref _link);
                    try
                    {
                        link?.SendVoice(packet.AsSpan(0, length));
                    }
                    catch
                    {
                        // A dead socket must not kill the capture thread.
                    }
                }
            }

            nextFrame += frameTicks;

            // Fell far behind (a stall, a debugger pause): resync instead of
            // bursting a backlog of frames at the network.
            if (now - nextFrame > frameTicks * 4)
                nextFrame = now + frameTicks;

            // The ring is deliberately small; if the consumer stalled, drop rather
            // than transmit stale audio minutes later.
            if (ring.Free < frameSamples)
                ring.Clear();
        }
    }

    private void WriteMonitor(float[] buffer, ReadOnlySpan<float> frame, int channels)
    {
        var monitor = _monitorChannel;
        if (monitor is null)
            return;

        try
        {
            if (channels <= 1)
            {
                monitor.Write(frame);
                return;
            }

            for (int f = 0; f < frame.Length; f++)
            {
                float sample = frame[f];
                int index = f * channels;
                for (int c = 0; c < channels; c++)
                    buffer[index + c] = sample;
            }

            monitor.Write(buffer.AsSpan(0, frame.Length * channels));
        }
        catch
        {
            // Monitoring is diagnostic; never let it stop capture.
        }
    }

    private void PlaybackLoop(CancellationToken token)
    {
        int frameSamples = _settings.SamplesPerFrame;

        // A Stream track has no channel argument: the native source is created at the
        // mixer's width. Writing mono into a stereo track would be read as interleaved
        // L/R pairs, so duplicate each decoded sample across the output channels.
        int outputChannels = Math.Clamp(_engine?.Info.Channels ?? 1, 1, 2);

        var mono = new float[frameSamples];
        var interleaved = new float[frameSamples * outputChannels];
        long frameTicks = Stopwatch.Frequency * _settings.FrameMilliseconds / 1000;
        long next = Stopwatch.GetTimestamp();

        while (!token.IsCancellationRequested)
        {
            long now = Stopwatch.GetTimestamp();
            if (now < next)
            {
                Thread.Sleep(1);
                continue;
            }

            var bindings = Volatile.Read(ref _bindingSnapshot);
            for (int i = 0; i < bindings.Length; i++)
            {
                var binding = bindings[i];
                var channel = binding.Channel;
                if (channel is null)
                    continue;

                int written;
                try
                {
                    lock (_receiverLock)
                    {
                        written = binding.Receiver.Read(mono);
                    }
                }
                catch (ObjectDisposedException)
                {
                    continue;
                }
                catch
                {
                    continue;
                }

                if (written <= 0)
                    continue;

                try
                {
                    if (outputChannels == 1)
                    {
                        channel.Write(mono.AsSpan(0, written));
                    }
                    else
                    {
                        for (int f = 0; f < written; f++)
                        {
                            float sample = mono[f];
                            int index = f * outputChannels;
                            for (int c = 0; c < outputChannels; c++)
                                interleaved[index + c] = sample;
                        }

                        channel.Write(interleaved.AsSpan(0, written * outputChannels));
                    }
                }
                catch
                {
                    // Disposed mid-write; pruning will clean up.
                }
            }

            next += frameTicks;

            // A debugger pause or a load spike should not be repaid as a burst of
            // stale frames; resynchronise instead.
            long behind = Stopwatch.GetTimestamp() - next;
            if (behind > frameTicks * 4)
                next = Stopwatch.GetTimestamp() + frameTicks;
        }
    }

    // ── Scene queries ──────────────────────────────────────────────────────────

    private static T? FindFirst<T>(GameRoot root) where T : class, IComponent
    {
        // All loaded worlds, not just the simulated set: a client's session world is
        // Remote and deliberately not ticking, but it still owns the local player's
        // microphone and the replicated avatars.
        foreach (var world in root.Worlds)
        {
            foreach (var element in world.Root)
            {
                var found = FindFirstOn(element, static e => e.GetComponent<T>());
                if (found is not null)
                    return found;
            }
        }

        return null;
    }

    private static Dictionary<long, VoiceSpeakerComponent> FindSpeakers(GameRoot root)
    {
        var result = new Dictionary<long, VoiceSpeakerComponent>();

        foreach (var world in root.Worlds)
        {
            foreach (var element in world.Root)
                CollectSpeakers(element, result);
        }

        return result;
    }

    private static void CollectSpeakers(IWorldElement element, Dictionary<long, VoiceSpeakerComponent> result)
    {
        var speaker = element.GetComponent<VoiceSpeakerComponent>();
        if (speaker is not null && speaker.PlayerId != 0)
            result[speaker.PlayerId] = speaker;

        if (element.Children is null)
            return;

        foreach (var child in element.Children)
            CollectSpeakers(child, result);
    }

    private static T? FindFirstOn<T>(IWorldElement element, Func<IWorldElement, T?> probe)
        where T : class, IComponent
    {
        var found = probe(element);
        if (found is not null)
            return found;

        if (element.Children is null)
            return null;

        foreach (var child in element.Children)
        {
            found = FindFirstOn(child, probe);
            if (found is not null)
                return found;
        }

        return null;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        StopCapture();

        if (_link is not null)
        {
            _link.VoiceFrameReceived -= OnVoiceFrame;
            _link = null;
        }

        ResetSpeakers();
    }
}

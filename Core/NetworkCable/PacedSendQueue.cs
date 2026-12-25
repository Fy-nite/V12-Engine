using System;
using System.Collections.Generic;
using System.Diagnostics;
using LiteNetLib;

namespace V12.Core.NetworkCable
{
    /// <summary>
    /// Per-peer token bucket for reliable sends.
    /// <para>
    /// LiteNetLib's reliable window is 64 packets (NetConstants.DefaultWindowSize
    /// in 2.x, previously hardcoded), so a large message - a world snapshot, a
    /// full sync keyframe - leaves as one continuous burst. A burst that overruns a home uplink or a router's UDP
    /// state can blackhole the flow, and the peers only notice it as
    /// <see cref="DisconnectReason.Timeout"/>. Queuing reliable app messages
    /// here and releasing them at a configured rate paces that burst.
    /// </para>
    /// <para>
    /// Unreliable state never goes through here: it is self-correcting and must
    /// never wait behind old data. The queue is FIFO per peer, so
    /// ReliableOrdered semantics are preserved. Thread safe: producers enqueue
    /// from the game thread, the network poll thread drains.
    /// </para>
    /// </summary>
    internal sealed class PacedSendQueue
    {
        private readonly struct PendingSend
        {
            public readonly byte[] Data;
            public readonly byte Channel;
            public readonly DeliveryMethod Method;

            public PendingSend(byte[] data, byte channel, DeliveryMethod method)
            {
                Data = data;
                Channel = channel;
                Method = method;
            }
        }

        private readonly object _gate = new();
        private readonly Queue<PendingSend> _queue = new();
        private double _tokens;
        private long _lastRefillTimestamp;
        private long _queuedBytes;

        public PacedSendQueue(double burstBytes)
        {
            _tokens = Math.Max(1024, burstBytes);
            _lastRefillTimestamp = Stopwatch.GetTimestamp();
        }

        /// <summary>Bytes waiting to be sent. Used for diagnostics and backpressure.</summary>
        public long QueuedBytes
        {
            get { lock (_gate) return _queuedBytes; }
        }

        public void Enqueue(byte[] data, byte channel, DeliveryMethod method)
        {
            if (data == null || data.Length == 0) return;

            lock (_gate)
            {
                _queue.Enqueue(new PendingSend(data, channel, method));
                _queuedBytes += data.Length;
            }
        }

        /// <summary>
        /// Sends as many queued messages as the bucket allows. Called from the
        /// network poll thread only.
        /// </summary>
        public void Drain(NetPeer peer, double bytesPerSecond, double burstBytes)
        {
            if (bytesPerSecond <= 0) bytesPerSecond = 1;
            if (burstBytes <= 0) burstBytes = 1024;

            long now = Stopwatch.GetTimestamp();
            while (true)
            {
                PendingSend next;
                lock (_gate)
                {
                    double elapsed = (now - _lastRefillTimestamp) / (double)Stopwatch.Frequency;
                    if (elapsed > 0)
                    {
                        _lastRefillTimestamp = now;
                        _tokens = Math.Min(burstBytes, _tokens + elapsed * bytesPerSecond);
                    }

                    if (_queue.Count == 0) return;

                    next = _queue.Peek();

                    // A single MessageDTO cannot be split here, so an oversized
                    // message is allowed through once the bucket is full; the
                    // resulting debt delays everything behind it.
                    double needed = Math.Min(next.Data.Length, burstBytes);
                    if (_tokens < needed) return;

                    _queue.Dequeue();
                    _queuedBytes -= next.Data.Length;
                    _tokens -= next.Data.Length;
                }

                try
                {
                    peer.Send(next.Data, next.Channel, next.Method);
                }
                catch
                {
                    // A peer that vanished mid-send is already being torn down
                    // by LiteNetLib; its queue is dropped on disconnect.
                }

                now = Stopwatch.GetTimestamp();
            }
        }
    }
}

using System.Text;
using SIPSorcery.Net;
using SpawnDev.SpawnJS.JSObjects;
// SpawnJS 2.0 flattens WebRTC wrappers into SpawnDev.SpawnJS.JSObjects, which now also
// declares an RTCDataChannel. This desktop impl wraps SipSorcery's channel exclusively,
// so bind the bare name to SipSorcery's to resolve the collision (the SpawnJS JS types
// like ArrayBuffer/TypedArray are still needed for the IRTCDataChannel Send overloads).
using RTCDataChannel = SIPSorcery.Net.RTCDataChannel;

namespace SpawnDev.RTC.Desktop
{
    /// <summary>
    /// Desktop implementation of IRTCDataChannel.
    /// Wraps SipSorcery's RTCDataChannel.
    /// JS type overloads (ArrayBuffer, TypedArray, Blob) throw PlatformNotSupportedException.
    /// </summary>
    public class DesktopRTCDataChannel : IRTCDataChannel
    {
        /// <summary>
        /// Direct access to the underlying SipSorcery RTCDataChannel.
        /// </summary>
        public RTCDataChannel NativeChannel { get; }

        private bool _disposed;

        public string Label => NativeChannel.label;
        public string ReadyState => NativeChannel.readyState.ToString();
        public ushort? Id => NativeChannel.id;
        public bool Ordered => NativeChannel.ordered;
        public string Protocol => NativeChannel.protocol ?? "";
        public bool Negotiated => NativeChannel.negotiated;
        public long BufferedAmount => (long)NativeChannel.bufferedAmount;

        public ushort? MaxPacketLifeTime => NativeChannel.maxPacketLifeTime;
        public ushort? MaxRetransmits => NativeChannel.maxRetransmits;
        public long BufferedAmountLowThreshold
        {
            get => (long)NativeChannel.bufferedAmountLowThreshold;
            set
            {
                NativeChannel.bufferedAmountLowThreshold = (ulong)value;
                // Subscribe to the fork's native bufferedamountlow (see StartBufferedAmountLowPoller). Callers such as
                // SpawnDev.WebTorrent's RtcPeer.Send wait on this event for SCTP backpressure; without a signal they sat on a
                // timeout for every chunk sent over the threshold (diagnosed 2026-04-29, SpawnDev.ILGPU.P2P LargeBuffer_1MB).
                StartBufferedAmountLowPoller();
            }
        }
        public string BinaryType
        {
            get => NativeChannel.binaryType ?? "arraybuffer";
            set => NativeChannel.binaryType = value;
        }

        public event Action? OnOpen;
        public event Action? OnClose;
        public event Action? OnClosing { add { } remove { } }  // SipSorcery has no closing state - never fires
        public event Action? OnBufferedAmountLow;  // Fired by the emulated poller in StartBufferedAmountLowPoller.
        public event Action<string>? OnStringMessage;
        public event Action<byte[]>? OnBinaryMessage;
        public event Action<ArrayBuffer>? OnArrayBufferMessage { add { } remove { } }  // ArrayBuffer is browser-only - never fires on desktop
        public event Action<string>? OnError;

        public DesktopRTCDataChannel(RTCDataChannel channel)
        {
            NativeChannel = channel;
            NativeChannel.onopen += HandleOpen;
            NativeChannel.onclose += HandleClose;
            NativeChannel.onmessage += HandleMessage;
            NativeChannel.onerror += HandleError;
        }

        // --- Send: universal ---
        // A channel that is not open refuses to send, as the browser does (InvalidStateError). SIPSorcery logged a warning and DROPPED
        // the message, so a send on a still-connecting channel was lost silently on desktop only (2026-12-01: RTC's
        // Signaling.Embedded_TwoPeers sent 500 ms after getting its channel and lost the message whenever opening took longer).
        private void EnsureOpen()
        {
            if (NativeChannel.readyState != SIPSorcery.Net.RTCDataChannelState.open)
                throw new InvalidOperationException($"InvalidStateError: data channel '{Label}' is {ReadyState}, not open; a message sent now would be lost.");
        }

        public void Send(string data) { EnsureOpen(); NativeChannel.send(data); }
        public void Send(byte[] data) { EnsureOpen(); NativeChannel.send(data); }

        // --- Send: JS types (not supported on desktop) ---
        public void Send(ArrayBuffer data) =>
            throw new PlatformNotSupportedException("ArrayBuffer is only available in Blazor WASM. Use Send(byte[]) on desktop.");

        public void Send(TypedArray data) =>
            throw new PlatformNotSupportedException("TypedArray is only available in Blazor WASM. Use Send(byte[]) on desktop.");

        public void Send(Blob data) =>
            throw new PlatformNotSupportedException("Blob is only available in Blazor WASM. Use Send(byte[]) on desktop.");

        public void Send(DataView data) =>
            throw new PlatformNotSupportedException("DataView is only available in Blazor WASM. Use Send(byte[]) on desktop.");

        public void Close() => NativeChannel.close();

        private void HandleOpen()
        {
            OnOpen?.Invoke();
        }

        private void HandleClose()
        {
            OnClose?.Invoke();
        }

        private void HandleMessage(RTCDataChannel dc, DataChannelPayloadProtocols protocol, byte[] data)
        {
            switch (protocol)
            {
                case DataChannelPayloadProtocols.WebRTC_String:
                    OnStringMessage?.Invoke(Encoding.UTF8.GetString(data));
                    break;
                case DataChannelPayloadProtocols.WebRTC_String_Empty:
                    OnStringMessage?.Invoke("");
                    break;
                case DataChannelPayloadProtocols.WebRTC_Binary:
                    OnBinaryMessage?.Invoke(data);
                    break;
                case DataChannelPayloadProtocols.WebRTC_Binary_Empty:
                    OnBinaryMessage?.Invoke(System.Array.Empty<byte>());
                    break;
                default:
                    OnBinaryMessage?.Invoke(data);
                    break;
            }
            // OnArrayBufferMessage intentionally never fires on desktop
        }

        private void HandleError(string error)
        {
            OnError?.Invoke(error);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            NativeChannel.onopen -= HandleOpen;
            NativeChannel.onclose -= HandleClose;
            NativeChannel.onmessage -= HandleMessage;
            NativeChannel.onerror -= HandleError;
        }

        // ===== OnBufferedAmountLow =====
        //
        // The fork raises onbufferedamountlow natively (SpawnDev.SIPSorcery 10.0.21+), from the SCTP send loop at the moment queued
        // data leaves for the wire. This used to be emulated by polling bufferedAmount every 20 ms, and a sender waiting on it
        // could sit up to a poll interval with an empty queue: SpawnDev.WebTorrent's 64 KB backpressure moved ~1.4 MB/s from a
        // desktop seeder to Chrome on one machine (2026-12-14).

        private int _bufferPollerStarted; // 0 = not subscribed, 1 = subscribed

        private void StartBufferedAmountLowPoller()
        {
            // Once: the first time a threshold is set.
            if (System.Threading.Interlocked.Exchange(ref _bufferPollerStarted, 1) != 0)
                return;
            NativeChannel.onbufferedamountlow += () =>
            {
                if (_disposed) return;
                try { OnBufferedAmountLow?.Invoke(); }
                catch { /* never let a consumer exception escape into the SCTP send loop */ }
            };
        }
    }
}

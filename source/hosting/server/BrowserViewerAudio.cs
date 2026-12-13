using System.Buffers.Binary;
using System.Net.WebSockets;
using System.Text.Json;
using Microsoft.Playwright;

namespace Urd.Server;

// A viewer can change tabs, mute or disconnect while Chromium is still granting capture.
// Only the latest request can publish. Never wait for Chromium on the input or send loop.
internal sealed class BrowserViewerAudio(IPage page, ListenForBrowserAudio listen, Action wakeSender) {
  internal const int MaxPackets = 3; // 120 ms of audio, independent of the latest JPEG.
  private static readonly TimeSpan OperationTimeout = TimeSpan.FromSeconds(10);
  private readonly Lock gate = new();
  private readonly Queue<(byte[] Data, WebSocketMessageType Type)> packets = new(MaxPackets);
  private BrowserViewerInput? requested;
  private CancellationTokenSource? opening;
  private IAsyncDisposable? subscription;
  private Task? worker;
  private bool admitted;
  private bool closed;

  internal void Admit() {
    lock (gate) {
      admitted = true;
      StartWorker();
    }
  }

  internal void Receive(BrowserViewerInput request) {
    lock (gate) {
      if (!closed)
        Change(request.AudioEnabled ? request : null);
    }
  }

  internal Task CloseAsync() {
    lock (gate) {
      closed = true;
      Change(null);
      return worker?.WaitAsync(OperationTimeout, CancellationToken.None) ?? Task.CompletedTask;
    }
  }

  internal (byte[] Data, WebSocketMessageType Type)? TakePacket() {
    lock (gate)
      return packets.TryDequeue(out var packet) ? packet : null;
  }

  // Caller holds the gate. A packet already in flight is fenced by the request ID.
  private void Change(BrowserViewerInput? request) {
    requested = request;
    packets.Clear();
    opening?.Cancel();
    StartWorker();
  }

  private void StartWorker() {
    if (admitted && worker is null && (requested is not null || subscription is not null))
      worker = RunAsync();
  }

  private void Publish(BrowserViewerInput request, byte[]? samples) {
    lock (gate) {
      if (!ReferenceEquals(requested, request))
        return;
      if (samples is not { Length: 960 }) {
        Change(null);
        byte[] error = JsonSerializer.SerializeToUtf8Bytes(new { type = "audio", requestId = request.RequestId, error = true });
        packets.Enqueue((error, WebSocketMessageType.Text));
      } else {
        // JPEGs start with FF D8. 'A' marks 40 ms of independently decodable mono audio.
        byte[] packet = new byte[5 + samples.Length];
        packet[0] = (byte)'A';
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(1), request.RequestId);
        samples.CopyTo(packet, 5);
        if (packets.Count == MaxPackets)
          packets.Dequeue();
        packets.Enqueue((packet, WebSocketMessageType.Binary));
      }
    }
    wakeSender();
  }

  private async Task RunAsync() {
    await Task.Yield();
    while (true) {
      if (subscription is { } previous) {
        try {
          await previous.DisposeAsync();
        } catch (Exception error) when (IsAudioFailure(error)) {
          // The page or its browser may already be gone.
        }
      }

      BrowserViewerInput request;
      using var deadline = new CancellationTokenSource(OperationTimeout);
      lock (gate) {
        subscription = null;
        if (requested is null) {
          worker = null;
          return;
        }
        request = requested;
        opening = deadline;
      }
      IAsyncDisposable? next = null;
      try {
        next = await listen(page, samples => Publish(request, samples), deadline.Token);
      } catch (Exception error) when (IsAudioFailure(error)) {
        Publish(request, null);
      }
      lock (gate) {
        opening = null;
        subscription = next;
        if (ReferenceEquals(requested, request)) {
          worker = null;
          return;
        }
      }
      // Superseded during startup: retire even a late successful subscription.
    }
  }

  private static bool IsAudioFailure(Exception error) => error is PlaywrightException or TimeoutException
      or InvalidOperationException or OperationCanceledException or KeyNotFoundException or JsonException;
}

internal delegate Task<IAsyncDisposable> ListenForBrowserAudio(IPage page, Action<byte[]?> receive, CancellationToken cancellation);

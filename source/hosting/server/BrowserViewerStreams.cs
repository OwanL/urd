using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Playwright;
using SkiaSharp;
using Urd.Core.Tools;
using InputKind = Urd.Server.BrowserViewerInputKind;

namespace Urd.Server;

// One socket per viewer: binary JPEGs and audio, JSON controls and replies. Each viewer
// keeps only its newest unsent frame. Pointer coordinates are viewport CSS pixels.
internal sealed class BrowserViewerStreams {
  private const int MaxViewers = 16;
  private const int MaxViewersPerPage = 4;
  private const int MaxMessageBytes = 16 * 1024;
  private const int MaxEncodedFrameLength = 4 * 1024 * 1024;
  private const int MaxPendingInputs = 64;
  private const int MaxPendingFrameAcks = 16;
  private const int MaxPendingReplies = 4;
  private const int DefaultWidth = 1280;
  private const int DefaultHeight = 800;
  private const int FrameBound = BrowserViewerInput.MaxViewport;
  private const int FrameQuality = 70;
  private static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(15);
  private static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(2);
  private static readonly TimeSpan PlaywrightTimeout = TimeSpan.FromSeconds(10);
  private static readonly TimeSpan ActivityInterval = TimeSpan.FromSeconds(1);
  private static readonly TimeSpan InitialFrameGrace = TimeSpan.FromMilliseconds(300);
  private static readonly CloseReason PageClosed = new(WebSocketCloseStatus.NormalClosure, "The page closed.");
  private static readonly CloseReason BrowserTimedOut = new(WebSocketCloseStatus.InternalServerError, "The browser did not respond.");

  private readonly TimeProvider clock;
  private readonly ListenForBrowserAudio listenForAudio;
  private readonly Lock gate = new();
  private readonly Dictionary<Guid, PageStream> streams = [];
  // An issued command keeps the input lane across screencast generations.
  private readonly ConditionalWeakTable<IPage, PageInput> pageInputs = new();
  private int viewerCount;

  internal BrowserViewerStreams(TimeProvider? timeProvider = null, ListenForBrowserAudio? listen = null) {
    clock = timeProvider ?? TimeProvider.System;
    listenForAudio = listen ?? BrowserAudio.ListenAsync;
  }

  internal static BrowserViewerStreams Shared { get; } = new();

  internal async Task RunAsync(BrowserHost host, Guid ownerId, BrowserPage<IPage> page, WebSocket socket, CancellationToken cancellation) {
    ArgumentNullException.ThrowIfNull(host);
    ArgumentNullException.ThrowIfNull(page);
    ArgumentNullException.ThrowIfNull(socket);
    if (page.OwnerId != ownerId)
      throw new ArgumentException("The page belongs to another owner.", nameof(page));

    if (!TryReserveViewer()) {
      await CloseQuietlyAsync(socket, new(WebSocketCloseStatus.PolicyViolation, "Too many browser viewers are open."));
      return;
    }
    try {
      await WatchAsync(host, ownerId, page, socket, cancellation);
    } finally {
      lock (gate)
        viewerCount--;
    }
  }

  private bool TryReserveViewer() {
    lock (gate) {
      if (viewerCount >= MaxViewers)
        return false;
      viewerCount++;
      return true;
    }
  }

  // Read the socket even while waiting for the page or its input lane. A close or receive
  // failure cancels that wait rather than waiting for the input queue to drain.
  private async Task WatchAsync(BrowserHost host, Guid ownerId, BrowserPage<IPage> page, WebSocket socket,
      CancellationToken cancellation) {
    var viewer = new Viewer(this, page.Page);
    var inputs = new ViewerInputs();
    using var receiveEnd = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
    using var watchEnd = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
    PageInput pageInput;
    lock (gate)
      pageInput = pageInputs.GetValue(page.Page, static live => new PageInput(live));
    Task receiving = ReceiveAsync(socket, viewer, pageInput, inputs, receiveEnd.Token);
    Task applying = ApplyAsync(host, ownerId, page, viewer, pageInput, inputs, watchEnd.Token);
    Task sending = SendAsync(socket, viewer, watchEnd.Token);

    await Task.WhenAny(receiving, applying, sending, viewer.Ended.Task);
    await watchEnd.CancelAsync();
    await Task.WhenAll(sending, applying, viewer.Audio.CloseAsync()).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    CloseReason close = page.Page.IsClosed ? PageClosed : new(WebSocketCloseStatus.NormalClosure, "");
    if (viewer.Ended.Task.IsCompletedSuccessfully)
      close = viewer.Ended.Task.Result;
    await CloseQuietlyAsync(socket, close);
    receiveEnd.CancelAfter(CloseTimeout);
    await receiving.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

    foreach (Task task in new[] { receiving, applying, sending }) {
      if (task.Exception?.InnerException is { } failure)
        ExceptionDispatchInfo.Throw(failure);
    }
  }

  private async Task<PageStream?> JoinAsync(BrowserPage<IPage> page, Viewer viewer, PageInput pageInput,
      CancellationToken cancellation) {
    cancellation.ThrowIfCancellationRequested();
    // A claimed viewport restore or in-flight retirement can block admission; wait for that
    // specific blocker and check the page again before joining.
    PageStream? stream;
    Task? blocker;
    lock (gate)
      (stream, blocker) = TryAdmit(page, viewer, pageInput);
    while (blocker is not null) {
      // A restore only blocks admission once it claims the viewport. An unclaimed restore
      // can wait for the next last viewer to leave instead.
      await blocker.WaitAsync(PlaywrightTimeout, cancellation);
      cancellation.ThrowIfCancellationRequested();
      lock (gate)
        (stream, blocker) = TryAdmit(page, viewer, pageInput);
    }
    return stream;
  }

  // Caller holds the gate. Returns the joined stream, or the admission blocker to await;
  // both null means the viewer ended without joining.
  private (PageStream? Stream, Task? Blocker) TryAdmit(BrowserPage<IPage> page, Viewer viewer, PageInput pageInput) {
    if (page.Page.IsClosed) {
      viewer.End(PageClosed);
      return (null, null);
    }
    if (!pageInput.RestoringViewport.IsCompleted)
      return (null, pageInput.RestoringViewport);
    if (!streams.TryGetValue(page.Id, out PageStream? stream))
      stream = CreateStream(page, pageInput);
    else if (stream.Retiring is { } retiring)
      return (null, retiring.Task);
    if (stream is null) {
      viewer.End(PageClosed);
      return (null, null);
    }
    if (stream.Viewers.Count >= MaxViewersPerPage) {
      viewer.End(new(WebSocketCloseStatus.PolicyViolation, "This page has too many viewers."));
      return (null, null);
    }
    stream.Viewers.Add(viewer);
    if (stream.Latest is { } latest)
      viewer.PublishFrame(latest);
    return (stream, null);
  }

  // Caller holds the gate. Subscribe before checking again so a concurrent close isn't lost.
  private PageStream? CreateStream(BrowserPage<IPage> page, PageInput input) {
    var stream = new PageStream(page, input);
    // Closing a popup can crop the exposed tab. Damage below the crop may
    // never generate a screencast frame, so don't wait for one to recover.
    stream.CloseHandler = (_, closed) => {
      if (closed == page.Page)
        OnPageClosed(stream);
      else
        RequestAlignment(stream, tabClosed: true);
    };
    page.Page.Context.PageClose += stream.CloseHandler;
    if (page.Page.IsClosed) {
      page.Page.Context.PageClose -= stream.CloseHandler;
      return null;
    }
    streams.Add(page.Id, stream);
    stream.Starting = StartAsync(stream);
    return stream;
  }

  private async Task<ICDPSession?> StartAsync(PageStream stream) {
    // This task is installed under the gate. Only run browser work after releasing it.
    await Task.Yield();
    lock (gate) {
      if (stream.Closed || stream.Retiring is not null)
        return null;
    }
    ICDPSession? devTools = stream.Input.ParkedSession;
    stream.Input.ParkedSession = null;
    try {
      IPage page = stream.Page.Page;
      devTools ??= await page.Context.NewCDPSessionAsync(page);
      ICDPSession frames = devTools;
      await AlignSurfaceAsync(page, frames).WaitAsync(PlaywrightTimeout);
      ICDPSessionEvent frameEvent = devTools.Event("Page.screencastFrame");
      EventHandler<JsonElement?> handler = (_, frame) => OnFrame(stream, frames, frame);
      frameEvent.OnEvent += handler;
      stream.UnsubscribeFrames = () => frameEvent.OnEvent -= handler;
      if (await TryCdpAsync(() => StartScreencastAsync(frames))) {
        // Chromium only streams frames on compositor damage, so a quiet page would otherwise
        // stream nothing. One bounded screenshot after a grace covers that; no polling.
        stream.FirstFrameEnd = new();
        ObserveFailure(FirstFrameAsync(stream, frames, stream.FirstFrameEnd.Token));
        return frames;
      }
    } catch (Exception error) when (error is TimeoutException || IsBrowserFailure(error)) {
      // The page or browser may have closed before the session was ready.
    }
    stream.UnsubscribeFrames?.Invoke();
    stream.UnsubscribeFrames = null;
    if (devTools is not null)
      await TryCdpAsync(devTools.DetachAsync);
    return null;
  }

  // Chromium tabs share a native window, but each has its own Playwright layout.
  // Repair only this target's capture surface, never the window or the layout itself.
  private static Task AlignSurfaceAsync(IPage page, ICDPSession devTools) =>
      page.ViewportSize is { } viewport
          ? devTools.SendAsync("Emulation.setVisibleSize", new Dictionary<string, object> {
              ["width"] = viewport.Width, ["height"] = viewport.Height
            })
          : Task.CompletedTask;

  private void RequestAlignment(PageStream stream, bool tabClosed = false) {
    lock (gate) {
      if (stream.Closed || stream.Retiring is not null || stream.AlignmentQueued)
        return;
      // A burst of cropped frames needs one repair. A tab closing after the
      // command was issued can undo it, so queue at most one follow-up.
      if (!tabClosed && !stream.Aligning.IsCompleted)
        return;
      stream.AlignmentQueued = true;
      stream.Aligning = RealignAsync(stream, stream.Aligning);
      ObserveFailure(stream.Aligning);
    }
  }

  private async Task RealignAsync(PageStream stream, Task previous) {
    await Task.Yield();
    await previous.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    if (await stream.Starting is not { } devTools)
      return;
    // Sample the latest layout after an issued resize. The next resize and teardown
    // both wait for the actual CDP command so stale dimensions can't land later.
    await stream.LastResize.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    lock (gate) {
      stream.AlignmentQueued = false;
      if (stream.Closed || stream.Retiring is not null)
        return;
    }
    await QuietlyAsync(() => AlignSurfaceAsync(stream.Page.Page, devTools));
  }

  private static Task<JsonElement?> StartScreencastAsync(ICDPSession devTools) =>
      devTools.SendAsync("Page.startScreencast", new Dictionary<string, object> {
        ["format"] = "jpeg",
        ["quality"] = FrameQuality,
        ["maxWidth"] = FrameBound,
        ["maxHeight"] = FrameBound
      });

  private void OnFrame(PageStream stream, ICDPSession devTools, JsonElement? frame) {
    if (frame is not { ValueKind: JsonValueKind.Object } payload)
      return;
    if (payload.TryGetProperty("sessionId", out JsonElement session) && session.TryGetInt32(out int sessionId)) {
      lock (gate) {
        if (stream.Closed || stream.Retiring is not null)
          return;
        // A stopped session may be reused on reopen. Bound acknowledgements across generations.
        if (stream.Input.PendingFrameAcks >= MaxPendingFrameAcks) {
          foreach (Viewer viewer in stream.Viewers)
            viewer.End(BrowserTimedOut);
          return;
        }
        stream.Input.PendingFrameAcks++;
      }
      ObserveFailure(AckFrameAsync(stream.Input, devTools, sessionId));
    }
    PageViewportSizeResult? viewport = stream.Page.Page.ViewportSize;
    if (viewport is not null && SurfaceChanged(payload, viewport)) {
      RequestAlignment(stream);
      return;
    }
    if (DecodeFrame(payload) is not { } jpeg || IsStaleFrame(jpeg, viewport))
      return;
    lock (gate) {
      if (stream.Closed || stream.Retiring is not null)
        return;
      stream.Latest = jpeg;
      stream.FirstFrameEnd?.Cancel();
      foreach (Viewer viewer in stream.Viewers)
        viewer.PublishFrame(jpeg);
    }
  }

  private static bool SurfaceChanged(JsonElement frame, PageViewportSizeResult viewport) {
    if (!frame.TryGetProperty("metadata", out JsonElement metadata) || metadata.ValueKind != JsonValueKind.Object)
      return false;
    return Mismatch("deviceWidth", viewport.Width) || Mismatch("deviceHeight", viewport.Height);

    bool Mismatch(string name, int expected) =>
        metadata.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.Number
        && value.TryGetDouble(out double size) && size > 0 && Math.Abs(size - expected) >= 0.5;
  }

  // Metadata can already reflect the repair while the JPEG still shows the old
  // surface. At device scale 1, frames within the capture limit aren't scaled.
  private static bool IsStaleFrame(byte[] jpeg, PageViewportSizeResult? viewport) {
    if (viewport is null || viewport.Width > FrameBound || viewport.Height > FrameBound)
      return false;
    SKImageInfo size = SKBitmap.DecodeBounds(jpeg.AsSpan());
    return size.Width > 0 && (size.Width != viewport.Width || size.Height != viewport.Height);
  }

  // Chromium streams screencast frames only on compositor damage, so a page that stays
  // quiet leaves its viewers blank. After a short grace with no frame, take one screenshot
  // and publish it if the stream still has none. This is one attempt, never polled: the
  // next compositor damage restarts the real stream of frames.
  private async Task FirstFrameAsync(PageStream stream, ICDPSession devTools, CancellationToken cancellation) {
    try {
      await Task.Delay(InitialFrameGrace, clock, cancellation);
    } catch (OperationCanceledException) {
      return;
    }
    lock (gate) {
      // A modal may have stalled the browser work; issuing a screenshot there would queue
      // behind it for the input lane. The one-shot skips rather than waits.
      if (stream.Closed || stream.Retiring is not null || stream.Latest is not null || IsInputBlocked(stream.Input))
        return;
    }
    JsonElement? screenshot;
    try {
      screenshot = await devTools.SendAsync("Page.captureScreenshot", new Dictionary<string, object> {
        ["format"] = "jpeg",
        ["quality"] = FrameQuality
      });
    } catch (Exception error) when (IsBrowserFailure(error)) {
      return;
    }
    if (screenshot is not { } response || DecodeFrame(response) is not { } jpeg)
      return;
    if (IsStaleFrame(jpeg, stream.Page.Page.ViewportSize)) {
      RequestAlignment(stream);
      return;
    }
    lock (gate) {
      // A compositor frame or retirement during the screenshot wins; never publish over it.
      if (stream.Closed || stream.Retiring is not null || stream.Latest is not null || IsInputBlocked(stream.Input))
        return;
      stream.Latest = jpeg;
      foreach (Viewer viewer in stream.Viewers)
        viewer.PublishFrame(jpeg);
    }
  }

  private async Task AckFrameAsync(PageInput input, ICDPSession devTools, int sessionId) {
    try {
      await QuietlyAsync(() => devTools.SendAsync("Page.screencastFrameAck", new Dictionary<string, object> { ["sessionId"] = sessionId }));
    } finally {
      lock (gate)
        input.PendingFrameAcks--;
    }
  }

  private static byte[]? DecodeFrame(JsonElement frame) {
    if (frame.ValueKind != JsonValueKind.Object
        || !frame.TryGetProperty("data", out JsonElement data) || data.ValueKind != JsonValueKind.String
        || data.GetString() is not { Length: > 0 and <= MaxEncodedFrameLength } encoded)
      return null;
    try {
      return Convert.FromBase64String(encoded);
    } catch (FormatException) {
      return null;
    }
  }

  private void OnPageClosed(PageStream stream) {
    lock (gate) {
      if (stream.Closed)
        return;
      stream.Closed = true;
      stream.Latest = null;
      Forget(stream);
      foreach (Viewer viewer in stream.Viewers)
        viewer.End(PageClosed);
      stream.Retiring?.TrySetResult();
    }
  }

  private void Leave(PageStream stream, Viewer viewer) {
    TaskCompletionSource retiring;
    lock (gate) {
      stream.Viewers.Remove(viewer);
      // Even a closed page needs to unsubscribe after any in-flight startup.
      if (stream.Viewers.Count > 0)
        return;
      stream.Latest = null;
      retiring = new(TaskCreationOptions.RunContinuationsAsynchronously);
      stream.Retiring = retiring;
    }
    ObserveFailure(RetireAsync(stream, retiring));
  }

  private async Task RetireAsync(PageStream stream, TaskCompletionSource retired) {
    try {
      ICDPSession? devTools = await stream.Starting;
      stream.UnsubscribeFrames?.Invoke();
      // Retirement prevents a pending viewport change from issuing a restart. If a
      // restart was already issued, finish that transition before sending the final stop.
      bool canStop = await stream.Restarting;
      bool stopped = canStop && devTools is not null && !stream.Page.Page.IsClosed
          && await TryCdpAsync(() => devTools.SendAsync("Page.stopScreencast"));
      // A viewport change still applying must finish before admitting another generation
      // or restoring the viewport. Don't wait for unrelated input, which may open a modal.
      await stream.LastResize.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
      await stream.Aligning.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
      if (devTools is not null && !stream.Page.Page.IsClosed)
        await DetachOrParkAsync(stream.Input, devTools, stopped);
    } finally {
      lock (gate) {
        if (Forget(stream)) {
          stream.Input.NeedsViewportRestore |= stream.Resized;
          RestoreIfNeeded(stream.Page, stream.Input);
        }
        retired.TrySetResult();
      }
    }
  }

  private static bool IsInputBlocked(PageInput input) =>
      !input.Command.IsCompleted || input.Interaction.PendingDialog is not null;

  private async Task DetachOrParkAsync(PageInput input, ICDPSession devTools, bool stopped) {
    // Chromium can stop and start during a modal, but detach can stall. Only reuse a
    // cleanly stopped session: a timed-out CDP command can still complete on the old one.
    if (stopped && IsInputBlocked(input))
      input.ParkedSession = devTools;
    else
      await TryCdpAsync(devTools.DetachAsync);
  }

  // Caller holds the gate after removing the last stream. Keep one deferred restore per page,
  // separate from the input command so repeated reopens cannot build a chain of restores.
  private void RestoreIfNeeded(BrowserPage<IPage> page, PageInput input) {
    if (!input.NeedsViewportRestore || page.Page.IsClosed)
      return;
    if (!IsInputBlocked(input) && input.Pointer is null) {
      BeginRestore(page.Page, input);
    } else if (!input.WaitingToRestore) {
      input.WaitingToRestore = true;
      ObserveFailure(RestoreWhenUnblockedAsync(page, input));
    }
  }

  private async Task RestoreWhenUnblockedAsync(BrowserPage<IPage> page, PageInput input) {
    await Task.Yield();
    // Keep rechecking the block until the restore has begun or the need has ended. A dialog
    // can have come from outside the viewer's input lane, with no pending command to await:
    // recheck it and page closure without issuing work to a blocked browser.
    while (true) {
      (bool Blocked, Task Command) pending;
      lock (gate)
        pending = PendingRestoreCommand(page, input);
      if (!pending.Blocked)
        return;
      if (pending.Command.IsCompleted)
        await Task.Delay(ActivityInterval, clock);
      else
        await pending.Command.WaitAsync(ActivityInterval, clock).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }
  }

  // Caller holds the gate. Returns the command currently blocking the input lane; not
  // blocked means the restore need has ended or the restore has begun.
  private (bool Blocked, Task Command) PendingRestoreCommand(BrowserPage<IPage> page, PageInput input) {
    if (!input.NeedsViewportRestore || page.Page.IsClosed || streams.ContainsKey(page.Id)) {
      input.WaitingToRestore = false;
      return (false, Task.CompletedTask);
    }
    if (!IsInputBlocked(input) && input.Pointer is null) {
      input.WaitingToRestore = false;
      BeginRestore(page.Page, input);
      return (false, Task.CompletedTask);
    }
    return (true, input.Command);
  }

  // Caller holds the same gate as JoinAsync: once claimed, the restore must finish before
  // another viewer joins, even if BrowserInteraction queues the resize behind a screenshot.
  private static void BeginRestore(IPage page, PageInput input) {
    input.NeedsViewportRestore = false;
    input.RestoringViewport = RestoreViewportAsync(page, input.Interaction);
    ObserveFailure(input.RestoringViewport);
  }

  private static async Task RestoreViewportAsync(IPage page, BrowserInteraction interaction) {
    await Task.Yield();
    if (!page.IsClosed)
      await QuietlyAsync(() => interaction.ResizeAsync(DefaultWidth, DefaultHeight));
  }

  // Caller holds the gate. An old close callback or teardown can't remove a newer stream.
  private bool Forget(PageStream stream) {
    if (streams.GetValueOrDefault(stream.Page.Id) != stream)
      return false;
    streams.Remove(stream.Page.Id);
    stream.Page.Page.Context.PageClose -= stream.CloseHandler;
    stream.FirstFrameEnd?.Cancel();
    return true;
  }

  private static async Task SendAsync(WebSocket socket, Viewer viewer, CancellationToken cancellation) {
    using var timeout = new CancellationTokenSource();
    try {
      await foreach ((byte[] data, WebSocketMessageType type) in viewer.ReadOutgoingAsync(cancellation)) {
        cancellation.ThrowIfCancellationRequested();
        // Let an in-flight send finish before closing. Canceling it on page close could abort
        // the WebSocket instead of letting CloseOutputAsync send a close frame.
        timeout.CancelAfter(SendTimeout);
        await socket.SendAsync(data, type, endOfMessage: true, timeout.Token);
        timeout.CancelAfter(Timeout.InfiniteTimeSpan);
      }
    } catch (WebSocketException) {
      // The connection is gone; nothing more can be sent.
    } catch (OperationCanceledException) when (timeout.IsCancellationRequested) {
      viewer.End(new(WebSocketCloseStatus.PolicyViolation, "The viewer stopped receiving browser data."));
    }
  }

  private static async Task ReceiveAsync(WebSocket socket, Viewer viewer, PageInput pageInput,
      ViewerInputs inputs, CancellationToken cancellation) {
    byte[] buffer = new byte[MaxMessageBytes];
    try {
      while (await ReceiveMessageAsync(socket, viewer, buffer, cancellation) is int length) {
        Task dialog = pageInput.DialogOpened;
        BrowserViewerInput? input = BrowserViewerInput.Parse(buffer.AsMemory(0, length));
        if (input is null) {
          viewer.End(new(WebSocketCloseStatus.InvalidPayloadData, "Viewer messages are JSON objects with a type."));
          return;
        }
        // Don't replay queued input across a modal, even if it opens during admission.
        if (input.Kind == InputKind.Unknown)
          continue;
        if (input.Kind == InputKind.Audio) {
          viewer.Audio.Receive(input);
          continue;
        }
        if (pageInput.Interaction.PendingDialog is not null || dialog != pageInput.DialogOpened) {
          if (input.Kind == InputKind.Copy && !viewer.TryReplyToCopy(input.RequestId, null))
            return;
          continue;
        }
        if (!inputs.TryWrite(new(input, dialog))) {
          viewer.End(new(WebSocketCloseStatus.PolicyViolation, "Too many browser inputs are pending."));
          return;
        }
      }
    } catch (WebSocketException) {
      // The connection is gone; the viewer ends with it.
    } finally {
      inputs.Complete();
    }
  }

  private static async Task<int?> ReceiveMessageAsync(WebSocket socket, Viewer viewer, byte[] buffer, CancellationToken cancellation) {
    int length = 0;
    ValueWebSocketReceiveResult received;
    do {
      if (length == buffer.Length) {
        viewer.End(new(WebSocketCloseStatus.MessageTooBig, "Viewer messages are limited to 16 KiB."));
        return null;
      }
      received = await socket.ReceiveAsync(buffer.AsMemory(length), cancellation);
      if (received.MessageType == WebSocketMessageType.Close)
        return null;
      if (received.MessageType != WebSocketMessageType.Text) {
        viewer.End(new(WebSocketCloseStatus.InvalidMessageType, "Viewer messages are JSON text."));
        return null;
      }
      length += received.Count;
    } while (!received.EndOfMessage);
    return length;
  }

  private async Task ApplyAsync(BrowserHost host, Guid ownerId, BrowserPage<IPage> page, Viewer viewer,
      PageInput pageInput, ViewerInputs inputs, CancellationToken cancellation) {
    PageStream? stream = null;
    using var renewalEnd = new CancellationTokenSource();
    Task renewing = Task.CompletedTask;
    try {
      stream = await JoinAsync(page, viewer, pageInput, cancellation);
      if (stream is null)
        return;
      renewing = RenewWhileWatchingAsync(host, ownerId, page.Id, renewalEnd.Token);
      if (await stream.Starting.WaitAsync(PlaywrightTimeout, cancellation) is null) {
        viewer.End(stream.Page.Page.IsClosed ? PageClosed : new(WebSocketCloseStatus.InternalServerError, "The page could not be streamed."));
        return;
      }
      viewer.Audio.Admit();
      await foreach (QueuedBrowserViewerInput queued in inputs.ReadAllAsync(cancellation)) {
        string? selected = await ApplyInputAsync(stream, viewer, queued, cancellation);
        if (queued.Input.Kind == InputKind.Copy && !cancellation.IsCancellationRequested
            && !viewer.TryReplyToCopy(queued.Input.RequestId, selected))
          return;
      }
    } catch (TimeoutException) {
      viewer.End(BrowserTimedOut);
    } finally {
      viewer.Departed.TrySetResult();
      if (stream is not null) {
        await renewalEnd.CancelAsync();
        await renewing;
        Leave(stream, viewer);
      }
    }
  }

  private async Task<string?> ApplyInputAsync(PageStream stream, Viewer viewer, QueuedBrowserViewerInput queued, CancellationToken cancellation) {
    (BrowserViewerInput input, Task dialog) = queued;
    BrowserInteraction interaction = stream.Input.Interaction;
    using var waitEnd = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
    Task deadline = Task.Delay(PlaywrightTimeout, waitEnd.Token);
    Task command;
    Task<string?>? issued = null;
    try {
      // Another input can own the lane; keep waiting for its command before issuing ours.
      do {
        lock (gate) {
          cancellation.ThrowIfCancellationRequested();
          if (stream.Closed || interaction.PendingDialog is not null || dialog != stream.Input.DialogOpened)
            return null;
          command = stream.Input.Command;
          if (input.Kind == InputKind.Resize && !stream.Aligning.IsCompleted) {
            command = stream.Aligning;
          } else if (command.IsCompleted && stream.Input.Pointer is { Abandoned: true } abandoned) {
            command = BeginCancelPointer(stream.Input, abandoned);
          } else if (command.IsCompleted) {
            issued = RunInputAsync(stream, viewer, input, dialog, cancellation);
            command = stream.Input.Command = issued;
            if (input.Kind == InputKind.Resize)
              stream.LastResize = command;
            ObserveFailure(command);
          }
        }

        // A modal ends the viewer's wait, not the Playwright command. Keep its task in
        // the page lane so even a reopened viewer cannot overlap it once input resumes.
        Task finished = await Task.WhenAny(command, dialog, deadline);
        cancellation.ThrowIfCancellationRequested();
        if (dialog != stream.Input.DialogOpened)
          return null;
        if (finished == deadline)
          throw new TimeoutException();
      } while (issued is null);
      return await issued;
    } finally {
      await waitEnd.CancelAsync();
    }
  }

  private async Task<string?> RunInputAsync(PageStream stream, Viewer viewer, BrowserViewerInput input,
      Task dialog, CancellationToken cancellation) {
    // Install the real command in the lane before issuing browser work.
    await Task.Yield();
    try {
      IPage page = stream.Page.Page;
      PageInput lane = stream.Input;
      bool CanContinue() => !cancellation.IsCancellationRequested && !page.IsClosed
          && lane.Interaction.PendingDialog is null && dialog == lane.DialogOpened;
      if (!CanContinue())
        return null;
      switch (input.Kind) {
        case InputKind.Click when lane.Pointer is null:
          await page.Mouse.ClickAsync(input.X, input.Y);
          break;
        case InputKind.PointerDown:
        case InputKind.PointerMove:
        case InputKind.PointerUp:
        case InputKind.PointerCancel:
          await RunPointerAsync(lane, viewer, input, dialog, CanContinue);
          break;
        case InputKind.Wheel when lane.Pointer is null:
          await page.Mouse.MoveAsync(input.X, input.Y);
          if (CanContinue())
            await page.Mouse.WheelAsync(input.Dx, input.Dy);
          break;
        case InputKind.Back:
          await page.GoBackAsync(new() { WaitUntil = WaitUntilState.Commit, Timeout = (float)PlaywrightTimeout.TotalMilliseconds });
          break;
        case InputKind.Forward:
          await page.GoForwardAsync(new() { WaitUntil = WaitUntilState.Commit, Timeout = (float)PlaywrightTimeout.TotalMilliseconds });
          break;
        case InputKind.Copy:
          return await stream.Starting is { } copy && CanContinue()
              ? await BrowserViewerCommands.CopySelectionAsync(copy, CanContinue) : null;
        case InputKind.Key:
          await page.Keyboard.PressAsync(input.Text);
          break;
        case InputKind.Text:
          await page.Keyboard.InsertTextAsync(input.Text);
          break;
        case InputKind.Resize:
          // A pressed point is tied to the old viewport. Don't release onto a layout that
          // may have moved underneath it, even when another viewer initiated the resize.
          if (lane.Pointer is { } held)
            await ResetPointerAsync(lane, held);
          if (CanContinue()) {
            stream.Resized = true;
            await lane.Interaction.ResizeAsync(input.Width, input.Height);
            await RestartAfterResizeAsync(stream);
          }
          break;
      }
    } catch (Exception error) when (IsBrowserFailure(error)) {
      // An invalid key or a closing page needn't end the stream.
    }
    return null;
  }

  private async Task RunPointerAsync(PageInput lane, Viewer viewer, BrowserViewerInput input, Task dialog, Func<bool> canContinue) {
    PointerGesture? gesture = lane.Pointer;
    if (input.Kind == InputKind.PointerDown) {
      if (gesture is not null)
        return;
      // A held pointer can outlive the screencast. Its CDP session is page-scoped.
      ICDPSession session = lane.PointerSession ??= await lane.Page.Context.NewCDPSessionAsync(lane.Page);
      if (!canContinue())
        return;
      gesture = new(viewer.Departed.Task, session, dialog, input.X, input.Y);
      lock (gate)
        lane.Pointer = gesture;
      ObserveFailure(WatchPointerAsync(lane, gesture));
      await BrowserViewerCommands.MouseAsync(session, "mousePressed", "left", 1, 1, input.X, input.Y);
      return;
    }
    if (gesture is null || gesture.OwnerDeparted != viewer.Departed.Task)
      return;
    if (input.Kind == InputKind.PointerCancel) {
      await ResetPointerAsync(lane, gesture);
      return;
    }
    // The final move can be rate-limited at the client. Complete the drag at the
    // release point before lifting the button, unless that move opened a modal.
    if (input.Kind == InputKind.PointerMove || !(gesture.X, gesture.Y).Equals((input.X, input.Y))) {
      gesture.X = input.X;
      gesture.Y = input.Y;
      await BrowserViewerCommands.MouseAsync(gesture.Session, "mouseMoved", "left", 1, 0, input.X, input.Y);
    }
    if (input.Kind != InputKind.PointerUp || !canContinue())
      return;
    try {
      await BrowserViewerCommands.MouseAsync(gesture.Session, "mouseReleased", "left", 0, 1, input.X, input.Y);
    } finally {
      EndPointer(lane, gesture);
    }
  }

  private async Task WatchPointerAsync(PageInput lane, PointerGesture gesture) {
    await Task.WhenAny(gesture.Done.Task, gesture.Dialog, gesture.OwnerDeparted, lane.Closed.Task);
    while (true) {
      Task command;
      lock (gate) {
        if (lane.Pointer != gesture || lane.Closed.Task.IsCompleted)
          return;
        command = lane.Command;
        if (command.IsCompleted && lane.Interaction.PendingDialog is null)
          command = BeginCancelPointer(lane, gesture);
      }
      // A dialog can have come from outside the viewer lane. The next viewer input can
      // also claim the cleanup once the modal ends, so no input overtakes the reset.
      await Task.WhenAny(command.IsCompleted ? Task.Delay(ActivityInterval) : command, gesture.Done.Task, lane.Closed.Task);
    }
  }

  // Caller holds the gate and owns an idle page lane.
  private Task BeginCancelPointer(PageInput lane, PointerGesture gesture) {
    Task command = lane.Command = ResetPointerAsync(lane, gesture);
    ObserveFailure(command);
    return command;
  }

  private async Task ResetPointerAsync(PageInput lane, PointerGesture gesture) {
    await Task.Yield();
    if (lane.Page.IsClosed || lane.Interaction.PendingDialog is not null)
      return;
    await QuietlyAsync(() => gesture.Session.SendAsync("Input.cancelDragging"));
    if (lane.Interaction.PendingDialog is not null)
      return;
    // Blink treats an unpressed move as release outside the page: it drops the mouse
    // button/drag state and pointer capture without synthesizing a mouseup or a click.
    await QuietlyAsync(() => BrowserViewerCommands.MouseAsync(gesture.Session, "mouseMoved", "none", 0, 0, gesture.X, gesture.Y));
    EndPointer(lane, gesture);
  }

  private void EndPointer(PageInput lane, PointerGesture gesture) {
    lock (gate) {
      lane.Pointer = null;
      gesture.Done.TrySetResult();
    }
  }

  private async Task RestartAfterResizeAsync(PageStream stream) {
    if (await stream.Starting is not { } devTools)
      return;
    Task<bool> restarting;
    lock (gate) {
      if (stream.Closed || stream.Retiring is not null || stream.RestartFailed)
        return;
      // Chromium can keep scaling damage to the old capture surface after a viewport
      // change. Restart on the same session, in the lane that orders viewer inputs.
      restarting = stream.Restarting = RestartScreencastAsync(stream, devTools);
    }
    if (!await restarting) {
      lock (gate) {
        stream.RestartFailed = true;
        foreach (Viewer viewer in stream.Viewers)
          viewer.End(BrowserTimedOut);
      }
    }
  }

  private async Task<bool> RestartScreencastAsync(PageStream stream, ICDPSession devTools) {
    await Task.Yield();
    if (!await TryCdpAsync(() => devTools.SendAsync("Page.stopScreencast")))
      return false;
    lock (gate) {
      if (stream.Closed || stream.Retiring is not null)
        return true;
    }
    return await TryCdpAsync(() => StartScreencastAsync(devTools));
  }

  private async Task<bool> TryCdpAsync(Func<Task> issue) {
    try {
      Task command = issue();
      ObserveFailure(command);
      await command.WaitAsync(PlaywrightTimeout, clock);
      return true;
    } catch (Exception error) when (error is TimeoutException || IsBrowserFailure(error)) {
      return false;
    }
  }

  private async Task RenewWhileWatchingAsync(BrowserHost host, Guid ownerId, Guid pageId, CancellationToken cancellation) {
    using var timer = new PeriodicTimer(ActivityInterval, clock);
    try {
      do {
        host.Touch(ownerId, pageId);
      } while (await timer.WaitForNextTickAsync(cancellation));
    } catch (OperationCanceledException) when (cancellation.IsCancellationRequested) {
      // The viewer is gone.
    } catch (ObjectDisposedException) {
      // The host is shutting down and closing every page.
    }
  }

  private static async Task CloseQuietlyAsync(WebSocket socket, CloseReason reason) {
    if (socket.State is not (WebSocketState.Open or WebSocketState.CloseReceived))
      return;
    using var timeout = new CancellationTokenSource(CloseTimeout);
    try {
      await socket.CloseOutputAsync(reason.Status, reason.Description, timeout.Token);
    } catch (Exception error) when (error is WebSocketException or OperationCanceledException) {
      // The viewer is already gone.
    }
  }

  private static async Task QuietlyAsync(Func<Task> action) {
    try {
      await action();
    } catch (Exception error) when (IsBrowserFailure(error)) {
      // The page or its browser may already be gone.
    }
  }

  private static bool IsBrowserFailure(Exception error) => error is PlaywrightException or InvalidOperationException;

  private static void ObserveFailure(Task work) => _ = work.ContinueWith(task => { _ = task.Exception; }, CancellationToken.None,
      TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

  private sealed record CloseReason(WebSocketCloseStatus Status, string Description);

  private sealed class PageInput {
    private TaskCompletionSource dialogOpened = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public PageInput(IPage page) {
      Page = page;
      Interaction = BrowserInteraction.For(page);
      page.Dialog += OnDialog;
      page.Close += (_, _) => Closed.TrySetResult();
    }

    public IPage Page { get; }
    public BrowserInteraction Interaction { get; }
    public PointerGesture? Pointer { get; set; }
    public ICDPSession? PointerSession { get; set; }
    public TaskCompletionSource Closed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public ICDPSession? ParkedSession { get; set; }
    public Task Command { get; set; } = Task.CompletedTask;
    public Task RestoringViewport { get; set; } = Task.CompletedTask;
    public bool NeedsViewportRestore { get; set; }
    public bool WaitingToRestore { get; set; }
    public int PendingFrameAcks { get; set; }
    public Task DialogOpened => Volatile.Read(ref dialogOpened).Task;

    private void OnDialog(object? sender, IDialog dialog) =>
        Interlocked.Exchange(ref dialogOpened, new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
  }

  private sealed class PageStream(BrowserPage<IPage> page, PageInput input) {
    public BrowserPage<IPage> Page { get; } = page;
    public List<Viewer> Viewers { get; } = [];
    public PageInput Input { get; } = input;
    public EventHandler<IPage>? CloseHandler { get; set; }
    public Action? UnsubscribeFrames { get; set; }
    public Task LastResize { get; set; } = Task.CompletedTask;
    public Task Aligning { get; set; } = Task.CompletedTask;
    public bool AlignmentQueued { get; set; }
    public Task<bool> Restarting { get; set; } = Task.FromResult(true);
    public bool RestartFailed { get; set; }
    public Task<ICDPSession?> Starting { get; set; } = null!;
    public TaskCompletionSource? Retiring { get; set; }
    public CancellationTokenSource? FirstFrameEnd { get; set; }
    public byte[]? Latest { get; set; }
    public bool Closed { get; set; }
    public bool Resized { get; set; }
  }

  private sealed class PointerGesture(Task ownerDeparted, ICDPSession session, Task dialog, float x, float y) {
    public Task OwnerDeparted { get; } = ownerDeparted;
    public ICDPSession Session { get; } = session;
    public Task Dialog { get; } = dialog;
    public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public bool Abandoned => Dialog.IsCompleted || OwnerDeparted.IsCompleted;
    public float X { get; set; } = x;
    public float Y { get; set; } = y;
  }

  private sealed class Viewer {
    private readonly Channel<byte[]> frames = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(1) {
      FullMode = BoundedChannelFullMode.DropOldest,
      SingleReader = true
    });
    private readonly Channel<byte[]> replies = Channel.CreateBounded<byte[]>(MaxPendingReplies);
    private readonly Channel<bool> outgoing = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) {
      FullMode = BoundedChannelFullMode.DropWrite,
      SingleReader = true
    });
    public TaskCompletionSource<CloseReason> Ended { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Departed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public BrowserViewerAudio Audio { get; }

    public Viewer(BrowserViewerStreams streams, IPage page) {
      Audio = new(page, streams.listenForAudio, () => outgoing.Writer.TryWrite(true));
    }

    public void PublishFrame(byte[] jpeg) {
      frames.Writer.TryWrite(jpeg);
      outgoing.Writer.TryWrite(true);
    }

    public bool TryReplyToCopy(int requestId, string? text) {
      byte[] reply = JsonSerializer.SerializeToUtf8Bytes(new { type = "copy", requestId, text });
      if (replies.Writer.TryWrite(reply)) {
        outgoing.Writer.TryWrite(true);
        return true;
      }
      End(new(WebSocketCloseStatus.PolicyViolation, "Too many browser replies are pending."));
      return false;
    }

    public async IAsyncEnumerable<(byte[], WebSocketMessageType)> ReadOutgoingAsync([EnumeratorCancellation] CancellationToken cancellation) {
      await foreach (bool ready in outgoing.Reader.ReadAllAsync(cancellation)) {
        if (replies.Reader.TryRead(out byte[]? reply))
          yield return (reply, WebSocketMessageType.Text);
        // Drain a bounded burst after a slow frame, without starving the next picture.
        for (int i = 0; i < BrowserViewerAudio.MaxPackets && Audio.TakePacket() is { } audio; i++)
          yield return audio;
        if (frames.Reader.TryRead(out byte[]? frame))
          yield return (frame, WebSocketMessageType.Binary);
        if (replies.Reader.TryPeek(out _) || frames.Reader.TryPeek(out _))
          outgoing.Writer.TryWrite(ready);
      }
    }

    public void End(CloseReason reason) => Ended.TrySetResult(reason);
  }

  private sealed class ViewerInputs {
    private readonly Lock gate = new();
    private readonly Channel<PendingInput> pending = Channel.CreateBounded<PendingInput>(new BoundedChannelOptions(MaxPendingInputs) {
      SingleReader = true,
      SingleWriter = true
    });
    private PendingInput? last;

    public bool TryWrite(QueuedBrowserViewerInput queued) {
      lock (gate) {
        // Only merge adjacent, unread samples. Never cross a command or modal boundary.
        if (last is { } tail && tail.Queued.DialogOpened == queued.DialogOpened
            && tail.Queued.Input.Coalesce(queued.Input) is { } merged) {
          tail.Queued = new(merged, queued.DialogOpened);
          return true;
        }
        var next = new PendingInput(queued);
        if (!pending.Writer.TryWrite(next))
          return false;
        last = next;
        return true;
      }
    }

    public void Complete() => pending.Writer.TryComplete();

    public async IAsyncEnumerable<QueuedBrowserViewerInput> ReadAllAsync([EnumeratorCancellation] CancellationToken cancellation) {
      await foreach (PendingInput value in pending.Reader.ReadAllAsync(cancellation)) {
        QueuedBrowserViewerInput queued;
        lock (gate) {
          if (last == value)
            last = null;
          queued = value.Queued;
        }
        yield return queued;
      }
    }

    private sealed class PendingInput(QueuedBrowserViewerInput queued) {
      public QueuedBrowserViewerInput Queued { get; set; } = queued;
    }
  }
}

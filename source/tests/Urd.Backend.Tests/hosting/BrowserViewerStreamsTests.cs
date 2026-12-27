using System.Buffers.Binary;
using System.Globalization;
using System.Net.WebSockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Playwright;
using SkiaSharp;
using Urd.Backend.Tests.Support;
using Urd.Core.Tools;
using Urd.Server;
using Xunit;
using static Urd.Backend.Tests.Support.TestAsync;

namespace Urd.Backend.Tests.Hosting;

public sealed class BrowserViewerStreamsTests {
  private static readonly byte[] ScreenshotBytes = [1, 2, 3, 4];
  private static readonly TimeSpan FrameGrace = TimeSpan.FromMilliseconds(300);
  private static readonly TimeSpan ActivityInterval = TimeSpan.FromSeconds(1);

  [Fact]
  public async Task InvalidUnicodeClosesAsInvalidPayload() {
    await using var browser = new ViewerPage();
    using var socket = new ViewerSocket();
    using var end = new CancellationTokenSource(TestTimeout);
    Task watching = browser.WatchAsync(socket, end.Token);
    await browser.ExpectAsync("Page.startScreencast");
    socket.SendText("{\"type\":\"\\ud800\"}");
    await watching.WaitAsync(TestTimeout);
    Assert.Equal(WebSocketCloseStatus.InvalidPayloadData, socket.CloseStatus);
  }

  [Fact]
  public async Task WheelBurstsKeepTheViewerConnectedAndPreserveInputOrder() {
    await using var browser = new ViewerPage();
    var stalled = Signal();
    browser.OnInput = command => command == "ClickAsync" ? stalled.Task : Task.CompletedTask;
    using var socket = new ViewerSocket();
    using var end = new CancellationTokenSource();
    Task watching = browser.WatchAsync(socket, end.Token);
    try {
      await browser.ExpectAsync("Page.startScreencast");
      socket.SendText("""{"type":"click","x":1,"y":2}""");
      await browser.ExpectAsync("ClickAsync");
      for (int y = 1; y <= 200; y++)
        socket.SendText(JsonSerializer.Serialize(new { type = "wheel", x = 20, y, dx = -2, dy = 3 }));
      socket.SendText("""{"type":"text","text":"between"}""");
      socket.SendText("""{"type":"wheel","x":10,"y":30,"dx":8000,"dy":-6000}""");
      socket.SendText("""{"type":"wheel","x":10,"y":30,"dx":4000,"dy":-6000}""");
      await socket.DrainReceivedAsync();
      stalled.TrySetResult();
      await browser.ExpectAsync("MoveAsync:20,200");
      await browser.ExpectAsync("WheelAsync:-400,600");
      await browser.ExpectAsync("InsertTextAsync:between");
      await browser.ExpectAsync("MoveAsync:10,30");
      await browser.ExpectAsync("WheelAsync:10000,-10000");
    } finally {
      stalled.TrySetResult();
      await CancelAndDrainAsync(end, watching);
    }
  }

  [Fact]
  public async Task PointerMoveBurstsStayBoundedAndOnlyTheOwnerCanEndTheGesture() {
    await using var browser = new ViewerPage();
    var pressed = Signal();
    browser.OnCdp = command => command == "mousePressed:1" ? pressed.Task : Task.CompletedTask;
    using var first = new ViewerSocket();
    using var second = new ViewerSocket();
    using var end = new CancellationTokenSource();
    Task firstWatch = browser.WatchAsync(first, end.Token);
    Task secondWatch = browser.WatchAsync(second, end.Token);
    try {
      await browser.ExpectAsync("Page.startScreencast");
      first.SendText("""{"type":"pointer","phase":"down","x":1,"y":2}""");
      await browser.ExpectAsync("mousePressed:1");
      for (int x = 2; x <= 200; x++)
        first.SendText(JsonSerializer.Serialize(new { type = "pointer", phase = "move", x, y = 2 }));
      first.SendText("""{"type":"pointer","phase":"up","x":201,"y":2}""");
      await first.DrainReceivedAsync();
      pressed.TrySetResult();
      await browser.ExpectAsync("mouseMoved:200");
      await browser.ExpectAsync("mouseMoved:201");
      await browser.ExpectAsync("mouseReleased:201");

      first.SendText("""{"type":"pointer","phase":"down","x":2,"y":3}""");
      await browser.ExpectAsync("mousePressed:2");
      second.SendText("""{"type":"pointer","phase":"up","x":2,"y":3}""");
      second.SendText("""{"type":"pointer","phase":"cancel"}""");
      second.SendText("""{"type":"text","text":"second viewer"}""");
      await browser.ExpectAsync("InsertTextAsync:second viewer");
      first.CloseFromClient();
      await firstWatch.WaitAsync(TestTimeout);
      await browser.ExpectAsync("Input.cancelDragging");
      await browser.ExpectAsync("mouseMoved:2");
      Assert.Equal(WebSocketCloseStatus.NormalClosure, first.CloseStatus);

      second.SendText("""{"type":"pointer","phase":"down","x":3,"y":4}""");
      second.SendText("""{"type":"pointer","phase":"up","x":3,"y":4}""");
      await browser.ExpectAsync("mousePressed:3");
      await browser.ExpectAsync("mouseReleased:3");

      second.SendText("""{"type":"pointer","phase":"down","x":4,"y":5}""");
      second.SendText("""{"type":"resize","width":640,"height":480}""");
      second.SendText("""{"type":"pointer","phase":"up","x":4,"y":5}""");
      second.SendText("""{"type":"text","text":"after resize"}""");
      await browser.ExpectAsync("mousePressed:4");
      await browser.ExpectAsync("Input.cancelDragging");
      await browser.ExpectAsync("mouseMoved:4");
      await browser.ExpectResizeAsync("640x480");
      await browser.ExpectAsync("InsertTextAsync:after resize");
    } finally {
      pressed.TrySetResult();
      await CancelAndDrainAsync(end, firstWatch, secondWatch);
    }
  }

  [Fact]
  public async Task CopyRepliesAreCorrelatedAndOnlySentToTheRequester() {
    await using var browser = new ViewerPage();
    using var first = new ViewerSocket();
    using var second = new ViewerSocket();
    using var end = new CancellationTokenSource();
    Task firstWatch = browser.WatchAsync(first, end.Token);
    Task secondWatch = browser.WatchAsync(second, end.Token);
    try {
      await browser.ExpectAsync("Page.startScreencast");
      first.SendText("""{"type":"copy","requestId":2147483648}""");
      first.SendText("""{"type":"copy","requestId":42}""");
      await browser.ExpectAsync("Page.getFrameTree");
      using var receiving = new CancellationTokenSource(TestTimeout);
      string reply = await first.TextReplies.Reader.ReadAsync(receiving.Token);
      Assert.Equal("""{"type":"copy","requestId":42,"text":null}""", reply);
      await browser.ExpectNoCommandAsync();
      Assert.False(first.TextReplies.Reader.TryRead(out _));
      Assert.False(second.TextReplies.Reader.TryRead(out _));
    } finally {
      await CancelAndDrainAsync(end, firstWatch, secondWatch);
    }
  }

  [Fact]
  public async Task AudioFollowsTheLatestRequestWithoutBlockingInput() {
    var started = Channel.CreateUnbounded<AudioListener>();
    int attempts = 0;
    await using var browser = new ViewerPage(listen: async (_, receive, cancellation) => {
      var listener = new AudioListener(receive);
      started.Writer.TryWrite(listener);
      // Even a successful capture that arrives after cancellation must be released.
      if (++attempts == 1)
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellation).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
      return listener;
    }) { ScreenshotData = null };
    using var socket = new ViewerSocket();
    using var end = new CancellationTokenSource(TestTimeout);
    Task watching = browser.WatchAsync(socket, end.Token);
    try {
      await browser.ExpectAsync("Page.startScreencast");
      socket.SendText("""{"type":"audio","requestId":1,"enabled":true}""");
      AudioListener first = await started.Reader.ReadAsync(end.Token);
      socket.SendText("""{"type":"text","text":"independent input"}""");
      await browser.ExpectAsync("InsertTextAsync:independent input");

      socket.SendText("""{"type":"audio","requestId":2,"enabled":true}""");
      await first.Stopped.Task.WaitAsync(end.Token);
      AudioListener second = await started.Reader.ReadAsync(end.Token);
      // Invalid requests must neither start a new capture nor disable this one.
      socket.SendText("""{"type":"audio","requestId":0,"enabled":false}""");
      socket.SendText("""{"type":"audio","requestId":3,"enabled":"false"}""");
      await socket.DrainReceivedAsync();
      first.Send(1);
      second.Send(2);
      AssertPacket(await socket.Frames.Reader.ReadAsync(end.Token), 2, 2);

      socket.SendText("""{"type":"audio","requestId":3,"enabled":false}""");
      await second.Stopped.Task.WaitAsync(end.Token);
      second.Send(3);
      socket.SendText("""{"type":"audio","requestId":16909060,"enabled":true}""");
      AudioListener rejoined = await started.Reader.ReadAsync(end.Token);
      rejoined.Send(4);
      AssertPacket(await socket.Frames.Reader.ReadAsync(end.Token), 0x01020304, 4);
      Assert.False(socket.TextReplies.Reader.TryRead(out _));
      socket.CloseFromClient();
      await watching.WaitAsync(TestTimeout);
      Assert.True(rejoined.Stopped.Task.IsCompletedSuccessfully);
    } finally {
      await CancelAndDrainAsync(end, watching);
    }
  }

  [Fact]
  public async Task SlowViewerDropsOldAudioAndStillReceivesTheLatestPicture() {
    var started = new TaskCompletionSource<AudioListener>(TaskCreationOptions.RunContinuationsAsynchronously);
    await using var browser = new ViewerPage(listen: (_, receive, _) => {
      var listener = new AudioListener(receive);
      started.SetResult(listener);
      return Task.FromResult<IAsyncDisposable>(listener);
    }) { ScreenshotData = null };
    var held = Signal();
    using var socket = new ViewerSocket { OnSend = _ => held.Task };
    using var end = new CancellationTokenSource(TestTimeout);
    Task watching = browser.WatchAsync(socket, end.Token);
    try {
      await browser.ExpectAsync("Page.startScreencast");
      socket.SendText("""{"type":"audio","requestId":7,"enabled":true}""");
      AudioListener listener = await started.Task.WaitAsync(end.Token);
      browser.EmitFrame(1, Convert.ToBase64String(ScreenshotBytes));
      await browser.ExpectAsync("Page.screencastFrameAck");
      Assert.Equal(ScreenshotBytes, await socket.Frames.Reader.ReadAsync(end.Token));
      for (byte i = 1; i <= 30; i++)
        listener.Send(i);
      browser.EmitFrame(2, Convert.ToBase64String(ScreenshotBytes));
      await browser.ExpectAsync("Page.screencastFrameAck");
      held.TrySetResult();
      for (byte i = 28; i <= 30; i++)
        AssertPacket(await socket.Frames.Reader.ReadAsync(end.Token), 7, i);
      Assert.Equal(ScreenshotBytes, await socket.Frames.Reader.ReadAsync(end.Token));
      listener.Receive(null);
      await listener.Stopped.Task.WaitAsync(end.Token);
      using JsonDocument failed = JsonDocument.Parse(await socket.TextReplies.Reader.ReadAsync(end.Token));
      Assert.True(failed.RootElement.GetProperty("error").GetBoolean());
      Assert.Equal(7, failed.RootElement.GetProperty("requestId").GetInt32());
    } finally {
      held.TrySetResult();
      await CancelAndDrainAsync(end, watching);
    }
  }

  private static void AssertPacket(byte[] packet, int requestId, byte value) {
    Assert.Equal(965, packet.Length);
    Assert.Equal((byte)'A', packet[0]);
    Assert.Equal(requestId, BinaryPrimitives.ReadInt32LittleEndian(packet.AsSpan(1)));
    Assert.False(packet.AsSpan(5).ContainsAnyExcept(value));
  }

  private sealed class AudioListener(Action<byte[]?> receive) : IAsyncDisposable {
    public TaskCompletionSource Stopped { get; } = Signal();
    public Action<byte[]?> Receive { get; } = receive;

    public void Send(byte value) {
      var samples = new byte[960];
      Array.Fill(samples, value);
      Receive(samples);
    }

    public ValueTask DisposeAsync() {
      Stopped.SetResult();
      return ValueTask.CompletedTask;
    }
  }

  [Fact]
  public async Task AudioFailureDoesNotBreakViewerInputOrJpegFrames() {
    await using var browser = new ViewerPage(listen: (_, _, _) => throw new InvalidOperationException("audio unavailable"));
    using var socket = new ViewerSocket();
    using var end = new CancellationTokenSource();
    using var deadline = new CancellationTokenSource(TestTimeout);
    Task watching = browser.WatchAsync(socket, end.Token);
    try {
      await browser.ExpectAsync("Page.startScreencast");
      socket.SendText("""{"type":"audio","requestId":9,"enabled":true}""");
      using JsonDocument failed = JsonDocument.Parse(await socket.TextReplies.Reader.ReadAsync(deadline.Token));
      Assert.Equal(9, failed.RootElement.GetProperty("requestId").GetInt32());
      Assert.True(failed.RootElement.GetProperty("error").GetBoolean());

      browser.EmitFrame(17, Convert.ToBase64String(ScreenshotBytes));
      Assert.Equal(ScreenshotBytes, await socket.Frames.Reader.ReadAsync(deadline.Token));
      await browser.ExpectAsync("Page.screencastFrameAck");
      socket.SendText("""{"type":"text","text":"still responsive"}""");
      await browser.ExpectAsync("InsertTextAsync:still responsive");
      socket.CloseFromClient();
      await watching.WaitAsync(TestTimeout);
    } finally {
      await CancelAndDrainAsync(end, watching);
    }
  }

  [Fact]
  public async Task DialogAbandonsTheHeldPointerBeforeInputResumes() {
    await using var browser = new ViewerPage();
    var dialogOpened = Signal();
    var pressed = Signal();
    browser.OnCdp = command => {
      if (command != "mousePressed:1")
        return Task.CompletedTask;
      browser.OpenDialog();
      dialogOpened.TrySetResult();
      return pressed.Task;
    };
    using var socket = new ViewerSocket();
    using var end = new CancellationTokenSource();
    Task watching = browser.WatchAsync(socket, end.Token);
    try {
      await browser.ExpectAsync("Page.startScreencast");
      socket.SendText("""{"type":"pointer","phase":"down","x":1,"y":2}""");
      await browser.ExpectAsync("mousePressed:1");
      await dialogOpened.Task.WaitAsync(TestTimeout);
      socket.SendText("""{"type":"pointer","phase":"up","x":1,"y":2}""");
      await socket.DrainReceivedAsync();
      await browser.ExpectNoCommandAsync();
      Assert.True(await browser.Interaction.RespondDialogAsync(accept: true, promptText: null));
      socket.SendText("""{"type":"text","text":"after dialog"}""");
      await socket.DrainReceivedAsync();
      await browser.ExpectNoCommandAsync();
      pressed.TrySetResult();
      await browser.ExpectAsync("Input.cancelDragging");
      await browser.ExpectAsync("mouseMoved:1");
      await browser.ExpectAsync("InsertTextAsync:after dialog");
    } finally {
      pressed.TrySetResult();
      await browser.Interaction.RespondDialogAsync(accept: true, promptText: null);
      await CancelAndDrainAsync(end, watching);
    }
  }

  [Fact]
  public async Task CopyRepliesDoNotAccumulateBehindAStalledSend() {
    await using var browser = new ViewerPage();
    var sent = Signal();
    using var socket = new ViewerSocket { OnSend = type => type == WebSocketMessageType.Text ? sent.Task : Task.CompletedTask };
    using var end = new CancellationTokenSource();
    Task watching = browser.WatchAsync(socket, end.Token);
    try {
      await browser.ExpectAsync("Page.startScreencast");
      browser.OpenDialog();
      socket.SendText("""{"type":"copy","requestId":1}""");
      using var receiving = new CancellationTokenSource(TestTimeout);
      await socket.TextReplies.Reader.ReadAsync(receiving.Token);
      for (int i = 2; i <= 12; i++)
        socket.SendText(JsonSerializer.Serialize(new { type = "copy", requestId = i }));
      await browser.ExpectAsync("Page.stopScreencast");
      sent.TrySetResult();
      await socket.ServerClosing.Task.WaitAsync(TestTimeout);
      Assert.Equal(WebSocketCloseStatus.PolicyViolation, socket.CloseStatus);
    } finally {
      sent.TrySetResult();
      await browser.Interaction.RespondDialogAsync(accept: true, promptText: null);
      await CancelAndDrainAsync(end, watching);
    }
  }

  [Fact]
  public async Task ViewerReopensWhileDialogStillBlocksInput() {
    await using var browser = new ViewerPage();
    var stalled = Signal();
    browser.OnInput = command => {
      if (command != "ClickAsync")
        return Task.CompletedTask;
      browser.OpenDialog();
      return stalled.Task;
    };
    using var first = new ViewerSocket();
    using var second = new ViewerSocket();
    using var end = new CancellationTokenSource();
    Task firstWatch = browser.WatchAsync(first, end.Token);
    Task secondWatch = Task.CompletedTask;
    try {
      await browser.ExpectAsync("Page.startScreencast");
      first.SendText("{\"type\":\"resize\",\"width\":640,\"height\":480}");
      await browser.ExpectResizeAsync("640x480");
      first.SendText("{\"type\":\"click\",\"x\":1,\"y\":2}");
      await browser.ExpectAsync("ClickAsync");
      Assert.NotNull(browser.Interaction.PendingDialog);
      first.CloseFromClient();
      await firstWatch.WaitAsync(TestTimeout);
      Assert.Equal(WebSocketCloseStatus.NormalClosure, first.CloseStatus);

      secondWatch = browser.WatchAsync(second, end.Token);
      await browser.ExpectAsync("Page.stopScreencast");
      await browser.ExpectAsync("Page.startScreencast");
      Assert.Equal(1, browser.SessionCount);
      Assert.False(stalled.Task.IsCompleted);

      // More than the input queue can hold: these must be dropped, not retained for replay.
      for (int i = 0; i < 80; i++)
        second.SendText("{\"type\":\"text\",\"text\":\"drop me\"}");
      second.SendText("{\"type\":\"resize\",\"width\":800,\"height\":600}");
      await second.DrainReceivedAsync();
      Assert.True(await browser.Interaction.RespondDialogAsync(accept: true, promptText: null));
      second.SendText("{\"type\":\"text\",\"text\":\"after dialog\"}");
      await second.DrainReceivedAsync();
      await browser.ExpectNoCommandAsync();
      stalled.TrySetResult();
      await browser.ExpectAsync("InsertTextAsync:after dialog");
      await browser.ExpectNoCommandAsync();
      second.CloseFromClient();
      await secondWatch.WaitAsync(TestTimeout);
      Assert.Equal(WebSocketCloseStatus.NormalClosure, second.CloseStatus);
      await browser.ExpectAsync("Page.stopScreencast");
      await browser.ExpectAsync("DetachAsync");
      await browser.ExpectAsync("1280x800");
    } finally {
      stalled.TrySetResult();
      await CancelAndDrainAsync(end, firstWatch, secondWatch);
    }
  }

  [Fact]
  public async Task CroppedFramesAreAcknowledgedButNotSharedAndResizeWaitsForRepair() {
    static string Jpeg(int height) {
      using var bitmap = new SKBitmap(1280, height);
      using var image = SKImage.FromBitmap(bitmap);
      using var encoded = image.Encode(SKEncodedImageFormat.Jpeg, 70);
      return Convert.ToBase64String(encoded.AsSpan());
    }
    string cropped = Jpeg(713);
    await using var browser = new ViewerPage { Viewport = new() { Width = 1280, Height = 1362 } };
    var repair = Signal();
    using var first = new ViewerSocket();
    using var second = new ViewerSocket();
    using var end = new CancellationTokenSource(TestTimeout);
    Task firstWatch = browser.WatchAsync(first, end.Token);
    Task secondWatch = Task.CompletedTask;
    try {
      await browser.ExpectAsync("Emulation.setVisibleSize:1280x1362");
      await browser.ExpectAsync("Page.startScreencast");
      browser.EmitFrame(1, Jpeg(1362), height: 1362);
      await browser.ExpectAsync("Page.screencastFrameAck");
      byte[] full = await first.Frames.Reader.ReadAsync(end.Token);
      browser.OnCdp = command => command == "Emulation.setVisibleSize:1280x1362" ? repair.Task : Task.CompletedTask;
      browser.EmitFrame(1, cropped, height: 713);
      await browser.ExpectAsync("Page.screencastFrameAck");
      await browser.ExpectAsync("Emulation.setVisibleSize:1280x1362");
      browser.EmitFrame(1, cropped, height: 713);
      await browser.ExpectAsync("Page.screencastFrameAck");
      // Chromium can update the metadata a frame before the bitmap catches up.
      browser.EmitFrame(1, cropped, height: 1362);
      await browser.ExpectAsync("Page.screencastFrameAck");
      secondWatch = browser.WatchAsync(second, end.Token);
      Assert.Equal(full, await second.Frames.Reader.ReadAsync(end.Token));
      Assert.False(first.Frames.Reader.TryRead(out _));
      second.SendText("""{"type":"resize","width":640,"height":480}""");
      await second.DrainReceivedAsync();
      await browser.ExpectNoCommandAsync();
      repair.TrySetResult();
      await browser.ExpectResizeAsync("640x480");
    } finally {
      repair.TrySetResult();
      await CancelAndDrainAsync(end, firstWatch, secondWatch);
    }
  }

  [Fact]
  public async Task ClosingAnotherTabRepairsAQuietSurfaceAfterResizeAndBeforeRestore() {
    await using var browser = new ViewerPage { Viewport = new() { Width = 1280, Height = 800 } };
    var resize = Signal();
    var repair = Signal();
    var followUp = Signal();
    browser.OnInput = command => command == "640x480" ? resize.Task : Task.CompletedTask;
    browser.OnCdp = command => command == "Emulation.setVisibleSize:640x480" ? repair.Task : Task.CompletedTask;
    using var socket = new ViewerSocket();
    using var end = new CancellationTokenSource(TestTimeout);
    Task watching = browser.WatchAsync(socket, end.Token);
    try {
      await browser.ExpectAsync("Emulation.setVisibleSize:1280x800");
      await browser.ExpectAsync("Page.startScreencast");
      socket.SendText("""{"type":"resize","width":640,"height":480}""");
      await browser.ExpectAsync("640x480");
      browser.CloseOtherTab();
      await browser.ExpectNoCommandAsync();
      browser.Viewport = new() { Width = 640, Height = 480 };
      resize.TrySetResult();
      await browser.ExpectAsync("Page.stopScreencast");
      await browser.ExpectAsync("Page.startScreencast");
      await browser.ExpectAsync("Emulation.setVisibleSize:640x480");
      browser.OnCdp = command => command == "Emulation.setVisibleSize:640x480" ? followUp.Task : Task.CompletedTask;
      browser.CloseOtherTab();
      browser.CloseOtherTab();
      await browser.ExpectNoCommandAsync();
      repair.TrySetResult();
      await browser.ExpectAsync("Emulation.setVisibleSize:640x480");
      socket.CloseFromClient();
      await watching.WaitAsync(TestTimeout);
      await browser.ExpectAsync("Page.stopScreencast");
      await browser.ExpectNoCommandAsync();
      followUp.TrySetResult();
      await browser.ExpectAsync("DetachAsync");
      await browser.ExpectAsync("1280x800");
    } finally {
      resize.TrySetResult();
      repair.TrySetResult();
      followUp.TrySetResult();
      await CancelAndDrainAsync(end, watching);
    }
  }

  [Fact]
  public async Task ClosingTheViewedTabReleasesBothSubscriptions() {
    await using var browser = new ViewerPage();
    using var socket = new ViewerSocket();
    using var end = new CancellationTokenSource(TestTimeout);
    Task watching = browser.WatchAsync(socket, end.Token);
    await browser.ExpectAsync("Page.startScreencast");
    browser.CloseViewedTab();
    await socket.ServerClosing.Task.WaitAsync(TestTimeout);
    socket.CloseFromClient();
    await watching.WaitAsync(TestTimeout);
    Assert.Equal(WebSocketCloseStatus.NormalClosure, socket.CloseStatus);
    await WaitUntilAsync(() => !browser.HasSubscriptions);
  }

  [Fact]
  public async Task RetirementWaitsForResizeBeforeRestoringAndStartingAgain() {
    await using var browser = new ViewerPage();
    var resize = Signal();
    browser.OnInput = command => command == "640x480" ? resize.Task : Task.CompletedTask;
    using var first = new ViewerSocket();
    using var second = new ViewerSocket();
    using var end = new CancellationTokenSource();
    Task firstWatch = browser.WatchAsync(first, end.Token);
    Task secondWatch = Task.CompletedTask;
    try {
      await browser.ExpectAsync("Page.startScreencast");
      first.SendText("{\"type\":\"resize\",\"width\":640,\"height\":480}");
      await browser.ExpectAsync("640x480");
      first.CloseFromClient();
      await firstWatch.WaitAsync(TestTimeout);
      await browser.ExpectAsync("Page.stopScreencast");

      secondWatch = browser.WatchAsync(second, end.Token);
      await browser.ExpectNoCommandAsync();
      resize.TrySetResult();
      await browser.ExpectAsync("DetachAsync");
      await browser.ExpectAsync("1280x800");
      await browser.ExpectAsync("Page.startScreencast");
    } finally {
      resize.TrySetResult();
      await CancelAndDrainAsync(end, firstWatch, secondWatch);
    }
  }

  [Theory]
  [InlineData("Page.stopScreencast", false)]
  [InlineData("Page.startScreencast", false)]
  [InlineData("Page.startScreencast", true)]
  public async Task RetirementHandlesAnInFlightRestart(string heldCommand, bool timeOut) {
    var clock = new ManualProviderClock();
    await using var browser = new ViewerPage(clock: timeOut ? clock : null);
    var held = Signal();
    using var first = new ViewerSocket();
    using var second = new ViewerSocket();
    using var end = new CancellationTokenSource();
    Task firstWatch = browser.WatchAsync(first, end.Token);
    Task secondWatch = Task.CompletedTask;
    try {
      await browser.ExpectAsync("Page.startScreencast");
      int heldCalls = 0;
      browser.OnCdp = command => command == heldCommand && Interlocked.Increment(ref heldCalls) == 1
          ? held.Task : Task.CompletedTask;
      first.SendText("{\"type\":\"resize\",\"width\":640,\"height\":480}");
      await browser.ExpectAsync("640x480");
      await browser.ExpectAsync("Page.stopScreencast");
      if (heldCommand == "Page.startScreencast")
        await browser.ExpectAsync("Page.startScreencast");
      else
        browser.OpenDialog();
      if (timeOut) {
        Assert.Equal(TimeSpan.FromSeconds(10), await clock.NextDelayAsync(atLeast: TimeSpan.FromSeconds(10)));
        clock.Advance(TimeSpan.FromSeconds(10));
        await first.ServerClosing.Task.WaitAsync(TestTimeout);
        Assert.Equal(WebSocketCloseStatus.InternalServerError, first.CloseStatus);
        first.CloseFromClient();
        await firstWatch.WaitAsync(TestTimeout);
        // The timed-out start can't leave the page waiting to retire or be reused.
        await browser.ExpectAsync("DetachAsync");
        await browser.ExpectAsync("1280x800");
      } else {
        first.CloseFromClient();
        await firstWatch.WaitAsync(TestTimeout);
        await browser.ExpectNoCommandAsync();
        held.TrySetResult();
        await browser.ExpectAsync("Page.stopScreencast");
        if (heldCommand == "Page.startScreencast") {
          await browser.ExpectAsync("DetachAsync");
          await browser.ExpectAsync("1280x800");
        }
      }
      secondWatch = browser.WatchAsync(second, end.Token);
      await browser.ExpectAsync("Page.startScreencast");
      Assert.Equal(heldCommand == "Page.stopScreencast" ? 1 : 2, browser.SessionCount);
      held.TrySetResult();
      second.CloseFromClient();
      await secondWatch.WaitAsync(TestTimeout);
      await browser.ExpectAsync("Page.stopScreencast");
    } finally {
      held.TrySetResult();
      await browser.Interaction.RespondDialogAsync(accept: true, promptText: null);
      await CancelAndDrainAsync(end, firstWatch, secondWatch);
    }
  }

  [Fact]
  public async Task ReopenWaitsForAnIssuedDeferredRestore() {
    await using var browser = new ViewerPage();
    var click = Signal();
    var restore = Signal();
    browser.OnInput = command => {
      if (command == "1280x800")
        return restore.Task;
      if (command != "ClickAsync")
        return Task.CompletedTask;
      browser.OpenDialog();
      return click.Task;
    };
    using var first = new ViewerSocket();
    using var second = new ViewerSocket();
    using var third = new ViewerSocket();
    using var end = new CancellationTokenSource();
    Task firstWatch = browser.WatchAsync(first, end.Token);
    Task secondWatch = Task.CompletedTask;
    Task thirdWatch = Task.CompletedTask;
    try {
      await browser.ExpectAsync("Page.startScreencast");
      first.SendText("{\"type\":\"resize\",\"width\":640,\"height\":480}");
      await browser.ExpectResizeAsync("640x480");
      first.SendText("{\"type\":\"click\",\"x\":1,\"y\":2}");
      await browser.ExpectAsync("ClickAsync");
      first.CloseFromClient();
      await firstWatch.WaitAsync(TestTimeout);
      await browser.ExpectAsync("Page.stopScreencast");

      // A second generation confirms the first retired without restoring. Close it
      // without resizing so the pending restore is still owed by the page.
      secondWatch = browser.WatchAsync(second, end.Token);
      await browser.ExpectAsync("Page.startScreencast");
      second.CloseFromClient();
      await secondWatch.WaitAsync(TestTimeout);
      await browser.ExpectAsync("Page.stopScreencast");
      Assert.True(await browser.Interaction.RespondDialogAsync(accept: true, promptText: null));
      click.TrySetResult();
      await browser.ExpectAsync("1280x800");

      thirdWatch = browser.WatchAsync(third, end.Token);
      third.SendText("{\"type\":\"resize\",\"width\":800,\"height\":600}");
      await third.DrainReceivedAsync();
      await browser.ExpectNoCommandAsync();
      restore.TrySetResult();
      await browser.ExpectAsync("Page.startScreencast");
      await browser.ExpectResizeAsync("800x600");
    } finally {
      click.TrySetResult();
      restore.TrySetResult();
      await CancelAndDrainAsync(end, firstWatch, secondWatch, thirdWatch);
    }
  }

  [Fact]
  public async Task FinalCloseDefersRestoreForADialogWithoutAViewerCommand() {
    var clock = new ManualProviderClock();
    await using var browser = new ViewerPage(clock: clock);
    using var socket = new ViewerSocket();
    using var end = new CancellationTokenSource();
    Task watching = browser.WatchAsync(socket, end.Token);
    try {
      await browser.ExpectAsync("Page.startScreencast");
      socket.SendText("{\"type\":\"resize\",\"width\":640,\"height\":480}");
      await browser.ExpectResizeAsync("640x480");
      browser.OpenDialog();
      socket.CloseFromClient();
      await watching.WaitAsync(TestTimeout);
      await browser.ExpectAsync("Page.stopScreencast");
      Assert.Equal(ActivityInterval, await clock.NextDelayAsync(atLeast: ActivityInterval));
      await browser.ExpectNoCommandAsync();
      Assert.True(await browser.Interaction.RespondDialogAsync(accept: true, promptText: null));
      clock.Advance(ActivityInterval);
      await browser.ExpectAsync("1280x800");
    } finally {
      await browser.Interaction.RespondDialogAsync(accept: true, promptText: null);
      await CancelAndDrainAsync(end, watching);
    }
  }

  [Fact]
  public async Task IdleViewerContinuesTouchingItsPageUntilClose() {
    var clock = new ManualProviderClock();
    await using var browser = new ViewerPage(clock: clock);
    using var socket = new ViewerSocket();
    using var end = new CancellationTokenSource();
    Task watching = browser.WatchAsync(socket, end.Token);
    try {
      await browser.ExpectAsync("Page.startScreencast");
      socket.SendText("{\"type\":\"text\",\"text\":\"ready\"}");
      await browser.ExpectAsync("InsertTextAsync:ready");
      BrowserPage<IPage> other = browser.Host.Pages.Register(browser.Page.OwnerId, Proxy<IPage>((_, _) => null)).Page;

      // Register makes the other page most recent. With no more input the active
      // viewer must still move its own page back to most recent.
      using var timeout = new CancellationTokenSource(TestTimeout);
      for (int i = 0; i < 2; i++) {
        Assert.True(browser.Host.Pages.Touch(other.OwnerId, other.Id));
        Assert.Equal(ActivityInterval, await clock.NextDelayAsync(atLeast: ActivityInterval));
        clock.Advance(ActivityInterval);
        while (browser.Host.Pages.List(other.OwnerId)[^1] != browser.Page)
          await Task.Delay(TimeSpan.FromMilliseconds(5), timeout.Token);
      }

      socket.CloseFromClient();
      await watching.WaitAsync(TestTimeout);
      Assert.True(browser.Host.Pages.Touch(other.OwnerId, other.Id));
      Assert.Equal(0, clock.PendingTimers);
      clock.Advance(ActivityInterval);
      Assert.Equal(other, browser.Host.Pages.List(other.OwnerId)[^1]);
    } finally {
      await CancelAndDrainAsync(end, watching);
    }
  }

  [Fact]
  public async Task StalledScreencastAcknowledgementsAreBounded() {
    await using var browser = new ViewerPage();
    var stalled = Signal();
    int acknowledgements = 0;
    browser.OnCdp = async command => {
      if (command != "Page.screencastFrameAck")
        return;
      Interlocked.Increment(ref acknowledgements);
      await stalled.Task;
    };
    using var socket = new ViewerSocket();
    using var end = new CancellationTokenSource();
    Task watching = browser.WatchAsync(socket, end.Token);
    try {
      await browser.ExpectAsync("Page.startScreencast");
      for (int i = 0; i < 100; i++)
        browser.EmitFrame(i);
      Assert.InRange(Volatile.Read(ref acknowledgements), 1, 16);
      await socket.ServerClosing.Task.WaitAsync(TestTimeout);
      Assert.Equal(WebSocketCloseStatus.InternalServerError, socket.CloseStatus);
    } finally {
      stalled.TrySetResult();
      await CancelAndDrainAsync(end, watching);
    }
  }

  [Fact]
  public async Task QuietPageReceivesExactlyOneInitialFrame() {
    var clock = new ManualProviderClock();
    await using var browser = new ViewerPage(recordScreenshots: true, clock: clock);
    using var socket = new ViewerSocket();
    using var end = new CancellationTokenSource();
    Task watching = browser.WatchAsync(socket, end.Token);
    try {
      await browser.ExpectAsync("Page.startScreencast");
      // No compositor event: the stream stays empty until the bounded initial shot.
      Assert.Equal(FrameGrace, await clock.NextDelayAsync(atMost: FrameGrace));
      clock.Advance(FrameGrace - TimeSpan.FromMilliseconds(1));
      Assert.False(socket.Frames.Reader.TryRead(out _));
      clock.Advance(TimeSpan.FromMilliseconds(1));
      await browser.ExpectAsync("Page.captureScreenshot");
      using var frameArrived = new CancellationTokenSource(TestTimeout);
      Assert.Equal(ScreenshotBytes, await socket.Frames.Reader.ReadAsync(frameArrived.Token));
      // One shot only: a still quiet page is never polled for more.
      clock.Advance(FrameGrace);
      await browser.ExpectNoCommandAsync();
      Assert.False(socket.Frames.Reader.TryRead(out _));
    } finally {
      await CancelAndDrainAsync(end, watching);
    }
  }

  [Fact]
  public async Task CompositorFrameSuppressesTheInitialShot() {
    var clock = new ManualProviderClock();
    await using var browser = new ViewerPage(recordScreenshots: true, clock: clock);
    using var socket = new ViewerSocket();
    using var end = new CancellationTokenSource();
    Task watching = browser.WatchAsync(socket, end.Token);
    try {
      await browser.ExpectAsync("Page.startScreencast");
      Assert.Equal(FrameGrace, await clock.NextDelayAsync(atMost: FrameGrace));
      browser.EmitFrame(7, Convert.ToBase64String([4, 5, 6]));
      using var frameArrived = new CancellationTokenSource(TestTimeout);
      Assert.Equal(new byte[] { 4, 5, 6 }, await socket.Frames.Reader.ReadAsync(frameArrived.Token));
      await browser.ExpectAsync("Page.screencastFrameAck");
      // The one-shot window passes: the real frame already seeded the stream.
      clock.Advance(FrameGrace);
      await browser.ExpectNoCommandAsync();
      Assert.False(socket.Frames.Reader.TryRead(out _));
    } finally {
      await CancelAndDrainAsync(end, watching);
    }
  }

  [Fact]
  public async Task InitialShotDoesNotPublishOverACompositorFrame() {
    var clock = new ManualProviderClock();
    await using var browser = new ViewerPage(recordScreenshots: true, clock: clock);
    var held = Signal();
    browser.OnCdp = command => command == "Page.captureScreenshot" ? held.Task : Task.CompletedTask;
    using var socket = new ViewerSocket();
    using var end = new CancellationTokenSource();
    Task watching = browser.WatchAsync(socket, end.Token);
    try {
      await browser.ExpectAsync("Page.startScreencast");
      Assert.Equal(FrameGrace, await clock.NextDelayAsync(atMost: FrameGrace));
      clock.Advance(FrameGrace);
      await browser.ExpectAsync("Page.captureScreenshot");
      browser.EmitFrame(9, Convert.ToBase64String([5, 6, 7]));
      using var frameArrived = new CancellationTokenSource(TestTimeout);
      Assert.Equal(new byte[] { 5, 6, 7 }, await socket.Frames.Reader.ReadAsync(frameArrived.Token));
      await browser.ExpectAsync("Page.screencastFrameAck");
      // The stale screenshot resolves after the compositor frame and must not replace it.
      held.TrySetResult();
      await browser.ExpectNoCommandAsync();
      Assert.False(socket.Frames.Reader.TryRead(out _));
    } finally {
      held.TrySetResult();
      await CancelAndDrainAsync(end, watching);
    }
  }

  [Fact]
  public async Task ModalSuppressesTheInitialShotWithoutPolling() {
    var clock = new ManualProviderClock();
    await using var browser = new ViewerPage(recordScreenshots: true, clock: clock);
    using var socket = new ViewerSocket();
    using var end = new CancellationTokenSource();
    Task watching = browser.WatchAsync(socket, end.Token);
    try {
      await browser.ExpectAsync("Page.startScreencast");
      Assert.Equal(FrameGrace, await clock.NextDelayAsync(atMost: FrameGrace));
      browser.OpenDialog();
      // The one-shot window passes under the modal: no screenshot is issued and none is
      // queued behind it, nor retried once the dialog is gone.
      clock.Advance(FrameGrace);
      await browser.ExpectNoCommandAsync();
      Assert.True(await browser.Interaction.RespondDialogAsync(accept: true, promptText: null));
      clock.Advance(FrameGrace);
      await browser.ExpectNoCommandAsync();
      Assert.False(socket.Frames.Reader.TryRead(out _));
    } finally {
      await browser.Interaction.RespondDialogAsync(accept: true, promptText: null);
      await CancelAndDrainAsync(end, watching);
    }
  }

  [Fact]
  public async Task RetiredStreamIsNotSeededByItsInitialShot() {
    var clock = new ManualProviderClock();
    await using var browser = new ViewerPage(recordScreenshots: true, clock: clock);
    var held = Signal();
    browser.OnCdp = command => command == "Page.captureScreenshot" ? held.Task : Task.CompletedTask;
    using var first = new ViewerSocket();
    using var second = new ViewerSocket();
    using var end = new CancellationTokenSource();
    Task firstWatch = browser.WatchAsync(first, end.Token);
    Task secondWatch = Task.CompletedTask;
    try {
      await browser.ExpectAsync("Page.startScreencast");
      Assert.Equal(FrameGrace, await clock.NextDelayAsync(atMost: FrameGrace));
      clock.Advance(FrameGrace);
      await browser.ExpectAsync("Page.captureScreenshot");
      first.CloseFromClient();
      await firstWatch.WaitAsync(TestTimeout);
      await browser.ExpectAsync("Page.stopScreencast");
      await browser.ExpectAsync("DetachAsync");
      Assert.False(first.Frames.Reader.TryRead(out _));
      // The late screenshot resolves after its stream retired; the reopened generation
      // starts clean and gets its own initial frame.
      held.TrySetResult();
      browser.OnCdp = _ => Task.CompletedTask;
      secondWatch = browser.WatchAsync(second, end.Token);
      await browser.ExpectAsync("Page.startScreencast");
      Assert.Equal(FrameGrace, await clock.NextDelayAsync(atMost: FrameGrace));
      clock.Advance(FrameGrace);
      await browser.ExpectAsync("Page.captureScreenshot");
      using var frameArrived = new CancellationTokenSource(TestTimeout);
      Assert.Equal(ScreenshotBytes, await second.Frames.Reader.ReadAsync(frameArrived.Token));
      second.CloseFromClient();
      await secondWatch.WaitAsync(TestTimeout);
      await browser.ExpectAsync("Page.stopScreencast");
      await browser.ExpectAsync("DetachAsync");
      Assert.Equal(2, browser.SessionCount);
    } finally {
      held.TrySetResult();
      await CancelAndDrainAsync(end, firstWatch, secondWatch);
    }
  }

  private static async Task CancelAndDrainAsync(CancellationTokenSource end, params Task[] watching) {
    await end.CancelAsync();
    await Task.WhenAll(watching).WaitAsync(TestTimeout, CancellationToken.None).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
  }

  private sealed class ViewerPage : IAsyncDisposable {
    private readonly BrowserViewerStreams streams;
    private readonly TemporaryDatabase database = new();
    private readonly BrowserPage<IPage> registered;
    private readonly Channel<string> commands = Channel.CreateUnbounded<string>();
    private readonly List<EventHandler<IDialog>> dialogHandlers = [];
    private event EventHandler<JsonElement?>? FrameReceived;
    private event EventHandler<IPage>? PageClosed;
    private int sessionCount;
    private bool closed;
    private readonly bool recordScreenshots;

    public ViewerPage(bool recordScreenshots = false, TimeProvider? clock = null, ListenForBrowserAudio? listen = null) {
      streams = new BrowserViewerStreams(clock, listen);
      Host = new(Path.GetDirectoryName(database.Path)!, _ => Task.FromResult(false));
      this.recordScreenshots = recordScreenshots;
      ICDPSessionEvent frameEvent = Proxy<ICDPSessionEvent>((method, args) => {
        var handler = (EventHandler<JsonElement?>)args[0]!;
        if (method.Name == "add_OnEvent")
          FrameReceived += handler;
        else if (method.Name == "remove_OnEvent")
          FrameReceived -= handler;
        return null;
      });
      ICDPSession devTools = Proxy<ICDPSession>((method, args) => method.Name switch {
        "Event" => frameEvent,
        "SendAsync" => RecordCdp((string)args[0]!, args[1] as Dictionary<string, object>),
        "DetachAsync" => RecordCdp("DetachAsync"),
        _ => throw new NotSupportedException(method.Name)
      });
      IBrowserContext context = Proxy<IBrowserContext>((method, args) => {
        if (method.Name == "NewCDPSessionAsync") {
          Interlocked.Increment(ref sessionCount);
          return Task.FromResult(devTools);
        }
        if (method.Name == "add_PageClose")
          PageClosed += (EventHandler<IPage>)args[0]!;
        else if (method.Name == "remove_PageClose")
          PageClosed -= (EventHandler<IPage>)args[0]!;
        else
          throw new NotSupportedException(method.Name);
        return null;
      });
      IMouse mouse = Proxy<IMouse>((method, args) => method.Name is "MoveAsync" or "WheelAsync"
          ? RecordInput(string.Create(CultureInfo.InvariantCulture, $"{method.Name}:{args[0]},{args[1]}"))
          : RecordInput(method.Name));
      IKeyboard keyboard = Proxy<IKeyboard>((method, args) => RecordInput(method.Name, args[0]));
      IPage page = Proxy<IPage>((method, args) => method.Name switch {
        "get_IsClosed" => closed,
        "get_ViewportSize" => Viewport,
        "get_Context" => context,
        "get_Mouse" => mouse,
        "get_Keyboard" => keyboard,
        "SetViewportSizeAsync" => RecordInput($"{args[0]}x{args[1]}"),
        "add_Dialog" => AddDialogHandler((EventHandler<IDialog>)args[0]!),
        "remove_Dialog" => dialogHandlers.Remove((EventHandler<IDialog>)args[0]!),
        _ when method.Name.StartsWith("add_", StringComparison.Ordinal) || method.Name.StartsWith("remove_", StringComparison.Ordinal) => null,
        _ => throw new NotSupportedException(method.Name)
      });
      ScreenshotData = Convert.ToBase64String(ScreenshotBytes);
      registered = Host.Pages.Register(Guid.NewGuid(), page).Page;
      Interaction = BrowserInteraction.For(page);
    }

    public BrowserHost Host { get; }
    public BrowserPage<IPage> Page => registered;
    public BrowserInteraction Interaction { get; }
    public int SessionCount => Volatile.Read(ref sessionCount);
    // Base64 payload returned for Page.captureScreenshot; null answers with nothing.
    public string? ScreenshotData { get; set; }
    public Func<string, Task> OnInput { get; set; } = _ => Task.CompletedTask;
    public Func<string, Task> OnCdp { get; set; } = _ => Task.CompletedTask;
    public PageViewportSizeResult? Viewport { get; set; }
    public bool HasSubscriptions => PageClosed is not null || FrameReceived is not null;
    public void CloseViewedTab() {
      closed = true;
      PageClosed?.Invoke(this, registered.Page);
    }
    public void CloseOtherTab() => PageClosed?.Invoke(this, Proxy<IPage>((method, _) => throw new NotSupportedException(method.Name)));
    public void EmitFrame(int sessionId, string? data = null, int? height = null) =>
        FrameReceived?.Invoke(this, JsonSerializer.SerializeToElement(new {
          sessionId, data, metadata = new { deviceWidth = 1280, deviceHeight = height }
        }));
    public Task WatchAsync(WebSocket socket, CancellationToken cancellation) =>
        streams.RunAsync(Host, registered.OwnerId, registered, socket, cancellation);

    public async ValueTask DisposeAsync() {
      await Host.DisposeAsync();
      database.Dispose();
    }

    public async Task ExpectResizeAsync(string dimensions) {
      await ExpectAsync(dimensions);
      await ExpectAsync("Page.stopScreencast");
      await ExpectAsync("Page.startScreencast");
    }
    public async Task ExpectAsync(string expected) {
      using var timeout = new CancellationTokenSource(TestTimeout);
      Assert.Equal(expected, await commands.Reader.ReadAsync(timeout.Token));
    }
    public async Task ExpectNoCommandAsync() {
      using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
      await Assert.ThrowsAnyAsync<OperationCanceledException>(() => commands.Reader.WaitToReadAsync(timeout.Token).AsTask());
    }

    public void OpenDialog() {
      IDialog dialog = Proxy<IDialog>((method, _) => method.Name switch {
        "get_Type" => "alert",
        "get_Message" => "dialog",
        "get_DefaultValue" => "",
        "AcceptAsync" => Task.CompletedTask,
        _ => throw new NotSupportedException(method.Name)
      });
      foreach (EventHandler<IDialog> handler in dialogHandlers.ToArray())
        handler(registered.Page, dialog);
    }

    private object? AddDialogHandler(EventHandler<IDialog> handler) {
      dialogHandlers.Add(handler);
      return null;
    }

    private async Task<JsonElement?> RecordCdp(string command, Dictionary<string, object>? arguments = null) {
      // Tests can change the handler as soon as they observe a command.
      Func<string, Task> handleCommand = OnCdp;
      if (command == "Emulation.setVisibleSize" && arguments is not null)
        command = $"{command}:{arguments["width"]}x{arguments["height"]}";
      if (command == "Input.dispatchMouseEvent" && arguments is not null)
        command = string.Create(CultureInfo.InvariantCulture, $"{arguments["type"]}:{arguments["x"]}");
      // The initial screenshot races with input and teardown; only the frame tests assert it.
      if (recordScreenshots || command != "Page.captureScreenshot")
        commands.Writer.TryWrite(command);
      await handleCommand(command);
      return command == "Page.captureScreenshot" && ScreenshotData is { } encoded
          ? JsonSerializer.SerializeToElement(new { data = encoded })
          : null;
    }

    private Task RecordInput(string command, object? argument = null) {
      Task result = OnInput(command);
      commands.Writer.TryWrite(command == "InsertTextAsync" ? $"{command}:{argument}" : command);
      return result;
    }
  }

  private static T Proxy<T>(Func<MethodInfo, object?[], object?> invoke) where T : class {
    T proxy = DispatchProxy.Create<T, ViewerProxy>();
    ((ViewerProxy)(object)proxy).InvokeMethod = invoke;
    return proxy;
  }

  public class ViewerProxy : DispatchProxy {
    public Func<MethodInfo, object?[], object?> InvokeMethod { get; set; } = null!;
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => InvokeMethod(targetMethod!, args ?? []);
  }

  private sealed class ViewerSocket : WebSocket {
    private readonly Channel<SocketMessage> incoming = Channel.CreateUnbounded<SocketMessage>();
    private WebSocketState state = WebSocketState.Open;
    private WebSocketCloseStatus? lastCloseStatus;

    public TaskCompletionSource ServerClosing { get; } = Signal();
    public Func<WebSocketMessageType, Task> OnSend { get; init; } = _ => Task.CompletedTask;
    public override WebSocketCloseStatus? CloseStatus => lastCloseStatus;
    public override string? CloseStatusDescription => null;
    public override WebSocketState State => state;
    public override string? SubProtocol => null;
    public void SendText(string text) => incoming.Writer.TryWrite(new(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text));
    public void CloseFromClient() => incoming.Writer.TryWrite(new([], WebSocketMessageType.Close));
    public async Task DrainReceivedAsync() {
      var drained = Signal();
      incoming.Writer.TryWrite(new([], WebSocketMessageType.Text, drained));
      await Task.WhenAny(drained.Task, ServerClosing.Task).WaitAsync(TestTimeout);
      Assert.Null(CloseStatus);
    }
    public override void Abort() => state = WebSocketState.Aborted;
    public override void Dispose() => state = WebSocketState.Closed;
    public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) =>
        CloseOutputAsync(closeStatus, statusDescription, cancellationToken);
    public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) {
      lastCloseStatus = closeStatus;
      state = WebSocketState.CloseSent;
      ServerClosing.TrySetResult();
      return Task.CompletedTask;
    }
    public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage,
        CancellationToken cancellationToken) {
      if (messageType == WebSocketMessageType.Text)
        TextReplies.Writer.TryWrite(Encoding.UTF8.GetString(buffer.AsSpan()));
      else
        Frames.Writer.TryWrite(buffer.ToArray());
      return OnSend(messageType);
    }
    public Channel<byte[]> Frames { get; } = Channel.CreateUnbounded<byte[]>();
    public Channel<string> TextReplies { get; } = Channel.CreateUnbounded<string>();
    public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken) {
      SocketMessage message;
      do {
        message = await incoming.Reader.ReadAsync(cancellationToken);
        message.Drained?.TrySetResult();
      } while (message.Drained is not null);
      message.Bytes.CopyTo(buffer.AsMemory());
      return new WebSocketReceiveResult(message.Bytes.Length, message.Type, true);
    }

    private sealed record SocketMessage(byte[] Bytes, WebSocketMessageType Type, TaskCompletionSource? Drained = null);
  }
}

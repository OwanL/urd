using System.Reflection;
using Microsoft.Playwright;
using Urd.Core.Tools;
using Xunit;

namespace Urd.Backend.Tests.Tools;

public sealed class BrowserCaptureCancellationTests {
  [Fact]
  public async Task CancelledScreenshotKeepsViewportLockedUntilTheCaptureSettles() {
    IPage page = DispatchProxy.Create<IPage, HeldPage>();
    var held = (HeldPage)page;
    await using BrowserInteraction interaction = BrowserInteraction.For(page);
    using CancellationTokenSource cancellation = new();
    Task<ScreenshotRecord> capture = interaction.CaptureAsync(cancellation.Token);
    await held.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
    await cancellation.CancelAsync();
    Task resize = interaction.ResizeAsync(100, 100);
    try {
      await Assert.ThrowsAsync<TimeoutException>(() => capture.WaitAsync(TimeSpan.FromMilliseconds(150)));
      Assert.False(resize.IsCompleted);
    } finally {
      held.Screenshot.TrySetResult([]);
    }
    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => capture);
    await resize.WaitAsync(TimeSpan.FromSeconds(5));
    Assert.Null(interaction.LatestScreenshot);
  }

  [Fact]
  public async Task CancelledSnapshotWaitsForTheDispatchedRead() {
    IPage page = DispatchProxy.Create<IPage, HeldPage>();
    var held = (HeldPage)page;
    await using BrowserInteraction interaction = BrowserInteraction.For(page);
    BrowserSnapshots snapshots = new();
    using CancellationTokenSource cancellation = new();
    var header = new BrowserSnapshots.PageHeader(page.Url, interaction.Document, null, "page", null);
    Task<string> capture = snapshots.DescribeAsync(page, interaction, header, false, null, cancellation.Token);
    await held.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
    await cancellation.CancelAsync();
    try {
      await Assert.ThrowsAsync<TimeoutException>(() => capture.WaitAsync(TimeSpan.FromMilliseconds(150)));
    } finally {
      held.Snapshot.TrySetResult("snapshot");
    }
    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => capture);
  }

  [Fact]
  public async Task ResizeWaitsForDispatchedScreenshotClick() {
    IPage page = DispatchProxy.Create<IPage, HeldPage>();
    IMouse mouse = DispatchProxy.Create<IMouse, HeldMouse>();
    ((HeldPage)page).Mouse = mouse;
    var held = (HeldMouse)mouse;
    await using BrowserInteraction interaction = BrowserInteraction.For(page);
    ScreenshotRecord basis = new(interaction.Epoch, 800, 600, []);
    Task click = interaction.ClickScreenshotAsync(basis, 30, 40, CancellationToken.None);
    Task resize = Task.CompletedTask;
    try {
      await held.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
      resize = interaction.ResizeAsync(400, 300);
      Assert.False(resize.IsCompleted);
    } finally {
      held.Release.TrySetResult();
      await Task.WhenAll(click, resize).WaitAsync(TimeSpan.FromSeconds(5));
    }
    Assert.False(interaction.IsCurrent(basis));
  }

  public class HeldMouse : DispatchProxy {
    public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    protected override object Invoke(MethodInfo? targetMethod, object?[]? args) {
      if (targetMethod?.Name != nameof(IMouse.ClickAsync))
        throw new NotSupportedException(targetMethod?.Name);
      Started.TrySetResult();
      return Release.Task;
    }
  }

  public class HeldPage : DispatchProxy {
    public IMouse? Mouse { get; set; }
    public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource<byte[]> Screenshot { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource<string> Snapshot { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) {
      string name = targetMethod?.Name ?? throw new InvalidOperationException();
      if (name.StartsWith("add_", StringComparison.Ordinal))
        return null;
      if (name == "ScreenshotAsync") {
        Started.TrySetResult();
        return Screenshot.Task;
      }
      if (name == "AriaSnapshotAsync") {
        Started.TrySetResult();
        return Snapshot.Task;
      }
      return name switch {
        "get_Mouse" => Mouse,
        "get_Url" => "https://example.test/",
        "SetViewportSizeAsync" => Task.CompletedTask,
        _ => throw new NotSupportedException(name)
      };
    }
  }
}

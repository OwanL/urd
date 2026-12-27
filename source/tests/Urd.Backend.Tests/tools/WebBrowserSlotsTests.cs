using Urd.Core.Tools;
using Xunit;

namespace Urd.Backend.Tests.Tools;

public sealed class WebBrowserSlotsTests {
  private const long Threshold = 500L * 1024 * 1024;
  private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

  [Fact]
  public void LinuxUsesAvailableRamInKiBNotFreeRamOrSwap() {
    string[] lines = ["MemFree:    42 kB", "MemAvailable:      512000 kB", "SwapFree:    9216000 kB"];
    Assert.Equal(Threshold, WebBrowserMemory.LinuxAvailableBytes(lines));
    Assert.Null(WebBrowserMemory.LinuxAvailableBytes([lines[0], lines[2]]));
    Assert.Null(WebBrowserMemory.LinuxAvailableBytes(["MemAvailable:    unknown kB"]));
  }

  [Fact]
  public void MacAvailableRamAddsFreeAndInactiveWithoutDoubleCountingSpeculativePages() {
    Assert.Equal(7L * 4096, WebBrowserMemory.MacAvailableBytes(4, 3, 4096));
    Assert.Null(WebBrowserMemory.MacAvailableBytes(uint.MaxValue, uint.MaxValue, int.MaxValue));
    Assert.Null(WebBrowserMemory.MacAvailableBytes(1, 1, 0));
  }

  [Fact]
  public void WindowsAndMacOsReportAvailableMemory() {
    if (!OperatingSystem.IsWindowsVersionAtLeast(10) && !OperatingSystem.IsMacOS())
      return;

    Assert.NotNull(WebBrowserMemory.AvailableBytes());
  }

  [Theory]
  [InlineData(null)]
  [InlineData(Threshold - 1)]
  public async Task LowOrUnknownMemoryStillAllowsTwoPages(long? available) {
    var slots = new WebBrowserSlots(() => available);
    var first = await slots.AcquireAsync(Timeout, default);
    using var second = await slots.AcquireAsync(Timeout, default);
    first.PageOpened();
    second.PageOpened();
    var third = slots.AcquireAsync(Timeout, default);
    Assert.False(third.IsCompleted);

    first.Dispose();
    using var replacement = await third;
  }

  [Fact]
  public async Task ExtraPagesOpenOneAtATimeAndRecheckMemoryBeforeEachStart() {
    long available = Threshold;
    var slots = new WebBrowserSlots(() => available);
    using var first = await slots.AcquireAsync(Timeout, default);
    using var second = await slots.AcquireAsync(Timeout, default);
    var third = slots.AcquireAsync(Timeout, default);
    var fourth = slots.AcquireAsync(Timeout, default);
    first.PageOpened();
    Assert.False(third.IsCompleted);
    second.PageOpened();
    var extra = await third;
    Assert.False(fourth.IsCompleted);

    available--;
    extra.PageOpened();
    Assert.False(fourth.IsCompleted);
    available++;
    extra.Dispose();
    using var next = await fourth;
  }

  [Fact]
  public async Task NewDemandRechecksMemoryForTheOldestWaiter() {
    long available = 0;
    var slots = new WebBrowserSlots(() => available);
    using var first = await slots.AcquireAsync(Timeout, default);
    using var second = await slots.AcquireAsync(Timeout, default);
    first.PageOpened();
    second.PageOpened();
    var waiting = slots.AcquireAsync(Timeout, default);
    Assert.False(waiting.IsCompleted);

    available = Threshold;
    var newest = slots.AcquireAsync(Timeout, default);
    using var third = await waiting;
    Assert.False(newest.IsCompleted);
    third.PageOpened();
    using var fourth = await newest;
  }

  [Fact]
  public async Task BurstStopsAtTwelveAndReturnsToTwoUnderPressure() {
    long available = Threshold;
    var slots = new WebBrowserSlots(() => available);
    var burst = Enumerable.Range(0, 13).Select(_ => slots.AcquireAsync(Timeout, default)).ToArray();
    var active = new Queue<WebBrowserSlots.Slot>();
    foreach (var request in burst.Take(12)) {
      var slot = await request;
      active.Enqueue(slot);
      slot.PageOpened();
    }
    Assert.False(burst[12].IsCompleted);

    available = 0;
    while (active.Count > 2) {
      active.Dequeue().Dispose();
      Assert.False(burst[12].IsCompleted);
    }
    active.Dequeue().Dispose();
    using var replacement = await burst[12];
    active.Dequeue().Dispose();
  }

  [Fact]
  public async Task CancellationTimeoutAndFailedStartupDoNotBlockTheQueue() {
    var slots = new WebBrowserSlots(() => Threshold);
    using var first = await slots.AcquireAsync(Timeout, default);
    using var second = await slots.AcquireAsync(Timeout, default);
    first.PageOpened();
    second.PageOpened();
    var opening = await slots.AcquireAsync(Timeout, default);
    using var cancellation = new CancellationTokenSource();
    var cancelled = slots.AcquireAsync(Timeout, cancellation.Token);
    var expired = slots.AcquireAsync(TimeSpan.Zero, default);
    var last = slots.AcquireAsync(Timeout, default);

    await cancellation.CancelAsync();
    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
    var error = await Assert.ThrowsAsync<WebTimeoutException>(() => expired);
    Assert.Equal("slot-queue", error.Phase);
    opening.Dispose();
    using var next = await last;
  }
}

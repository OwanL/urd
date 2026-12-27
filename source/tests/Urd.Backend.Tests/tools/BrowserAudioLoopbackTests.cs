using System.Collections.Concurrent;
using System.Threading.Channels;
using Microsoft.Playwright;
using Urd.Core.Tools;
using Xunit;

namespace Urd.Backend.Tests.Tools;

[Trait("Category", "BrowserToolLoopback")]
[Collection(nameof(BrowserTestDriver.Pages))]
public sealed class BrowserAudioLoopbackTests(BrowserTestDriver driver) : BrowserLoopbackFixture(driver, isolated: true) {
  [Fact]
  public async Task ViewersShareOnlyTheirOwnTabCaptureAndCanLeaveIndependently() {
    IPage first = await PlayToneAsync(440);
    IPage second = await PlayToneAsync(880);
    Assert.Equal(first.Url, second.Url);
    Assert.Equal(await first.TitleAsync(), await second.TitleAsync());

    var network = new ConcurrentQueue<string>();
    first.Context.Page += (_, page) => {
      page.Request += (_, request) => {
        if (request.Url.StartsWith("http", StringComparison.OrdinalIgnoreCase))
          network.Enqueue(request.Url);
      };
      page.WebSocket += (_, socket) => network.Enqueue(socket.Url);
    };

    using var timeout = new CancellationTokenSource(StepTimeout);
    var a = new AudioProbe();
    var b = new AudioProbe();
    var other = new AudioProbe();
    await using var firstListener = await BrowserAudio.ListenAsync(first, a.Receive, timeout.Token);
    IPage relay = Assert.Single(first.Context.Pages, IsRelay);
    await using var secondListener = await BrowserAudio.ListenAsync(second, b.Receive, timeout.Token);
    await using var shared = await BrowserAudio.ListenAsync(first, other.Receive, timeout.Token);
    Assert.Equal(2, first.Context.Pages.Count(IsRelay));
    await a.ExpectToneAsync(440, 880, timeout.Token);
    await other.ExpectToneAsync(440, 880, timeout.Token);
    await b.ExpectToneAsync(880, 440, timeout.Token);

    await firstListener.DisposeAsync();
    int stoppedAt = a.BlockCount;
    await other.ExpectToneAsync(440, 880, timeout.Token);
    Assert.Equal(stoppedAt, a.BlockCount);
    Assert.False(relay.IsClosed);
    await shared.DisposeAsync();
    Assert.True(relay.IsClosed);

    var returning = new AudioProbe();
    await using var rejoined = await BrowserAudio.ListenAsync(first, returning.Receive, timeout.Token);
    await returning.ExpectToneAsync(440, 880, timeout.Token);
    Assert.Equal(2, first.Context.Pages.Count(IsRelay));
    Assert.Empty(network);
  }

  private static bool IsRelay(IPage page) => page.Url.StartsWith("chrome-extension://", StringComparison.Ordinal);

  private async Task<IPage> PlayToneAsync(int frequency) {
    IPage source = (await OpenPageAsync(Guid.NewGuid())).Page;
    await source.GotoAsync(Site.Url("/click"));
    await source.EvaluateAsync("""
      frequency => {
        const audio = new AudioContext();
        const tone = audio.createOscillator();
        tone.frequency.value = frequency;
        // A right-only signal verifies that capture downmixes rather than picking channel zero.
        const stereo = audio.createChannelMerger(2);
        tone.connect(stereo, 0, 1);
        stereo.connect(audio.destination);
        tone.start();
        window.tone = tone;
        return audio.resume();
      }
      """, frequency);
    return source;
  }

  private sealed class AudioProbe {
    private readonly Channel<byte[]> blocks = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(1) {
      FullMode = BoundedChannelFullMode.DropOldest
    });
    private int count;
    public int BlockCount => Volatile.Read(ref count);

    public void Receive(byte[]? samples) {
      if (samples is null) {
        blocks.Writer.TryComplete(new InvalidOperationException("Audio capture failed."));
        return;
      }
      Interlocked.Increment(ref count);
      blocks.Writer.TryWrite(samples);
    }

    public async Task ExpectToneAsync(int expected, int excluded, CancellationToken cancellation) {
      // Only consider fresh blocks, not one already buffered before a viewer left.
      blocks.Reader.TryRead(out _);
      while (true) {
        byte[] samples = await blocks.Reader.ReadAsync(cancellation);
        Assert.Equal(960, samples.Length);
        Assert.DoesNotContain((byte)0, samples);
        if (Power(samples, expected) > Math.Max(1000, Power(samples, excluded) * 10))
          return;
      }
    }

    private static double Power(byte[] samples, int frequency) {
      double real = 0, imaginary = 0;
      for (int i = 0; i < samples.Length; i++) {
        int value = samples[i] - 128;
        double decoded = Math.Sign(value) * (Math.Pow(256, Math.Abs(value) / 127.0) - 1) / 255;
        double phase = 2 * Math.PI * frequency * i / 24000;
        real += decoded * Math.Cos(phase);
        imaginary += decoded * Math.Sin(phase);
      }
      return real * real + imaginary * imaginary;
    }
  }
}

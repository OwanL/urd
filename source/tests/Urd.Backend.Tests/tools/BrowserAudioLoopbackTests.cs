using Microsoft.Playwright;
using Urd.Core.Tools;
using Xunit;

namespace Urd.Backend.Tests.Tools;

[Trait("Category", "BrowserToolLoopback")]
[Collection(nameof(BrowserTestDriver.Pages))]
public sealed class BrowserAudioLoopbackTests(BrowserTestHost browser) : BrowserLoopbackFixture(browser) {
  [Fact]
  public async Task ViewersHearOnlyTheirPageAndCanLeaveIndependently() {
    // Identical URLs, different owners. Neither source is the foreground tab at first.
    IPage first = await PlayToneAsync(440);
    IPage second = await PlayToneAsync(880);
    IPage viewer = (await OpenPageAsync()).Page;
    await viewer.GotoAsync(Site.Url("/click"));
    await viewer.ClickAsync("button");
    using var timeout = new CancellationTokenSource(StepTimeout);
    Guid a = await ListenAsync(first, viewer, timeout.Token);
    Guid b = await ListenAsync(second, viewer, timeout.Token);
    Guid other = await ListenAsync(first, viewer, timeout.Token);
    await AssertToneAsync(viewer, a, 440, 880);
    await AssertToneAsync(viewer, b, 880, 440);
    await BrowserAudio.StopAsync(first, a);
    await first.EvaluateAsync("window.tone.frequency.value = 660");
    await AssertToneAsync(viewer, other, 660, 440);
    await BrowserAudio.StopAsync(first, other);
    await BrowserAudio.StopAsync(second, b);
    Guid rejoined = await ListenAsync(first, viewer, timeout.Token);
    await AssertToneAsync(viewer, rejoined, 660, 880);
    await BrowserAudio.StopAsync(first, rejoined);
    Assert.DoesNotContain(viewer.Context.Pages, page => page.Url.StartsWith("chrome-extension:", StringComparison.Ordinal));
  }

  private async Task<IPage> PlayToneAsync(int frequency) {
    IPage source = (await OpenPageAsync(Guid.NewGuid())).Page;
    await source.GotoAsync(Site.Url("/click"));
    await source.EvaluateAsync("""
      frequency => {
        const audio = new AudioContext();
        const tone = audio.createOscillator();
        tone.frequency.value = frequency;
        tone.connect(audio.destination);
        tone.start();
        window.tone = tone;
        return audio.resume();
      }
      """, frequency);
    return source;
  }

  private static async Task<Guid> ListenAsync(IPage source, IPage viewer, CancellationToken cancellation) {
    Guid id = Guid.NewGuid();
    string offer = await viewer.EvaluateAsync<string>("""
      async id => {
        const pc = new RTCPeerConnection();
        pc.addTransceiver('audio', {direction: 'recvonly'});
        const context = new AudioContext();
        const analyser = context.createAnalyser();
        // Chromium starts decoding incoming WebRTC audio when a media element plays it.
        const output = new Audio();
        pc.ontrack = ({track}) => {
          output.srcObject = new MediaStream([track]);
          context.createMediaStreamSource(output.srcObject).connect(analyser);
          void output.play();
        };
        window[id] = {pc, analyser, output};
        await pc.setLocalDescription(await pc.createOffer());
        if (pc.iceGatheringState !== 'complete') await new Promise(resolve => {
          pc.onicegatheringstatechange = () => { if (pc.iceGatheringState === 'complete') resolve(); };
        });
        return pc.localDescription.sdp;
      }
      """, id.ToString()).WaitAsync(cancellation);
    string answer = await BrowserAudio.StartAsync(source, id, offer, cancellation);
    await viewer.EvaluateAsync("([id,sdp]) => window[id].pc.setRemoteDescription({type:'answer',sdp})",
        new[] { id.ToString(), answer });
    return id;
  }

  private static async Task AssertToneAsync(IPage viewer, Guid id, int expected, int excluded) {
    await using IJSHandle match = await viewer.WaitForFunctionAsync("""
        ([id, expected, excluded]) => {
          const {analyser} = window[id];
          const bins = new Float32Array(analyser.frequencyBinCount);
          analyser.getFloatFrequencyData(bins);
          const level = hz => bins[Math.round(hz * analyser.fftSize / analyser.context.sampleRate)];
          return level(expected) > -50 && level(excluded) < level(expected) - 25;
        }
        """, new object[] { id.ToString(), expected, excluded }, new() { Timeout = 5000 });
  }
}

// One private extension page per captured tab. Closing the page releases the stream
// and audio graph. No content scripts, page messages or externally accessible resources.
async function capture(pageId, binding) {
  const publish = window[binding];
  if (typeof publish !== "function") throw new Error("Audio bridge unavailable");

  // The foreground tab can change during the grant. Use the exact page target, not focus,
  // tab order, title or URL. No debugger attach.
  const targets = await chrome.debugger.getTargets();
  const tab = targets.find(target => target.type === "page" && target.id === pageId);
  if (!Number.isInteger(tab?.tabId)) throw new Error("Tab unavailable");
  const streamId = await chrome.tabCapture.getMediaStreamId({ targetTabId: tab.tabId });
  const stream = await navigator.mediaDevices.getUserMedia({
    audio: { mandatory: { chromeMediaSource: "tab", chromeMediaSourceId: streamId } },
    video: false,
  });
  const track = stream.getAudioTracks()[0];
  const context = new AudioContext({ sampleRate: 24000, latencyHint: "interactive" });
  await context.audioWorklet.addModule("audio-worklet.js");
  // Ask Web Audio to downmix to mono using its speaker layout rules before processing.
  const processor = new AudioWorkletNode(context, "urd-audio-capture", {
    channelCount: 1,
    channelCountMode: "explicit",
    channelInterpretation: "speakers",
    outputChannelCount: [1],
  });

  let failed = false;
  function fail() {
    if (failed) return;
    failed = true;
    track.stop();
    void context.close().catch(() => {});
    void publish(null).catch(() => {});
  }
  track.onended = fail;
  processor.onprocessorerror = fail;
  processor.port.onmessage = async ({ data }) => {
    if (failed) return;
    try {
      await publish(data.toBase64());
      processor.port.postMessage("ack");
    } catch {
      fail();
    }
  };
  context.createMediaStreamSource(stream).connect(processor).connect(context.destination);
  await context.resume();
  if (context.state !== "running" || track.readyState !== "live")
    throw new Error("Tab audio capture did not start");
}

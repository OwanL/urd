// One private extension page per captured tab. Only the host calls these functions;
// there are no content scripts, page messages or externally accessible resources.
const listeners = new Map();
let stream;

async function capture(pageId) {
  // An extension action grants access to the foreground tab, which can change between
  // commands. Never infer identity from focus, tab order, title or URL. No debugger attach.
  const targets = await chrome.debugger.getTargets();
  const tab = targets.find(target => target.type === "page" && target.id === pageId);
  if (!Number.isInteger(tab?.tabId)) throw new Error("Tab unavailable");
  const streamId = await chrome.tabCapture.getMediaStreamId({ targetTabId: tab.tabId });
  stream = await navigator.mediaDevices.getUserMedia({
    audio: { mandatory: { chromeMediaSource: "tab", chromeMediaSourceId: streamId } },
    video: false,
  });
  stream.getAudioTracks()[0].onended = () => {
    for (const id of listeners.keys()) stop(id);
  };
}

async function listen({ id, offer }) {
  const track = stream.getAudioTracks()[0];
  if (track.readyState !== "live") throw new Error("Tab closed");
  const peer = new RTCPeerConnection();
  listeners.set(id, peer);
  try {
    await peer.setRemoteDescription({ type: "offer", sdp: offer });
    const channels = peer.getTransceivers();
    if (channels.length !== 1 || channels[0].receiver.track.kind !== "audio")
      throw new Error("Expected audio only");
    channels[0].direction = "sendonly";
    await channels[0].sender.replaceTrack(track);
    await peer.setLocalDescription(await peer.createAnswer());
    // Exchange one complete description in each direction on the viewer socket.
    if (peer.iceGatheringState !== "complete") {
      await new Promise(resolve => {
        peer.onicegatheringstatechange = () => {
          if (peer.iceGatheringState === "complete") resolve();
        };
      });
    }
    return peer.localDescription.sdp;
  } catch (error) {
    stop(id);
    throw error;
  }
}

function stop(id) {
  listeners.get(id)?.close();
  listeners.delete(id);
}

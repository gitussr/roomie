'use strict';
// Runs inside CallWindow. Roomie carries the offer and answer over its own encrypted session; everything the other
// device says is shown with textContent, never as markup.
const $ = id => document.getElementById(id);
const post = message => window.chrome.webview.postMessage(message);
const MAX_VIDEO_BITRATE = 6_000_000;
const NEAR_IDLE_MS = 4000;

let caller = false;
let stage = 'Ringing';
let pc, channel, mediaReady, connectedAt = 0, noteTimer, idleTimer;
let micTrack = null, camTrack = null, screenTrack = null;
let micOn = true;
let choosingCam = false;
const theirs = { cam: false, mic: true, screen: false };
const remoteStream = new MediaStream();
$('remote').srcObject = remoteStream;

function note(text) {
  $('note').textContent = text;
  $('note').hidden = false;
  clearTimeout(noteTimer);
  noteTimer = setTimeout(() => { $('note').hidden = true; }, 8000);
}

const micWish = id => ({ echoCancellation: true, noiseSuppression: true, autoGainControl: true, ...(id && { deviceId: { exact: id } }) });
const camWish = id => ({ width: { ideal: 1280 }, height: { ideal: 720 }, frameRate: { ideal: 30 }, ...(id && { deviceId: { exact: id } }) });

function explain(what, error) {
  post({ type: 'problem', detail: `${what}: ${error.name}` });
  if (error.name === 'NotFoundError') return `No ${what} found on this computer.`;
  if (error.name === 'NotAllowedError') return `Windows is blocking the ${what}. Check Settings > Privacy > ${what === 'camera' ? 'Camera' : 'Microphone'}, and allow desktop apps.`;
  if (error.name === 'NotReadableError') return `The ${what} is being used by another app.`;
  return `The ${what} couldn't be started.`;
}

async function openMic(id) {
  const stream = await navigator.mediaDevices.getUserMedia({ audio: micWish(id) });
  micTrack?.stop();
  micTrack = stream.getAudioTracks()[0];
  micTrack.enabled = micOn;
}

async function openCam(id) {
  const stream = await navigator.mediaDevices.getUserMedia({ video: camWish(id) });
  camTrack?.stop();
  camTrack = stream.getVideoTracks()[0];
  camTrack.onended = () => { camTrack = null; note('The camera stopped.'); refresh(); };
}

// One at a time, so a computer with only one of them still gets it.
async function openMedia(video) {
  const problems = [];
  try { await openMic(); } catch (e) { problems.push(explain('microphone', e)); }
  if (video) { try { await openCam(); } catch (e) { problems.push(explain('camera', e)); } }
  if (problems.length) note(problems.join(' '));
  refresh();
}

function sender(kind) {
  return pc?.getTransceivers().find(t => t.receiver.track.kind === kind)?.sender;
}

async function refresh() {
  const video = screenTrack ?? camTrack;
  const local = $('local');
  if (local.srcObject?.getVideoTracks()[0] !== (video ?? undefined)) local.srcObject = video ? new MediaStream([video]) : null;
  local.hidden = !video;
  local.classList.toggle('mirror', !screenTrack);

  press('mic', !micOn, micOn ? 'Mute' : 'Unmute');
  press('cam', !!camTrack, camTrack ? 'Camera on' : 'Camera off');
  press('share', !!screenTrack, screenTrack ? 'Stop sharing' : 'Share screen');
  $('mic').disabled = !micTrack;
  $('share').disabled = stage !== 'Connected';

  if (channel?.readyState === 'open') {
    channel.send(JSON.stringify({ cam: !!camTrack, mic: micOn && !!micTrack, screen: !!screenTrack }));
  }
  try {
    await sender('audio')?.replaceTrack(micTrack);
    await sender('video')?.replaceTrack(video);
  } catch (e) { post({ type: 'problem', detail: `replaceTrack: ${e.name}` }); }
}

function press(id, on, label) {
  $(id).setAttribute('aria-pressed', on);
  $(id).querySelector('span').textContent = label;
}

function showTheirs() {
  const picture = theirs.cam || theirs.screen;
  $('cover').hidden = picture && stage === 'Connected';
  $('theirs').textContent = stage !== 'Connected' ? '' : [theirs.screen && 'Sharing their screen', !theirs.mic && 'Muted'].filter(Boolean).join(' · ');
}

function createConnection() {
  // No servers: both devices are on the same network, so nothing about a call leaves it.
  pc = new RTCPeerConnection({ iceServers: [] });
  channel = pc.createDataChannel('state', { negotiated: true, id: 0 });
  channel.onopen = refresh;
  channel.onmessage = e => {
    let state;
    try { state = JSON.parse(e.data); } catch { return; }
    if (!state || typeof state !== 'object') return;
    for (const key of ['cam', 'mic', 'screen']) theirs[key] = state[key] === true;
    showTheirs();
  };
  pc.ontrack = e => remoteStream.addTrack(e.track);
  pc.onconnectionstatechange = () => {
    if (pc.connectionState === 'connected') {
      connectedAt ||= Date.now();
      post({ type: 'connected' });
    } else if (pc.connectionState === 'failed') {
      post({ type: 'failed', detail: `ice ${pc.iceConnectionState}` });
    }
    showStatus();
  };
}

async function raiseQuality() {
  const video = sender('video');
  const parameters = video?.getParameters();
  if (parameters?.encodings?.length) {
    parameters.encodings[0].maxBitrate = MAX_VIDEO_BITRATE;
    await video.setParameters(parameters);
  }
}

// Sends every address at once instead of one by one. On a local network finding them takes no time.
async function sendDescription(description) {
  await pc.setLocalDescription(description);
  if (pc.iceGatheringState !== 'complete') {
    await new Promise(done => {
      pc.addEventListener('icegatheringstatechange', () => pc.iceGatheringState === 'complete' && done());
      setTimeout(done, 3000);
    });
  }
  post({ type: 'signal', kind: pc.localDescription.type, sdp: pc.localDescription.sdp });
}

async function offer() {
  await mediaReady;
  createConnection();
  pc.addTransceiver('audio', { direction: 'sendrecv' });
  pc.addTransceiver('video', { direction: 'sendrecv' });
  await refresh();
  await sendDescription(await pc.createOffer());
}

async function receive(kind, sdp) {
  if (kind === 'offer') {
    await mediaReady;
    createConnection();
    await pc.setRemoteDescription({ type: 'offer', sdp });
    for (const t of pc.getTransceivers()) t.direction = 'sendrecv';
    await refresh();
    await sendDescription(await pc.createAnswer());
  } else {
    await pc.setRemoteDescription({ type: 'answer', sdp });
  }
  await raiseQuality();
}

const guard = promise => promise.catch(e => post({ type: 'failed', detail: `${e.name}: ${e.message}`.slice(0, 300) }));

function showStatus(text) {
  if (stage === 'Ended') { $('status').textContent = text ?? $('status').textContent; return; }
  if (stage === 'Ringing') { $('status').textContent = 'Calling…'; return; }
  if (!connectedAt) { $('status').textContent = 'Connecting…'; return; }
  if (pc.connectionState === 'disconnected') { $('status').textContent = 'Reconnecting…'; return; }
  const s = Math.floor((Date.now() - connectedAt) / 1000);
  const two = n => String(n).padStart(2, '0');
  $('status').textContent = (s >= 3600 ? `${Math.floor(s / 3600)}:` : '') + `${two(Math.floor(s / 60) % 60)}:${two(s % 60)}`;
}
setInterval(showStatus, 1000);

function stopAll() {
  for (const track of [micTrack, camTrack, screenTrack]) track?.stop();
  micTrack = camTrack = screenTrack = null;
  pc?.close();
  $('local').hidden = true;
  $('devices').hidden = true;
  for (const id of ['mic', 'cam', 'share', 'settings', 'full']) $(id).disabled = true;
  $('end').querySelector('span').textContent = 'Close';
}

window.chrome.webview.addEventListener('message', ({ data }) => {
  if (data.type === 'start') {
    caller = data.caller;
    $('name').textContent = data.name;
    $('initial').textContent = ([...data.name][0] ?? '?').toUpperCase();
    mediaReady = openMedia(data.video);
  } else if (data.type === 'stage') {
    const before = stage;
    stage = data.stage;
    if (stage === 'Connecting' && before !== stage && caller) guard(offer());
    if (stage === 'Ended') stopAll();
    else refresh();
    showTheirs();
    showStatus(data.text);
    document.body.classList.remove('idle');
  } else if (data.type === 'signal') {
    guard(receive(data.kind, data.sdp));
  }
});

$('mic').onclick = () => { micOn = !micOn; if (micTrack) micTrack.enabled = micOn; refresh(); };

$('cam').onclick = async () => {
  if (choosingCam) return;
  if (camTrack) { camTrack.stop(); camTrack = null; refresh(); return; }
  choosingCam = true;
  try { await openCam($('camList').value); } catch (e) { note(explain('camera', e)); }
  choosingCam = false;
  if (stage === 'Ended') stopAll(); else refresh();
};

$('share').onclick = async () => {
  if (screenTrack) { screenTrack.stop(); screenTrack = null; refresh(); return; }
  try {
    const stream = await navigator.mediaDevices.getDisplayMedia({ video: { frameRate: { ideal: 15, max: 30 } }, audio: false });
    screenTrack = stream.getVideoTracks()[0];
    // Sharp text matters more than smooth movement.
    screenTrack.contentHint = 'detail';
    screenTrack.onended = () => { screenTrack = null; refresh(); };
    if (stage === 'Ended') stopAll(); else refresh();
  } catch (e) {
    // Closing the list without choosing isn't a problem.
    if (e.name !== 'NotAllowedError') note("The screen couldn't be shared.");
  }
};

async function listDevices() {
  const all = await navigator.mediaDevices.enumerateDevices();
  const using = { micList: micTrack?.getSettings().deviceId, camList: camTrack?.getSettings().deviceId, outList: $('remote').sinkId };
  for (const [id, kind] of [['micList', 'audioinput'], ['camList', 'videoinput'], ['outList', 'audiooutput']]) {
    const found = all.filter(d => d.kind === kind && d.deviceId);
    $(id).replaceChildren(...(found.length ? found.map(d => new Option(d.label || 'Unnamed', d.deviceId, false, d.deviceId === using[id])) : [new Option('None found', '')]));
    $(id).disabled = !found.length;
  }
}
$('settings').onclick = async () => {
  const open = $('devices').hidden;
  if (open) await listDevices();
  $('devices').hidden = !open;
  $('settings').setAttribute('aria-expanded', open);
};
$('micList').onchange = async e => { try { await openMic(e.target.value); refresh(); } catch (x) { note(explain('microphone', x)); } };
$('camList').onchange = async e => { if (!camTrack) return; try { await openCam(e.target.value); refresh(); } catch (x) { note(explain('camera', x)); } };
$('outList').onchange = async e => { try { await $('remote').setSinkId(e.target.value); } catch { note("Those speakers couldn't be used."); } };
navigator.mediaDevices.addEventListener('devicechange', () => { if (!$('devices').hidden) listDevices(); });

$('full').onclick = () => document.fullscreenElement ? document.exitFullscreen() : document.documentElement.requestFullscreen();
$('end').onclick = () => post({ type: 'hangup' });

// The controls get out of the way of a picture once the mouse has been still, and come back with any input.
function wake() {
  document.body.classList.remove('idle');
  clearTimeout(idleTimer);
  idleTimer = setTimeout(() => {
    if ($('cover').hidden && $('devices').hidden && !document.activeElement?.matches(':focus-visible')) document.body.classList.add('idle');
  }, NEAR_IDLE_MS);
}
for (const type of ['mousemove', 'mousedown', 'keydown', 'focusin']) document.addEventListener(type, wake);
wake();

post({ type: 'ready' });

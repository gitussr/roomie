'use strict';
// Runs inside CallWindow. There is one connection per other person. Roomie decides who is in the call and carries each
// offer and answer over its own encrypted sessions. Everything another device says is shown with textContent, never as
// markup.
const $ = id => document.getElementById(id);
const post = message => window.chrome.webview.postMessage(message);
// Shared between everyone the picture goes to, since each gets their own copy.
const TOTAL_VIDEO_BITRATE = 16_000_000;
const MAX_VIDEO_BITRATE = 6_000_000;
const NEAR_IDLE_MS = 4000;

let stage = 'Ringing';
let mediaReady, connectedAt = 0, noteTimer, idleTimer;
let micTrack = null, camTrack = null, screenTrack = null;
let micOn = true;
let choosingCam = false;
let speakers = '';
const peers = new Map();
let pinned = null, pinnedByHand = false;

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

const senderOf = (peer, kind) => peer.pc?.getTransceivers().find(t => t.receiver.track.kind === kind)?.sender;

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

  await Promise.all([...peers.values()].map(sendTo));
}

// What one person gets: the tracks in use now, and which of them are on.
// Changes to one person's connection wait for each other, because the browser refuses them at the same time.
function sendTo(peer) {
  return peer.sending = peer.sending.then(() => sendNow(peer));
}

async function sendNow(peer) {
  if (!peer.pc || peer.pc.connectionState === 'closed') return;
  const video = screenTrack ?? camTrack;
  try {
    if (peer.channel.readyState === 'open') {
      peer.channel.send(JSON.stringify({ cam: !!camTrack, mic: micOn && !!micTrack, screen: !!screenTrack }));
    }
    await senderOf(peer, 'audio')?.replaceTrack(micTrack);
    const sender = senderOf(peer, 'video');
    await sender?.replaceTrack(video);
    const parameters = sender?.getParameters();
    if (parameters?.encodings?.length) {
      const people = [...peers.values()].filter(p => p.pc).length;
      parameters.encodings[0].maxBitrate = Math.min(MAX_VIDEO_BITRATE, TOTAL_VIDEO_BITRATE / people);
      // Smaller pictures for more people, or an office PC can't keep up. A shared screen stays sharp.
      parameters.encodings[0].scaleResolutionDownBy = screenTrack || people <= 2 ? 1 : people <= 4 ? 2 : 3;
      await sender.setParameters(parameters);
    }
  } catch (e) {
    if (peer.pc?.connectionState !== 'closed') post({ type: 'problem', detail: `sending: ${e.name}` });
  }
}

function press(id, on, label) {
  $(id).setAttribute('aria-pressed', on);
  $(id).querySelector('span').textContent = label;
}

function createTile(name) {
  const make = (tag, className, parent) => { const e = document.createElement(tag); e.className = className; parent?.append(e); return e; };
  const tile = make('div', 'tile');
  tile.setAttribute('role', 'listitem');
  tile.tabIndex = 0;
  const video = make('video', '', tile);
  video.autoplay = video.playsInline = true;
  video.srcObject = new MediaStream();
  const cover = make('div', 'cover', tile);
  const initial = make('div', 'initial', cover);
  initial.setAttribute('aria-hidden', 'true');
  initial.textContent = ([...name][0] ?? '?').toUpperCase();
  const state = make('div', 'state', cover);
  const label = make('div', 'label', tile);
  $('grid').append(tile);
  return { tile, video, cover, state, label };
}

function showPeer(peer) {
  const { theirs, view } = peer;
  const connected = peer.stage === 'Connected';
  view.cover.hidden = connected && (theirs.cam || theirs.screen);
  view.state.textContent = peer.stage === 'Ringing' ? 'Ringing…' : !connected ? 'Connecting…' : peer.pc?.connectionState === 'disconnected' ? 'Reconnecting…' : '';
  view.label.textContent = [peer.name, connected && theirs.screen && 'sharing their screen', connected && !theirs.mic && 'muted'].filter(Boolean).join(' · ');
}

function layOut() {
  // A shared screen takes over by itself, unless this person chose who to watch.
  const sharing = [...peers.values()].find(p => p.theirs.screen);
  if (!pinnedByHand) pinned = sharing?.id ?? null;
  if (!peers.has(pinned) || peers.size < 2) { pinned = null; pinnedByHand = false; }
  $('grid').classList.toggle('pinned', !!pinned);
  for (const peer of peers.values()) peer.view.tile.classList.toggle('pin', peer.id === pinned);
  $('grid').style.setProperty('--columns', Math.ceil(Math.sqrt(peers.size)) || 1);
}

function choose(peer) {
  const again = pinned === peer.id;
  pinned = again ? null : peer.id;
  // Choosing nobody while a screen is shared has to last too.
  pinnedByHand = !again || peer.theirs.screen;
  layOut();
}

function addPeer({ id, name }) {
  const peer = { id, name, stage: 'Ringing', view: createTile(name), theirs: { cam: false, mic: true, screen: false }, pc: null, channel: null, sending: Promise.resolve() };
  peer.view.tile.onclick = () => choose(peer);
  peer.view.tile.onkeydown = e => { if (e.key === 'Enter' || e.key === ' ') { e.preventDefault(); choose(peer); } };
  if (speakers) peer.view.video.setSinkId(speakers).catch(() => {});
  peers.set(id, peer);
  return peer;
}

function removePeer(peer) {
  peers.delete(peer.id);
  peer.pc?.close();
  peer.view.video.srcObject = null;
  peer.view.tile.remove();
}

// Roomie's list of who is in the call is the truth. This makes the window match it.
function update(members) {
  const before = peers.size;
  const wanted = new Set(members.map(m => m.id));
  for (const peer of [...peers.values()]) if (!wanted.has(peer.id)) removePeer(peer);
  for (const member of members) {
    const peer = peers.get(member.id) ?? addPeer(member);
    const started = peer.stage === 'Ringing' && member.stage !== 'Ringing';
    peer.stage = member.stage;
    if (started && member.offers) guard(peer, offer(peer));
    showPeer(peer);
  }
  layOut();
  if (peers.size !== before) refresh();
}

function createConnection(peer) {
  // No servers: everyone is on the same network, so nothing about a call leaves it.
  const pc = peer.pc = new RTCPeerConnection({ iceServers: [] });
  peer.channel = pc.createDataChannel('state', { negotiated: true, id: 0 });
  peer.channel.onopen = () => sendTo(peer);
  peer.channel.onmessage = e => {
    let state;
    try { state = JSON.parse(e.data); } catch { return; }
    if (!state || typeof state !== 'object') return;
    for (const key of ['cam', 'mic', 'screen']) peer.theirs[key] = state[key] === true;
    showPeer(peer);
    layOut();
  };
  pc.ontrack = e => peer.view.video.srcObject?.addTrack(e.track);
  pc.onconnectionstatechange = () => {
    if (pc.connectionState === 'connected') {
      connectedAt ||= Date.now();
      post({ type: 'connected', peer: peer.id });
      // Everyone's share of the network just changed.
      refresh();
    } else if (pc.connectionState === 'failed') {
      post({ type: 'failed', peer: peer.id, detail: `ice ${pc.iceConnectionState}` });
    }
    showPeer(peer);
    showStatus();
  };
}

// Someone who left and came back is a new entry with the same ID, so the old one's leftovers must not reach it.
const isGone = peer => peers.get(peer.id) !== peer;

// Sends every address at once instead of one by one. On a local network finding them takes no time.
async function sendDescription(peer, description) {
  const pc = peer.pc;
  await pc.setLocalDescription(description);
  if (pc.iceGatheringState !== 'complete') {
    await new Promise(done => {
      pc.addEventListener('icegatheringstatechange', () => pc.iceGatheringState === 'complete' && done());
      setTimeout(done, 3000);
    });
  }
  if (isGone(peer)) return;
  post({ type: 'signal', peer: peer.id, kind: pc.localDescription.type, sdp: pc.localDescription.sdp });
}

async function offer(peer) {
  await mediaReady;
  if (isGone(peer)) return;
  createConnection(peer);
  peer.pc.addTransceiver('audio', { direction: 'sendrecv' });
  peer.pc.addTransceiver('video', { direction: 'sendrecv' });
  await sendTo(peer);
  await sendDescription(peer, await peer.pc.createOffer());
}

async function receive(peer, kind, sdp) {
  if (kind === 'offer') {
    await mediaReady;
    if (isGone(peer)) return;
    createConnection(peer);
    await peer.pc.setRemoteDescription({ type: 'offer', sdp });
    for (const t of peer.pc.getTransceivers()) t.direction = 'sendrecv';
    await sendTo(peer);
    await sendDescription(peer, await peer.pc.createAnswer());
  } else {
    await peer.pc.setRemoteDescription({ type: 'answer', sdp });
  }
}

// Someone leaving part-way through closes their connection, which isn't a failure.
const guard = (peer, promise) => promise.catch(e => {
  if (!isGone(peer)) post({ type: 'failed', peer: peer.id, detail: `${e.name}: ${e.message}`.slice(0, 300) });
});

function showStatus(text) {
  if (stage === 'Ended') { $('status').textContent = text ?? $('status').textContent; return; }
  if (stage === 'Ringing') { $('status').textContent = 'Calling…'; return; }
  if (!connectedAt) { $('status').textContent = 'Connecting…'; return; }
  const s = Math.floor((Date.now() - connectedAt) / 1000);
  const two = n => String(n).padStart(2, '0');
  const others = [...peers.values()].filter(p => p.stage === 'Connected').length;
  $('status').textContent = (s >= 3600 ? `${Math.floor(s / 3600)}:` : '') + `${two(Math.floor(s / 60) % 60)}:${two(s % 60)}` + (others > 1 ? ` · ${others + 1} people` : '');
}
setInterval(showStatus, 1000);

function stopAll() {
  for (const track of [micTrack, camTrack, screenTrack]) track?.stop();
  micTrack = camTrack = screenTrack = null;
  for (const peer of peers.values()) { peer.pc?.close(); peer.view.cover.hidden = false; peer.view.state.textContent = ''; }
  $('local').hidden = true;
  $('devices').hidden = $('people').hidden = true;
  for (const id of ['mic', 'cam', 'share', 'add', 'settings', 'full']) $(id).disabled = true;
  $('end').querySelector('span').textContent = 'Close';
}

window.chrome.webview.addEventListener('message', ({ data }) => {
  if (data.type === 'start') {
    mediaReady = openMedia(data.video);
  } else if (data.type === 'call') {
    stage = data.stage;
    if (stage === 'Ended') {
      stopAll();
    } else {
      update(data.members);
      press('share', !!screenTrack, screenTrack ? 'Stop sharing' : 'Share screen');
      $('share').disabled = stage !== 'Connected';
    }
    if (data.notice) note(data.notice);
    showStatus(data.text);
    document.body.classList.remove('idle');
  } else if (data.type === 'signal') {
    const peer = peers.get(data.peer);
    if (peer) guard(peer, receive(peer, data.kind, data.sdp));
  } else if (data.type === 'people') {
    showPeople(data.people, data.room);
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
  const using = { micList: micTrack?.getSettings().deviceId, camList: camTrack?.getSettings().deviceId, outList: speakers || 'default' };
  for (const [id, kind] of [['micList', 'audioinput'], ['camList', 'videoinput'], ['outList', 'audiooutput']]) {
    const found = all.filter(d => d.kind === kind && d.deviceId);
    $(id).replaceChildren(...(found.length ? found.map(d => new Option(d.label || 'Unnamed', d.deviceId, false, d.deviceId === using[id])) : [new Option('None found', '')]));
    $(id).disabled = !found.length;
  }
}

// One panel at a time, because they open in the same place.
function openPanel(id) {
  for (const [panel, button] of [['devices', 'settings'], ['people', 'add']]) {
    $(panel).hidden = panel !== id;
    $(button).setAttribute('aria-expanded', panel === id);
  }
}
$('settings').onclick = async () => {
  if (!$('devices').hidden) { openPanel(null); return; }
  await listDevices();
  openPanel('devices');
};

$('add').onclick = () => { if ($('people').hidden) post({ type: 'people' }); else openPanel(null); };

function showPeople(people, room) {
  const text = message => Object.assign(document.createElement('p'), { textContent: message });
  const rows = people.map(({ id, name }) => {
    const row = document.createElement('div');
    row.className = 'row';
    const label = Object.assign(document.createElement('span'), { textContent: name });
    const button = Object.assign(document.createElement('button'), { textContent: 'Call' });
    button.setAttribute('aria-label', `Call ${name}`);
    button.onclick = () => { post({ type: 'add', peer: id }); openPanel(null); };
    row.append(label, button);
    return row;
  });
  $('people').replaceChildren(...(!room ? [text('This call is full.')] : rows.length ? rows : [text('Nobody else can be called now. They must be paired with this computer and online.')]));
  openPanel('people');
}
$('micList').onchange = async e => { try { await openMic(e.target.value); refresh(); } catch (x) { note(explain('microphone', x)); } };
$('camList').onchange = async e => { if (!camTrack) return; try { await openCam(e.target.value); refresh(); } catch (x) { note(explain('camera', x)); } };
$('outList').onchange = async e => {
  try {
    await Promise.all([...peers.values()].map(p => p.view.video.setSinkId(e.target.value)));
    speakers = e.target.value;
  } catch { note("Those speakers couldn't be used."); }
};
navigator.mediaDevices.addEventListener('devicechange', () => { if (!$('devices').hidden) listDevices(); });

$('full').onclick = () => document.fullscreenElement ? document.exitFullscreen() : document.documentElement.requestFullscreen();
$('end').onclick = () => post({ type: 'hangup' });

// The controls get out of the way of a picture once the mouse has been still, and come back with any input.
function wake() {
  document.body.classList.remove('idle');
  clearTimeout(idleTimer);
  idleTimer = setTimeout(() => {
    if ([...peers.values()].some(p => p.view.cover.hidden) && $('devices').hidden && $('people').hidden && !document.activeElement?.matches(':focus-visible')) document.body.classList.add('idle');
  }, NEAR_IDLE_MS);
}
for (const type of ['mousemove', 'mousedown', 'keydown', 'focusin']) document.addEventListener(type, wake);
wake();

post({ type: 'ready' });

// Tupic Live in a WebGL build: the browser half of WebRTC publishing (TupicLiveStreamer drives it). It captures the
// game canvas, adds a silent audio track (Live expects audio), and runs the peer connection the way live-web's WHIP
// publisher does: max-bundle, H.264 preferred for video, Opus for audio, ICE gathered before the offer is read (no
// trickle). Who publishes the offer depends on where the game runs:
// - In the Tupic play frame (hosted), the frame's window.__TUPIC_LIVE_HOST (games-core) hands the offer to games-web,
//   which asks the player and publishes it over WHIP; the answer comes back here. The game never sees the stream key.
// - Elsewhere, the C# core makes the WHIP request (TupicLive.PublishAsync) and passes the answer to TupicLive_Answer.
//
// States, read with TupicLive_State: idle, preparing, offer (TupicLive_Offer is ready; not hosted), publishing
// (hosted: waiting for the player and Live), connecting, live, stopped, and "failed: <reason>".
var TupicLiveLib = {
  $TupicLiveState: { state: 'idle', pc: null, stream: null, audio: null, host: null, playbackUrl: '' },

  $TupicLiveString: function (v) {
    var size = lengthBytesUTF8(v) + 1, buf = _malloc(size);
    stringToUTF8(v, buf, size);
    return buf;
  },

  $TupicLiveRelease__deps: ['$TupicLiveState'],
  $TupicLiveRelease: function () {
    var s = TupicLiveState;
    try { if (s.pc) s.pc.close(); } catch (e) {}
    try { if (s.stream) s.stream.getTracks().forEach(function (t) { t.stop(); }); } catch (e) {}
    try { if (s.audio) s.audio.close(); } catch (e) {}
    try { if (s.host) s.host.stop(); } catch (e) {}
    s.pc = null; s.stream = null; s.audio = null; s.host = null;
  },

  $TupicLivePrefer: function (transceiver, kind, mimeType) {
    var caps = RTCRtpSender.getCapabilities && RTCRtpSender.getCapabilities(kind);
    if (!caps || typeof transceiver.setCodecPreferences !== 'function') return;
    var wanted = caps.codecs.filter(function (c) { return c.mimeType.toLowerCase() === mimeType; });
    if (wanted.length === 0) throw new Error(mimeType + ' is not supported by this browser');
    if (kind === 'video') {
      var score = function (c) {
        var f = c.sdpFmtpLine || '';
        return (/packetization-mode=1/.test(f) ? 2 : 0) + (/profile-level-id=42e01f/.test(f) ? 1 : 0);
      };
      wanted.sort(function (a, b) { return score(b) - score(a); });
      var helpers = caps.codecs.filter(function (c) { return /\/(rtx|red|ulpfec)$/i.test(c.mimeType); });
      transceiver.setCodecPreferences(wanted.concat(helpers));
    } else {
      transceiver.setCodecPreferences(wanted.concat(caps.codecs.filter(function (c) { return wanted.indexOf(c) < 0; })));
    }
  },

  TupicLive_Start__deps: ['$TupicLiveState', '$TupicLiveRelease', '$TupicLivePrefer'],
  TupicLive_Hosted: function () {
    var host = window.__TUPIC_LIVE_HOST;
    return host && typeof host.publish === 'function' ? 1 : 0;
  },

  TupicLive_Start: function (fps, maxBitrateBps, hosted) {
    var s = TupicLiveState;
    if (['preparing', 'offer', 'publishing', 'connecting', 'live'].indexOf(s.state) >= 0) return 0;
    var canvas = Module.canvas;
    if (!canvas || !canvas.captureStream || typeof RTCPeerConnection === 'undefined') {
      s.state = 'failed: this browser cannot stream a canvas over WebRTC';
      return 0;
    }
    s.state = 'preparing';
    s.playbackUrl = '';
    var host = hosted ? window.__TUPIC_LIVE_HOST : null;
    if (hosted && !(host && typeof host.publish === 'function')) {
      s.state = 'failed: this page cannot stream the game to Tupic Live';
      return 0;
    }
    var fail = function (e) { TupicLiveRelease(); s.state = 'failed: ' + ((e && e.message) || e); };
    try {
      var stream = canvas.captureStream(fps > 0 ? fps : 30);
      var Ctx = window.AudioContext || window.webkitAudioContext;
      if (Ctx) {
        s.audio = new Ctx();
        var silence = s.audio.createConstantSource();
        silence.offset.value = 0;
        var dest = s.audio.createMediaStreamDestination();
        silence.connect(dest);
        silence.start();
        if (s.audio.resume) s.audio.resume();
        dest.stream.getAudioTracks().forEach(function (t) { stream.addTrack(t); });
      }
      s.stream = stream;
      var pc = new RTCPeerConnection({ bundlePolicy: 'max-bundle' });
      s.pc = pc;
      var video = stream.getVideoTracks()[0], audio = stream.getAudioTracks()[0];
      if (video) {
        var vt = pc.addTransceiver(video, { direction: 'sendonly', streams: [stream],
          sendEncodings: [{ maxBitrate: maxBitrateBps > 0 ? maxBitrateBps : 2500000 }] });
        var params = vt.sender.getParameters();
        params.degradationPreference = 'maintain-resolution';
        vt.sender.setParameters(params).catch(function () {});
        TupicLivePrefer(vt, 'video', 'video/h264');
      }
      if (audio) TupicLivePrefer(pc.addTransceiver(audio, { direction: 'sendonly', streams: [stream] }), 'audio', 'audio/opus');
      pc.onconnectionstatechange = function () {
        if (s.pc !== pc) return;
        if (pc.connectionState === 'connected') s.state = 'live';
        else if (pc.connectionState === 'failed' || pc.connectionState === 'disconnected') fail('the WebRTC connection ' + pc.connectionState);
      };
      pc.createOffer().then(function (offer) { return pc.setLocalDescription(offer); }).then(function () {
        return new Promise(function (resolve) {
          if (pc.iceGatheringState === 'complete') return resolve();
          var timer = setTimeout(resolve, 2000);
          pc.addEventListener('icegatheringstatechange', function () {
            if (pc.iceGatheringState === 'complete') { clearTimeout(timer); resolve(); }
          });
        });
      }).then(function () {
        if (s.pc !== pc) return;
        if (!host) { s.state = 'offer'; return; }
        s.state = 'publishing';
        s.host = host;
        return host.publish(pc.localDescription.sdp).then(function (answer) {
          if (s.pc !== pc) return;
          s.playbackUrl = answer.playbackUrl || '';
          s.state = 'connecting';
          return pc.setRemoteDescription({ type: 'answer', sdp: answer.sdp });
        });
      }).catch(function (e) { if (s.pc === pc) fail(e); });
      return 1;
    } catch (e) {
      fail(e);
      return 0;
    }
  },

  TupicLive_State__deps: ['$TupicLiveState', '$TupicLiveString'],
  TupicLive_State: function () { return TupicLiveString(TupicLiveState.state); },

  TupicLive_PlaybackUrl__deps: ['$TupicLiveState', '$TupicLiveString'],
  TupicLive_PlaybackUrl: function () { return TupicLiveString(TupicLiveState.playbackUrl || ''); },

  TupicLive_Offer__deps: ['$TupicLiveState', '$TupicLiveString'],
  TupicLive_Offer: function () {
    var pc = TupicLiveState.pc;
    return TupicLiveString(pc && pc.localDescription ? pc.localDescription.sdp : '');
  },

  TupicLive_Answer__deps: ['$TupicLiveState', '$TupicLiveRelease'],
  TupicLive_Answer: function (sdpPtr) {
    var s = TupicLiveState, pc = s.pc;
    if (!pc || s.state !== 'offer') return;
    s.state = 'connecting';
    pc.setRemoteDescription({ type: 'answer', sdp: UTF8ToString(sdpPtr) }).catch(function (e) {
      TupicLiveRelease();
      s.state = 'failed: ' + ((e && e.message) || e);
    });
  },

  TupicLive_Stop__deps: ['$TupicLiveState', '$TupicLiveRelease'],
  TupicLive_Stop: function () {
    TupicLiveRelease();
    TupicLiveState.state = 'stopped';
  }
};

mergeInto(LibraryManager.library, TupicLiveLib);

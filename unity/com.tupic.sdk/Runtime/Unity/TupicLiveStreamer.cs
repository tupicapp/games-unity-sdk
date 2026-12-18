// Drop next to TupicGame: streams the game canvas to Tupic Live over WebRTC (WebGL builds only). StartStreaming reads
// the user's Live stream (or takes a WHIP URL it is given), the browser makes the offer (TupicLive.jslib), the core
// sends it to Live's WHIP endpoint, and the answer completes the connection. Live needs the user's own IAM token to
// look the stream up; a game in the Tupic play frame holds only a games-core play token, so there the WHIP URL must be
// passed in.
using System;
using System.Runtime.InteropServices;
using Tupic.Core;
using UnityEngine;

namespace Tupic.Unity
{
    [RequireComponent(typeof(TupicGame))]
    public sealed class TupicLiveStreamer : MonoBehaviour
    {
        [Tooltip("Frames per second captured from the canvas.")]
        public int fps = 30;
        [Tooltip("Upper bound for the video bitrate, in bits per second.")]
        public int maxVideoBitrate = 2500000;
        [Tooltip("Name of the Live stream made for the user when they have none.")]
        public string streamName = "Tupic Game";

        /// <summary>connecting while starting, live once Live receives the video, idle otherwise.</summary>
        public string State { get; private set; } = "idle";
        public bool IsLive => State == "live";
        /// <summary>Where the stream is watched, when Live gave one (only when the stream was looked up here).</summary>
        public string PlaybackUrl { get; private set; }
        public event Action Started;
        public event Action<string> Failed;
        public event Action Stopped;

        TupicGame _game;
        string _whipUrl;
        TupicWhipSession _session;
        bool _publishing;

#if UNITY_WEBGL && !UNITY_EDITOR
        [DllImport("__Internal")] static extern int TupicLive_Start(int fps, int maxBitrateBps);
        [DllImport("__Internal")] static extern string TupicLive_State();
        [DllImport("__Internal")] static extern string TupicLive_Offer();
        [DllImport("__Internal")] static extern void TupicLive_Answer(string sdp);
        [DllImport("__Internal")] static extern void TupicLive_Stop();
        static readonly bool Supported = true;
#else
        static int TupicLive_Start(int fps, int maxBitrateBps) => 0;
        static string TupicLive_State() => "idle";
        static string TupicLive_Offer() => "";
        static void TupicLive_Answer(string sdp) { }
        static void TupicLive_Stop() { }
        static readonly bool Supported = false;
#endif

        void Awake() { _game = GetComponent<TupicGame>(); }

        /// <summary>Starts streaming. whipUrl: a WHIP endpoint obtained elsewhere (e.g. from the host page); null looks
        /// the user's stream up on Live, which needs a signed-in IAM user.</summary>
        public async void StartStreaming(string whipUrl = null)
        {
            if (State != "idle") return;
            if (!Supported) { Fail("WebRTC streaming is only available in WebGL builds"); return; }
            State = "connecting";
            try
            {
                if (string.IsNullOrEmpty(whipUrl))
                {
                    _game.RefreshHostToken();
                    var stream = await _game.Client.Live.GetStreamAsync(streamName);
                    whipUrl = stream.WhipUrl;
                    PlaybackUrl = stream.PlaybackUrl;
                }
                if (State != "connecting") return; // stopped while looking the stream up
                _whipUrl = whipUrl;
                if (TupicLive_Start(fps, maxVideoBitrate) == 0) Fail(BrowserFailure());
            }
            catch (Exception e) { Fail(TupicLog.Redact(e.Message)); }
        }

        public async void StopStreaming()
        {
            if (State == "idle") return;
            TupicLive_Stop();
            var session = _session;
            Reset();
            Stopped?.Invoke();
            try { await _game.Client.Live.UnpublishAsync(session); }
            catch (Exception e) { Debug.LogWarning("[Tupic] " + TupicLog.Redact(e.Message)); }
        }

        void Update()
        {
            if (State == "idle") return;
            var browser = TupicLive_State();
            if (browser.StartsWith("failed", StringComparison.Ordinal)) { Fail(BrowserFailure(browser)); return; }
            if (browser == "offer" && !_publishing && _session == null && _whipUrl != null) Publish(TupicLive_Offer());
            else if (browser == "live" && State != "live") { State = "live"; Started?.Invoke(); }
        }

        async void Publish(string offer)
        {
            _publishing = true;
            try
            {
                var session = await _game.Client.Live.PublishAsync(_whipUrl, offer);
                if (State != "connecting") { await _game.Client.Live.UnpublishAsync(session); return; }
                _session = session;
                TupicLive_Answer(session.AnswerSdp);
            }
            catch (Exception e) { Fail(TupicLog.Redact(e.Message)); }
            finally { _publishing = false; }
        }

        void OnDestroy() { if (State != "idle") StopStreaming(); }

        void Fail(string reason)
        {
            TupicLive_Stop();
            var session = _session;
            Reset();
            Debug.LogWarning("[Tupic] Live: " + reason);
            Failed?.Invoke(reason);
            if (session != null) _ = _game.Client.Live.UnpublishAsync(session);
        }

        void Reset()
        {
            State = "idle";
            _whipUrl = null;
            _session = null;
        }

        static string BrowserFailure(string state = null)
        {
            state ??= TupicLive_State();
            return state.StartsWith("failed: ", StringComparison.Ordinal) ? state.Substring(8) : "the browser could not start streaming";
        }
    }
}

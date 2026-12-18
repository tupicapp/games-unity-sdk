// Drop next to TupicGame: streams the game canvas to Tupic Live over WebRTC (WebGL builds only). The browser makes the
// offer (TupicLive.jslib). In the Tupic play frame, games-web asks the player and publishes it to their Live stream:
// the game never sees the stream key or the player's token. Elsewhere, StartStreaming reads the user's Live stream
// (which needs their own IAM sign-in) or takes a WHIP URL it is given, and the core makes the WHIP request.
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
        /// <summary>Where the stream is watched, when Live gave one.</summary>
        public string PlaybackUrl { get; private set; }
        public event Action Started;
        public event Action<string> Failed;
        public event Action Stopped;

        TupicGame _game;
        string _whipUrl;
        TupicWhipSession _session;
        bool _publishing;
        bool _hosted;

#if UNITY_WEBGL && !UNITY_EDITOR
        [DllImport("__Internal")] static extern int TupicLive_Hosted();
        [DllImport("__Internal")] static extern int TupicLive_Start(int fps, int maxBitrateBps, int hosted);
        [DllImport("__Internal")] static extern string TupicLive_PlaybackUrl();
        [DllImport("__Internal")] static extern string TupicLive_State();
        [DllImport("__Internal")] static extern string TupicLive_Offer();
        [DllImport("__Internal")] static extern void TupicLive_Answer(string sdp);
        [DllImport("__Internal")] static extern void TupicLive_Stop();
        static readonly bool Supported = true;
#else
        static int TupicLive_Hosted() => 0;
        static int TupicLive_Start(int fps, int maxBitrateBps, int hosted) => 0;
        static string TupicLive_PlaybackUrl() => "";
        static string TupicLive_State() => "idle";
        static string TupicLive_Offer() => "";
        static void TupicLive_Answer(string sdp) { }
        static void TupicLive_Stop() { }
        static readonly bool Supported = false;
#endif

        void Awake() { _game = GetComponent<TupicGame>(); }

        /// <summary>Starts streaming. In the Tupic play frame the page publishes for the game (after the player allows
        /// it). Elsewhere: whipUrl, a WHIP endpoint obtained some other way, or null to look the user's stream up on Live,
        /// which needs a signed-in IAM user.</summary>
        public async void StartStreaming(string whipUrl = null)
        {
            if (State != "idle") return;
            if (!Supported) { Fail("WebRTC streaming is only available in WebGL builds"); return; }
            State = "connecting";
            if (string.IsNullOrEmpty(whipUrl) && TupicLive_Hosted() == 1)
            {
                _hosted = true;
                if (TupicLive_Start(fps, maxVideoBitrate, 1) == 0) Fail(BrowserFailure());
                return;
            }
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
                if (TupicLive_Start(fps, maxVideoBitrate, 0) == 0) Fail(BrowserFailure());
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
            if (browser == "offer" && !_hosted && !_publishing && _session == null && _whipUrl != null) Publish(TupicLive_Offer());
            else if (browser == "live" && State != "live")
            {
                if (_hosted) PlaybackUrl = TupicLive_PlaybackUrl();
                State = "live";
                Started?.Invoke();
            }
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
            _hosted = false;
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

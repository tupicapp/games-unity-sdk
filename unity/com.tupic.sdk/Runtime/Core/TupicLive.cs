// Tupic SDK core: streaming a game to Tupic Live over WebRTC. The game talks to Live v3 itself: it reads the user's
// stream (or makes one), then publishes to the stream's WHIP URL (an SDP offer in, an SDP answer out) and deletes the
// WHIP session to stop. games-core is not involved. The media itself (the peer connection) belongs to the platform:
// the WebGL build does it in the browser (TupicLive.jslib, TupicLiveStreamer); another engine brings its own WebRTC.
// The WHIP URL carries the stream key, so it is a credential: it is never logged or put in an error message.
using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Tupic.Core
{
    /// <summary>A Live v3 stream of the signed-in user.</summary>
    public sealed class TupicLiveStream
    {
        public string Id;
        public string ChannelId;
        public string Name;
        public string Status;
        /// <summary>Where the game is watched (HLS), once Live has an output; null until then.</summary>
        public string PlaybackUrl;
        /// <summary>The WHIP endpoint. It holds the stream key: a credential, never log it.</summary>
        public string WhipUrl;

        public override string ToString() => $"Live stream {Id} on channel {ChannelId} ({Status})";
    }

    /// <summary>A published WHIP session: the answer for the peer connection and the URL that ends it.</summary>
    public sealed class TupicWhipSession
    {
        public string AnswerSdp;
        /// <summary>The WHIP resource; DELETE ends the session. Derived from the WHIP URL: never log it.</summary>
        public string ResourceUrl;
    }

    public sealed class TupicLive
    {
        readonly TupicEnvironment _env;
        readonly TupicApi _api;

        internal TupicLive(TupicEnvironment env, TupicApi api) { _env = env; _api = api; }

        /// <summary>The user's Live stream: the first one they have, or a new one named <paramref name="name"/>.
        /// Needs the user's own IAM token (Live does not take a games-core play token).</summary>
        public async Task<TupicLiveStream> GetStreamAsync(string name, CancellationToken ct = default)
        {
            var r = await _api.SendAsync(new HttpRequestSpec { Method = "GET", Url = _env.LiveApi + "/streams" }, ct);
            if (!r.Ok) throw TupicApiException.From("Live streams", r);
            List<object> streams;
            try { streams = Json.Parse(r.Text) as List<object>; }
            catch (FormatException) { streams = null; }
            if (streams == null) throw new TupicApiException("Live streams returned a response that is not a JSON array", r.Status);

            var stream = streams.Count > 0 ? streams[0] as Dictionary<string, object> : null;
            if (stream == null)
                stream = await _api.JsonAsync("Live stream create", "POST", _env.LiveApi + "/streams",
                    new Dictionary<string, object> { ["name"] = string.IsNullOrWhiteSpace(name) ? "Tupic Game" : name }, ct);

            var result = new TupicLiveStream
            {
                Id = stream.Str("id"),
                ChannelId = stream.Str("channel_id"),
                Name = stream.Str("name"),
                Status = stream.Str("status"),
                PlaybackUrl = stream.Str("output_url"),
                WhipUrl = stream.Obj("ingest").Str("webrtc"),
            };
            if (string.IsNullOrEmpty(result.WhipUrl))
                throw new TupicApiException("Live gave this stream no WebRTC ingest URL", r.Status);
            return result;
        }

        /// <summary>Sends the peer connection's offer (ICE gathered, not trickled) to the WHIP URL and returns the
        /// answer. No bearer token: the stream key in the URL is the WHIP credential.</summary>
        public async Task<TupicWhipSession> PublishAsync(string whipUrl, string offerSdp, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(whipUrl) || !Uri.TryCreate(whipUrl, UriKind.Absolute, out var endpoint) ||
                (endpoint.Scheme != "https" && !(endpoint.Scheme == "http" && endpoint.IsLoopback)))
                throw new ArgumentException("whipUrl must be an absolute https URL.", nameof(whipUrl));
            if (string.IsNullOrWhiteSpace(offerSdp)) throw new ArgumentException("offerSdp is required.", nameof(offerSdp));

            var r = await _api.Http.SendAsync(new HttpRequestSpec
            {
                Method = "POST", Url = whipUrl, Body = Encoding.UTF8.GetBytes(offerSdp), ContentType = "application/sdp",
            }, ct);
            if (r.Status == 409) throw new TupicApiException("Live publish failed (409): this stream is already being published", 409);
            if (r.Status != 201) throw new TupicApiException($"Live publish failed ({r.Status})", r.Status);
            if (!r.Headers.TryGetValue("Location", out var location) || string.IsNullOrWhiteSpace(location))
                throw new TupicApiException("Live publish answered without a Location header", r.Status);
            var answer = r.Text;
            if (string.IsNullOrWhiteSpace(answer)) throw new TupicApiException("Live publish answered without an SDP answer", r.Status);
            TupicLog.Info("Tupic Live: WHIP session started");
            return new TupicWhipSession { AnswerSdp = answer, ResourceUrl = new Uri(endpoint, location).ToString() };
        }

        /// <summary>Ends a WHIP session. Best effort: Live also ends it when the peer connection goes away.</summary>
        public async Task UnpublishAsync(TupicWhipSession session, CancellationToken ct = default)
        {
            if (session == null || string.IsNullOrEmpty(session.ResourceUrl)) return;
            var r = await _api.Http.SendAsync(new HttpRequestSpec { Method = "DELETE", Url = session.ResourceUrl }, ct);
            TupicLog.Info(r.Ok || r.Status == 404 ? "Tupic Live: WHIP session ended" : $"Tupic Live: ending the WHIP session answered {r.Status}");
        }
    }
}

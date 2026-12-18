using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Tupic.Core;
using Xunit;

public class ServicesTests
{
    static readonly TupicEnvironment Env = TupicEnvironment.Local("games-unity");
    const string Game = "g-1";

    static async Task<(TupicClient client, FakeTransport t)> Client(Action<FakeTransport> routes = null)
    {
        var t = new FakeTransport().On("POST", Env.TokenEndpoint, 200,
            new Dictionary<string, object> { ["access_token"] = "user-at", ["expires_in"] = 300, ["refresh_token"] = "rt" });
        routes?.Invoke(t);
        var client = new TupicClient(Env, t, Game);
        await client.Auth.LoginWithPasswordForTestsAsync("u", "p");
        return (client, t);
    }

    static string Bearer(HttpRequestSpec r) => r.Headers.TryGetValue("Authorization", out var v) ? v : null;

    // ── Games: scores, leaderboard, analytics (mirrors game-sdk.js / analytics.js) ──
    [Fact]
    public async Task ScoreIsSubmittedToGamesCoreWithTheUserToken()
    {
        var (c, t) = await Client(f => f.On("POST", Env.GamesApi + "/games/g-1/scores", 201,
            new Dictionary<string, object> { ["id"] = "s1", ["score"] = 120, ["level"] = 3, ["rank"] = 0 }));
        var r = await c.Games.SubmitScoreAsync(120, 3, "jane");
        var req = t.Requests.Last();
        Assert.Equal("Bearer user-at", Bearer(req));
        var body = FakeTransport.JsonBody(req);
        Assert.Equal(120L, body["score"]);
        Assert.Equal(3L, body["level"]);
        Assert.Equal("jane", body["username"]);
        Assert.Equal(c.Analytics.SessionId, body["session_id"]);
        Assert.Equal("s1", r.Str("id"));
    }

    [Fact]
    public async Task AnalyticsUsesTheEventNamesGamesCoreAccepts()
    {
        var (c, t) = await Client(f => f.On("POST", Env.GamesApi + "/analytics/event", 200));
        await c.Analytics.GameStartAsync();
        await c.Analytics.LevelCompleteAsync(2, 300);
        await c.Analytics.ScoreUpdateAsync(310);
        await c.Analytics.GameEndAsync(310, 2, "gameover");
        var sent = t.Requests.Where(r => r.Url.EndsWith("/analytics/event")).Select(FakeTransport.JsonBody).ToList();
        Assert.Equal(new[] { "game_start", "level_complete", "score_update", "game_end" }, sent.Select(e => e.Str("event")));
        Assert.All(sent, e => { Assert.Equal(Game, e.Str("game_id")); Assert.Equal(c.Analytics.SessionId, e.Str("session_id")); Assert.Equal("unity", e.Str("platform")); });
        Assert.Equal("gameover", sent[3].Obj("data").Str("reason"));
        await Assert.ThrowsAsync<ArgumentException>(() => c.Analytics.TrackAsync("level_start"));
    }

    // ── Insights: called with the signed-in user's token (never a service secret in a game) ──
    [Fact]
    public async Task InsightsCultureCallsUseTheUserToken()
    {
        var (c, t) = await Client(f => f
            .On("GET", Env.InsightsApi + "/geography/countries/AE/calendar", 200, new Dictionary<string, object> { ["calendar"] = new List<object>() })
            .On("GET", Env.InsightsApi + "/themes/country/AE", 200, new Dictionary<string, object> { ["themes"] = new List<object>() })
            .On("POST", Env.InsightsApi + "/game/register", 201, new Dictionary<string, object> { ["status"] = "registered" }));
        await c.Insights.GetCalendarAsync("AE");
        await c.Insights.GetThemeAsync("ae");
        var reg = await c.Insights.RegisterGameAsync("Runner", "runner", "AE", "https://games.tupic.app/games/g-1", new[] { "https://storage/x.png" });
        Assert.All(t.Requests.Skip(1), r => Assert.Equal("Bearer user-at", Bearer(r)));
        var body = FakeTransport.JsonBody(t.Requests.Last());
        Assert.Equal(Game, body["game_id"]);
        Assert.Equal("unity", body.Obj("metadata").Str("engine"));
        Assert.Equal("registered", reg.Str("status"));
    }

    [Fact]
    public void DefaultRegionComesFromTheDeviceCulture() =>
        Assert.Equal("AE", TupicInsights.RegionFromCulture("ar-AE"));

    [Fact]
    public async Task InsightsNotFoundIsNullNotAnError()
    {
        var (c, _) = await Client(f => f.On("GET", Env.InsightsApi + "/themes/country/ZZ", 404, new Dictionary<string, object> { ["error"] = "no theme for country" }));
        Assert.Null(await c.Insights.GetThemeAsync("ZZ"));
    }

    // ── Chain: read-only; rewards are decided server-side, never by the game ──
    [Fact]
    public async Task ChainIsReadOnly()
    {
        var (c, t) = await Client(f => f.On("GET", Env.ChainApi + "/rewards/types", 200, new Dictionary<string, object> { ["types"] = new List<object>() }));
        await c.Chain.GetRewardTypesAsync();
        Assert.Equal(Env.ChainApi + "/rewards/types", t.Requests.Last().Url);
        var methods = typeof(TupicChain).GetMethods().Where(m => m.DeclaringType == typeof(TupicChain)).Select(m => m.Name).ToList();
        Assert.DoesNotContain(methods, m => m.IndexOf("Distribute", StringComparison.OrdinalIgnoreCase) >= 0
                                         || m.IndexOf("Mint", StringComparison.OrdinalIgnoreCase) >= 0
                                         || m.IndexOf("Transfer", StringComparison.OrdinalIgnoreCase) >= 0);
    }

    [Fact]
    public async Task ChainAddressIsValidated()
    {
        var (c, _) = await Client();
        await Assert.ThrowsAsync<ArgumentException>(() => c.Chain.GetRewardStatsAsync("../admin"));
    }

    // ── Assets: every game asset goes to assets-core (create + presigned upload) ──
    [Fact]
    public async Task UploadCreatesTheAssetThenPutsTheBytes()
    {
        var (c, t) = await Client(f => f
            .On("POST", Env.AssetsApi + "/assets", 201, new Dictionary<string, object>
            {
                ["asset"] = new Dictionary<string, object> { ["id"] = "a-1", ["url"] = "https://storage.tupic.app/x/file.png" },
                ["upload_url"] = "https://storage.tupic.app/presigned?sig=1",
                ["upload_content_type"] = "image/png",
            })
            .On("PUT", "https://storage.tupic.app/presigned", 200));
        var png = new byte[] { 0x89, 0x50, 0x4E, 0x47, 1, 2, 3 };
        var a = await c.Assets.UploadAsync(png, "hero.png", "image/png");
        var create = t.Requests.First(r => r.Method == "POST" && r.Url == Env.AssetsApi + "/assets");
        var body = FakeTransport.JsonBody(create);
        Assert.Equal("image/png", body["mime_type"]);
        Assert.Equal("games", body["service"]);
        Assert.Equal("games-unity", body["source_client"]);
        Assert.Equal("Bearer user-at", Bearer(create));
        var put = t.Requests.Last();
        Assert.Equal("PUT", put.Method);
        Assert.Equal("image/png", put.ContentType);
        Assert.Null(Bearer(put));
        Assert.Equal(png, put.Body);
        Assert.Equal("a-1", a.AssetId);
        Assert.Equal("https://storage.tupic.app/x/file.png", a.Url);
        Assert.Equal(TupicAssets.Sha256Hex(png), a.Sha256);
    }

    [Fact]
    public async Task UnsupportedFormatIsAClearError()
    {
        var (c, _) = await Client(f => f.On("POST", Env.AssetsApi + "/assets", 422, new Dictionary<string, object> { ["message"] = "unsupported upload media" }));
        var e = await Assert.ThrowsAsync<TupicApiException>(() => c.Assets.UploadAsync(new byte[] { 1 }, "m.gltf", "model/gltf+json"));
        Assert.Contains("422", e.Message);
    }

    [Fact]
    public void ManifestRoundTrips()
    {
        var m = new AssetManifest { GameId = Game };
        m.Entries["player"] = new AssetRef { AssetId = "a1", Url = "https://s/p.png", MimeType = "image/png", Sha256 = "ab", SourcePath = "Assets/Art/p.png" };
        var back = AssetManifest.FromJson(m.ToJson());
        Assert.Equal("a1", back.Entries["player"].AssetId);
        Assert.Equal("Assets/Art/p.png", back.Entries["player"].SourcePath);
    }

    // ── Live: the game reads its stream from Live v3 and publishes over WebRTC (WHIP); games-core is not involved ──
    const string Whip = "https://live-stream.tupic.app/whip/live/ch-1/sk-secret";

    static Dictionary<string, object> LiveStream(string id = "s-1", string whip = Whip) => new Dictionary<string, object>
    {
        ["id"] = id, ["channel_id"] = "ch-1", ["name"] = "Runner", ["status"] = "stopped", ["stream_key"] = "ch-1/sk-secret",
        ["output_url"] = "https://storage.tupic.app/live/s-1/stream.m3u8",
        ["ingest"] = whip == null ? null : new Dictionary<string, object> { ["rtmp"] = "rtmp://x/live/ch-1/sk-secret", ["webrtc"] = whip },
    };

    static HttpResult WhipAnswer(int status, string location, string sdp = "v=0 answer")
    {
        var r = FakeTransport.Reply(status, sdp);
        if (location != null) r.Headers["Location"] = location;
        return r;
    }

    [Fact]
    public async Task LiveUsesTheUsersFirstStreamWithTheirToken()
    {
        var (c, t) = await Client(f => f.On("GET", Env.LiveApi + "/streams", 200, new List<object> { LiveStream(), LiveStream("s-2") }));
        var s = await c.Live.GetStreamAsync("Runner");
        Assert.Equal("Bearer user-at", Bearer(t.Requests.Last()));
        Assert.Equal("https://api.tupic.app/live/v3/streams", t.Requests.Last().Url);
        Assert.Equal("s-1", s.Id);
        Assert.Equal("ch-1", s.ChannelId);
        Assert.Equal(Whip, s.WhipUrl);
        Assert.Equal("https://storage.tupic.app/live/s-1/stream.m3u8", s.PlaybackUrl);
        Assert.DoesNotContain(t.Requests, r => r.Method == "POST" && r.Url.StartsWith(Env.LiveApi));
        Assert.DoesNotContain("sk-secret", s.ToString());
        Assert.DoesNotContain(t.Requests, r => r.Url.StartsWith(Env.GamesApi));
    }

    [Fact]
    public async Task LiveMakesAStreamWhenTheUserHasNone()
    {
        var (c, t) = await Client(f => f
            .On("GET", Env.LiveApi + "/streams", 200, new List<object>())
            .On("POST", Env.LiveApi + "/streams", 201, LiveStream()));
        var s = await c.Live.GetStreamAsync("Runner");
        var create = t.Requests.Last();
        Assert.Equal("Runner", FakeTransport.JsonBody(create)["name"]);
        Assert.Equal("Bearer user-at", Bearer(create));
        Assert.Equal(Whip, s.WhipUrl);
    }

    [Fact]
    public async Task LiveRefusesAStreamWithoutAWebRtcIngest()
    {
        var (c, _) = await Client(f => f.On("GET", Env.LiveApi + "/streams", 200, new List<object> { LiveStream(whip: null) }));
        var e = await Assert.ThrowsAsync<TupicApiException>(() => c.Live.GetStreamAsync("Runner"));
        Assert.Contains("WebRTC", e.Message);
    }

    [Fact]
    public async Task PublishSendsTheOfferToWhipWithoutABearerAndKeepsTheKeyOutOfLogs()
    {
        var (c, t) = await Client(f => f.On("POST", Whip, _ => WhipAnswer(201, "/whip/live/ch-1/sk-secret/session-9")));
        string logged = "";
        TupicLog.Sink = m => logged += m + "\n";
        var session = await c.Live.PublishAsync(Whip, "v=0 offer");
        var req = t.Requests.Last();
        Assert.Null(Bearer(req));
        Assert.Equal("application/sdp", req.ContentType);
        Assert.Equal("v=0 offer", Encoding.UTF8.GetString(req.Body));
        Assert.Equal("v=0 answer", session.AnswerSdp);
        Assert.Equal("https://live-stream.tupic.app/whip/live/ch-1/sk-secret/session-9", session.ResourceUrl);
        Assert.DoesNotContain("sk-secret", logged);

        t.On("DELETE", session.ResourceUrl, 200);
        await c.Live.UnpublishAsync(session);
        Assert.Equal("DELETE", t.Requests.Last().Method);
        Assert.Null(Bearer(t.Requests.Last()));
        Assert.DoesNotContain("sk-secret", logged);
    }

    [Fact]
    public async Task PublishFailuresNeverQuoteTheWhipUrl()
    {
        var (c, _) = await Client(f => f
            .On("POST", Whip, _ => WhipAnswer(409, null, "conflict at " + Whip))
            .On("POST", "https://live-stream.tupic.app/whip/live/ch-1/no-location", _ => WhipAnswer(201, null)));
        var busy = await Assert.ThrowsAsync<TupicApiException>(() => c.Live.PublishAsync(Whip, "v=0 offer"));
        Assert.Equal(409, busy.Status);
        Assert.DoesNotContain("sk-secret", busy.Message);
        var noLocation = await Assert.ThrowsAsync<TupicApiException>(() =>
            c.Live.PublishAsync("https://live-stream.tupic.app/whip/live/ch-1/no-location", "v=0 offer"));
        Assert.Contains("Location", noLocation.Message);
        await Assert.ThrowsAsync<ArgumentException>(() => c.Live.PublishAsync("http://live-stream.tupic.app/whip/x", "v=0 offer"));
        await Assert.ThrowsAsync<ArgumentException>(() => c.Live.PublishAsync(Whip, " "));
    }
}

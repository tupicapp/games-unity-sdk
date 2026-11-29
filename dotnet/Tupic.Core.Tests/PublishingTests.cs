using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Tupic.Core;
using Xunit;

/// <summary>Publishing from a tool: device sign-in, the user's games, a new upload game, the build, review.</summary>
public class PublishingTests
{
    static readonly TupicEnvironment Env = TupicEnvironment.Remote("development", "tupic.dev", allowRemote: true);
    const string Device = "https://iam.tupic.dev/realms/tupic/protocol/openid-connect/auth/device";
    const string Token = "https://iam.tupic.dev/realms/tupic/protocol/openid-connect/token";
    const string Games = "https://api.tupic.dev/games/api/v1";

    static Dictionary<string, object> Tokens() =>
        new Dictionary<string, object> { ["access_token"] = "dev-at", ["refresh_token"] = "dev-rt", ["expires_in"] = 300 };

    static FakeTransport DeviceRoutes(params HttpResult[] polls)
    {
        var queue = new Queue<HttpResult>(polls);
        return new FakeTransport()
            .On("POST", Device, 200, new Dictionary<string, object>
            {
                ["device_code"] = "dc-1", ["user_code"] = "ABCD-EFGH", ["verification_uri"] = "https://iam.tupic.dev/realms/tupic/device",
                ["verification_uri_complete"] = "https://iam.tupic.dev/realms/tupic/device?user_code=ABCD-EFGH",
                ["interval"] = 5, ["expires_in"] = 600,
            })
            .On("POST", Token, _ => queue.Count > 0 ? queue.Dequeue() : FakeTransport.Reply(200, Tokens()));
    }

    static (TupicPublishing p, List<TimeSpan> waits) Publishing(FakeTransport t)
    {
        var p = new TupicPublishing(Env, t);
        var waits = new List<TimeSpan>();
        p.Auth.Delay = (span, ct) => { waits.Add(span); return Task.CompletedTask; };
        return (p, waits);
    }

    static async Task<(TupicPublishing p, FakeTransport t)> SignedIn(Action<FakeTransport> routes)
    {
        var t = DeviceRoutes();
        routes(t);
        var (p, _) = Publishing(t);
        await p.Auth.CompleteDeviceLoginAsync(await p.Auth.BeginDeviceLoginAsync());
        return (p, t);
    }

    static string Bearer(HttpRequestSpec r) => r.Headers.TryGetValue("Authorization", out var v) ? v : null;

    [Fact]
    public async Task DeviceSignInWaitsWhilePendingAndSlowsDownWhenAsked()
    {
        var t = DeviceRoutes(
            FakeTransport.Reply(400, new Dictionary<string, object> { ["error"] = "authorization_pending" }),
            FakeTransport.Reply(400, new Dictionary<string, object> { ["error"] = "slow_down" }));
        var (p, waits) = Publishing(t);
        var login = await p.Auth.BeginDeviceLoginAsync();
        Assert.Equal("ABCD-EFGH", login.UserCode);
        Assert.StartsWith("https://iam.tupic.dev/", login.VerificationUriComplete);
        Assert.Equal("games-unity", FakeTransport.Form(t.Requests[0])["client_id"]);

        var tokens = await p.Auth.CompleteDeviceLoginAsync(login);
        Assert.Equal("dev-at", tokens.AccessToken);
        Assert.True(p.Auth.IsSignedIn);
        Assert.Equal(new[] { 5, 5, 10 }, waits.Select(w => (int)w.TotalSeconds));
        var poll = FakeTransport.Form(t.Requests.Last());
        Assert.Equal("urn:ietf:params:oauth:grant-type:device_code", poll["grant_type"]);
        Assert.Equal("dc-1", poll["device_code"]);
    }

    [Theory]
    [InlineData("access_denied", "declined")]
    [InlineData("expired_token", "timed out")]
    [InlineData("invalid_client", "Sign-in failed")]
    public async Task DeviceSignInStopsOnAFinalAnswer(string error, string message)
    {
        var (p, _) = Publishing(DeviceRoutes(FakeTransport.Reply(400, new Dictionary<string, object> { ["error"] = error })));
        var e = await Assert.ThrowsAsync<TupicApiException>(async () => await p.Auth.CompleteDeviceLoginAsync(await p.Auth.BeginDeviceLoginAsync()));
        Assert.Contains(message, e.Message);
        Assert.False(p.Auth.IsSignedIn);
    }

    [Fact]
    public async Task DeviceSignInNeedsAClientWithTheDeviceGrant()
    {
        var t = new FakeTransport().On("POST", Device, 401, new Dictionary<string, object> { ["error"] = "unauthorized_client" });
        var e = await Assert.ThrowsAsync<TupicApiException>(() => new TupicPublishing(Env, t).Auth.BeginDeviceLoginAsync());
        Assert.Contains("device grant", e.Message);
    }

    [Fact]
    public async Task ASignInPageThatIsNotHttpsIsRefused()
    {
        var t = new FakeTransport().On("POST", Device, 200, new Dictionary<string, object>
            { ["device_code"] = "d", ["verification_uri_complete"] = "javascript:alert(1)" });
        await Assert.ThrowsAsync<TupicApiException>(() => new TupicPublishing(Env, t).Auth.BeginDeviceLoginAsync());
    }

    [Fact]
    public async Task ListsTheUsersGames()
    {
        var (p, t) = await SignedIn(f => f.On("GET", Games + "/games", 200, new Dictionary<string, object>
        {
            ["games"] = new List<object>
            {
                new Dictionary<string, object> { ["id"] = "g1", ["name"] = "Stars", ["status"] = "draft", ["is_public"] = false, ["template_key"] = "upload_unity_webgl" },
                new Dictionary<string, object> { ["id"] = "g2", ["name"] = "Runner", ["status"] = "public", ["is_public"] = true, ["template_key"] = "html5_runner_v1" },
                new Dictionary<string, object> { ["name"] = "no id" },
            },
        }));
        var games = await p.ListGamesAsync();
        Assert.Equal(new[] { "g1", "g2" }, games.Select(g => g.Id));
        Assert.True(games[0].IsUnityUpload);
        Assert.True(games[1].IsPublic);
        Assert.Equal("Bearer dev-at", Bearer(t.Requests.Last()));
    }

    [Fact]
    public async Task CreatesAGameFromTheUnityUploadTemplate()
    {
        var (p, t) = await SignedIn(f => f.On("POST", Games + "/games", 201, new Dictionary<string, object>
            { ["game"] = new Dictionary<string, object> { ["id"] = "g9", ["name"] = "Stars", ["status"] = "draft" } }));
        var game = await p.CreateGameAsync("  Stars ");
        Assert.Equal("g9", game.Id);
        var body = FakeTransport.JsonBody(t.Requests.Last());
        Assert.Equal("Stars", body["name"]);
        Assert.Equal("upload_unity_webgl", body["template_key"]);
        await Assert.ThrowsAsync<ArgumentException>(() => p.CreateGameAsync(" "));
    }

    [Fact]
    public async Task UploadsTheZipAsAMultipartFileField()
    {
        var zip = Encoding.ASCII.GetBytes("PK\u0003\u0004 the build");
        float last = -1;
        var (p, t) = await SignedIn(f => f.On("POST", Games + "/games/g9/unity-build", 201,
            new Dictionary<string, object> { ["build_id"] = "b1", ["version"] = 3 }));
        var result = await p.UploadUnityBuildAsync("g9", zip, x => last = x);
        Assert.Equal("b1", result.BuildId);
        Assert.Equal(3L, result.Version);

        var req = t.Requests.Last();
        Assert.Equal("Bearer dev-at", Bearer(req));
        Assert.StartsWith("multipart/form-data; boundary=", req.ContentType);
        Assert.NotNull(req.UploadProgress);
        var boundary = req.ContentType.Substring("multipart/form-data; boundary=".Length);
        var text = Encoding.ASCII.GetString(req.Body);
        Assert.StartsWith("--" + boundary + "\r\nContent-Disposition: form-data; name=\"file\"; filename=\"tupic-unity-webgl.zip\"\r\n" +
                          "Content-Type: application/zip\r\n\r\nPK", text);
        Assert.EndsWith("the build\r\n--" + boundary + "--\r\n", text);
    }

    [Fact]
    public async Task RefusesWhatIsNotAPackage()
    {
        var (p, _) = await SignedIn(f => { });
        await Assert.ThrowsAsync<ArgumentException>(() => p.UploadUnityBuildAsync("g9", Array.Empty<byte>()));
        await Assert.ThrowsAsync<ArgumentException>(() => p.UploadUnityBuildAsync("g9", Encoding.ASCII.GetBytes("<html>")));
        await Assert.ThrowsAsync<ArgumentException>(() => p.UploadUnityBuildAsync("../admin", Encoding.ASCII.GetBytes("PK..")));
    }

    [Fact]
    public async Task AnUploadErrorCarriesGamesCoresMessage()
    {
        var (p, _) = await SignedIn(f => f.On("POST", Games + "/games/g9/unity-build", 400,
            new Dictionary<string, object> { ["error"] = "tupic-unity.json missing" }));
        var e = await Assert.ThrowsAsync<TupicApiException>(() => p.UploadUnityBuildAsync("g9", Encoding.ASCII.GetBytes("PK..")));
        Assert.Contains("tupic-unity.json missing", e.Message);
        Assert.Equal(400, e.Status);
    }

    [Fact]
    public async Task SendsForReviewAndKnowsWhereTheGamePlays()
    {
        var (p, t) = await SignedIn(f => f.On("POST", Games + "/games/g9/publish", 200,
            new Dictionary<string, object> { ["status"] = "pending" }));
        Assert.Equal("pending", await p.SubmitForReviewAsync("g9"));
        Assert.Equal("Bearer dev-at", Bearer(t.Requests.Last()));
        Assert.Equal("https://games.tupic.dev/games/g9/play", p.PlayUrl("g9"));
        Assert.Equal("https://games.tupic.com/games/g9/play",
            new TupicPublishing(TupicEnvironment.Remote("production", "tupic.com", true), new FakeTransport()).PlayUrl("g9"));
    }

    [Fact]
    public void MultipartRefusesHeaderInjection()
    {
        Assert.Throws<ArgumentException>(() => Multipart.File("file", "a\"\r\nX: y", "application/zip", new byte[1]));
    }
}

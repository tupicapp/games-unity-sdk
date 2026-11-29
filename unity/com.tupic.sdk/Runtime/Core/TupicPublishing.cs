// Tupic SDK core: publishing a game you built to Tupic Games, from a tool (the Unity Editor's "Upload to Tupic
// Games" window, a script). Not for game code: a running game never uploads itself.
//   1. A game on Tupic Games: one of yours (ListGamesAsync), or a new one (CreateGameAsync, the upload template).
//   2. The build: UploadUnityBuildAsync sends the zip from "Build WebGL for Tupic" (POST /games/<id>/unity-build).
//      Each upload becomes the game's latest version; players get it on their next load.
//   3. Publishing: SubmitForReviewAsync (POST /games/<id>/publish); an admin reviews it and makes it public.
using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Tupic.Core
{
    public sealed class PublishedGame
    {
        public string Id;
        public string Name;
        /// <summary>draft, pending (in review), public, rejected...</summary>
        public string Status;
        public bool IsPublic;
        public string TemplateKey;
        /// <summary>True for games made from an uploaded Unity build (template upload_unity_webgl).</summary>
        public bool IsUnityUpload => TemplateKey == TupicPublishing.UnityUploadTemplate;

        internal static PublishedGame From(Dictionary<string, object> o)
        {
            if (o == null) return null;
            object isPublic;
            o.TryGetValue("is_public", out isPublic);
            return new PublishedGame
            {
                Id = o.Str("id"), Name = o.Str("name"), Status = o.Str("status"), TemplateKey = o.Str("template_key"),
                IsPublic = isPublic is bool b && b,
            };
        }
    }

    public sealed class UploadedBuild
    {
        public string BuildId;
        public long? Version;
    }

    public sealed class TupicPublishing
    {
        /// <summary>games-core's template for games made from an uploaded Unity WebGL build.</summary>
        public const string UnityUploadTemplate = "upload_unity_webgl";
        /// <summary>games-core's limit for an uploaded package.</summary>
        public const long MaxPackageBytes = 300L * 1024 * 1024;

        readonly TupicEnvironment _env;
        readonly TupicApi _api;

        public TupicAuth Auth { get; }
        public TupicEnvironment Environment => _env;

        public TupicPublishing(TupicEnvironment env, IHttpTransport transport, ITokenStore store = null)
        {
            _env = env ?? throw new ArgumentNullException(nameof(env));
            if (transport == null) throw new ArgumentNullException(nameof(transport));
            env.Validate();
            Auth = new TupicAuth(env, transport, store);
            _api = new TupicApi(transport, Auth);
        }

        /// <summary>The signed-in user's games (their organisation's), newest first.</summary>
        public async Task<List<PublishedGame>> ListGamesAsync(CancellationToken ct = default)
        {
            var r = await _api.JsonAsync("Listing your games", "GET", _env.GamesApi + "/games", null, ct);
            var list = new List<PublishedGame>();
            if (r.TryGetValue("games", out var games) && games is List<object> items)
                foreach (var item in items)
                    if (item is Dictionary<string, object> o && PublishedGame.From(o) is PublishedGame g && !string.IsNullOrEmpty(g.Id)) list.Add(g);
            return list;
        }

        /// <summary>A new game for an uploaded Unity build. It stays private until it passes review.</summary>
        public async Task<PublishedGame> CreateGameAsync(string name, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("The game needs a name.", nameof(name));
            var r = await _api.JsonAsync("Creating the game", "POST", _env.GamesApi + "/games",
                new Dictionary<string, object> { ["name"] = name.Trim(), ["template_key"] = UnityUploadTemplate }, ct);
            var game = PublishedGame.From(r.Obj("game"));
            if (game == null || string.IsNullOrEmpty(game.Id)) throw new TupicApiException("Creating the game returned no game id", 0);
            return game;
        }

        /// <summary>
        /// Uploads the zip made by "Build WebGL for Tupic" as the game's latest build. onProgress gets 0..1 where the
        /// transport reports upload progress.
        /// </summary>
        public async Task<UploadedBuild> UploadUnityBuildAsync(string gameId, byte[] package, Action<float> onProgress = null,
            CancellationToken ct = default)
        {
            TupicApi.Segment(gameId, nameof(gameId));
            if (package == null || package.Length == 0) throw new ArgumentException("The package is empty.", nameof(package));
            if (package.LongLength > MaxPackageBytes)
                throw new ArgumentException($"The package is {package.LongLength / (1024 * 1024)} MB; Tupic Games takes up to {MaxPackageBytes / (1024 * 1024)} MB.", nameof(package));
            if (package.Length < 4 || package[0] != 'P' || package[1] != 'K')
                throw new ArgumentException("The package is not a zip: use the file from Tupic → Build WebGL for Tupic.", nameof(package));
            var form = Multipart.File("file", "tupic-unity-webgl.zip", "application/zip", package);
            var spec = new HttpRequestSpec
            {
                Method = "POST", Url = _env.GamesApi + "/games/" + gameId + "/unity-build", Body = form.Body,
                ContentType = form.ContentType, UploadProgress = onProgress,
            };
            var res = await _api.SendAsync(spec, ct);
            if (!res.Ok) throw TupicApiException.From("Uploading the build", res);
            var o = TupicApi.ParseOrEmpty("Uploading the build", res);
            object version;
            o.TryGetValue("version", out version);
            return new UploadedBuild { BuildId = o.Str("build_id"), Version = version is long n ? n : (long?)null };
        }

        /// <summary>Asks for review; an admin makes the game public. Returns the status (pending, or already public).</summary>
        public async Task<string> SubmitForReviewAsync(string gameId, CancellationToken ct = default)
        {
            TupicApi.Segment(gameId, nameof(gameId));
            var r = await _api.JsonAsync("Sending the game for review", "POST", _env.GamesApi + "/games/" + gameId + "/publish", null, ct);
            return r.Str("status") ?? "pending";
        }

        /// <summary>Where the game plays on Tupic Games (sign in there to play as yourself).</summary>
        public string PlayUrl(string gameId) => _env.GamesWeb + "/games/" + Uri.EscapeDataString(gameId ?? "") + "/play";
    }

    /// <summary>A multipart/form-data body with one file field (what a browser sends for &lt;input type=file&gt;).</summary>
    public static class Multipart
    {
        public sealed class Form
        {
            public byte[] Body;
            public string ContentType;
        }

        public static Form File(string field, string fileName, string contentType, byte[] data, string boundary = null)
        {
            foreach (var value in new[] { field, fileName, contentType })
                if (string.IsNullOrEmpty(value) || value.IndexOfAny(new[] { '"', '\r', '\n' }) >= 0)
                    throw new ArgumentException("Multipart field names, file names and types must not contain quotes or line breaks.");
            boundary = boundary ?? "----tupic" + Guid.NewGuid().ToString("N");
            var head = Encoding.UTF8.GetBytes(
                "--" + boundary + "\r\n" +
                "Content-Disposition: form-data; name=\"" + field + "\"; filename=\"" + fileName + "\"\r\n" +
                "Content-Type: " + contentType + "\r\n\r\n");
            var tail = Encoding.UTF8.GetBytes("\r\n--" + boundary + "--\r\n");
            var body = new byte[head.Length + data.Length + tail.Length];
            Buffer.BlockCopy(head, 0, body, 0, head.Length);
            Buffer.BlockCopy(data, 0, body, head.Length, data.Length);
            Buffer.BlockCopy(tail, 0, body, head.Length + data.Length, tail.Length);
            return new Form { Body = body, ContentType = "multipart/form-data; boundary=" + boundary };
        }
    }
}

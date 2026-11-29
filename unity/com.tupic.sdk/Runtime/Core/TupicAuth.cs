// Tupic SDK core: sign-in with Keycloak. A game is a public OIDC client: authorization code + PKCE (S256) with a
// loopback redirect (desktop) or the page origin (WebGL). No client secret ever ships in a game. Tokens stay in
// memory unless the engine layer supplies a store; they are never logged.
using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Tupic.Core
{
    public sealed class TokenSet
    {
        public string AccessToken;
        public string RefreshToken;
        public DateTimeOffset ExpiresAt;
    }

    public sealed class LoginRequest
    {
        public string Url;
        public string State;
        public string CodeVerifier;
        public string RedirectUri;
    }

    /// <summary>A device sign-in in progress (OAuth 2.0 device authorization grant, RFC 8628).</summary>
    public sealed class DeviceLogin
    {
        public string DeviceCode;
        /// <summary>The code the person types (or sees already filled in) on the sign-in page.</summary>
        public string UserCode;
        public string VerificationUri;
        /// <summary>The sign-in page with the code filled in: open this in the browser.</summary>
        public string VerificationUriComplete;
        public TimeSpan Interval = TimeSpan.FromSeconds(5);
        public DateTimeOffset ExpiresAt;
    }

    public interface ITokenStore
    {
        TokenSet Load();
        void Save(TokenSet tokens);
        void Clear();
    }

    public sealed class MemoryTokenStore : ITokenStore
    {
        TokenSet _t;
        public TokenSet Load() => _t;
        public void Save(TokenSet tokens) => _t = tokens;
        public void Clear() => _t = null;
    }

    public sealed class TupicAuth
    {
        /// <summary>A cached access token is replaced this long before it expires.</summary>
        public static readonly TimeSpan RefreshMargin = TimeSpan.FromSeconds(30);

        readonly TupicEnvironment _env;
        readonly IHttpTransport _http;
        readonly ITokenStore _store;
        readonly SemaphoreSlim _lock = new SemaphoreSlim(1, 1);
        public Func<DateTimeOffset> Clock = () => DateTimeOffset.UtcNow;
        public string Scope = "openid profile";
        /// <summary>State of the last BeginLogin, for callers that only keep the code from the redirect.</summary>
        public string PendingState { get; private set; }
        LoginRequest _pending;

        public TupicAuth(TupicEnvironment env, IHttpTransport http, ITokenStore store = null)
        {
            _env = env ?? throw new ArgumentNullException(nameof(env));
            _http = http ?? throw new ArgumentNullException(nameof(http));
            _store = store ?? new MemoryTokenStore();
        }

        public bool IsSignedIn => _store.Load() != null;

        /// <summary>Step 1: the URL to open in the system browser (or the page, on WebGL).</summary>
        public LoginRequest BeginLogin(string redirectUri)
        {
            // Desktop: loopback http redirect (RFC 8252). WebGL games sign in through the page, not through this call.
            if (!Uri.TryCreate(redirectUri, UriKind.Absolute, out var r) || r.Scheme != "http" || !r.IsLoopback)
                throw new ArgumentException("redirectUri must be a loopback http URL, e.g. http://127.0.0.1:53682/callback.");
            var verifier = RandomUrlSafe(48);
            var state = RandomUrlSafe(16);
            var challenge = Base64Url(SHA256.Create().ComputeHash(Encoding.ASCII.GetBytes(verifier)));
            var q = new Dictionary<string, string>
            {
                ["response_type"] = "code",
                ["client_id"] = _env.ClientId,
                ["redirect_uri"] = redirectUri,
                ["scope"] = Scope,
                ["state"] = state,
                ["code_challenge"] = challenge,
                ["code_challenge_method"] = "S256",
            };
            _pending = new LoginRequest { Url = _env.AuthorizeEndpoint + "?" + FormEncode(q), State = state, CodeVerifier = verifier, RedirectUri = redirectUri };
            PendingState = state;
            return _pending;
        }

        /// <summary>Step 2: exchange the code from the redirect; the state must match.</summary>
        public async Task<TokenSet> CompleteLoginAsync(LoginRequest request, string code, string state, CancellationToken ct = default)
        {
            if (request == null || string.IsNullOrEmpty(state) || !string.Equals(state, request.State, StringComparison.Ordinal))
                throw new InvalidOperationException("Login state mismatch: the redirect does not belong to this login.");
            return await TokenRequest(new Dictionary<string, string>
            {
                ["grant_type"] = "authorization_code",
                ["client_id"] = _env.ClientId,
                ["code"] = code,
                ["redirect_uri"] = request.RedirectUri,
                ["code_verifier"] = request.CodeVerifier,
            }, ct);
        }

        /// <summary>Waits between device sign-in polls; replaceable in tests.</summary>
        public Func<TimeSpan, CancellationToken, Task> Delay = (t, ct) => Task.Delay(t, ct);

        /// <summary>
        /// Device sign-in, step 1 (RFC 8628): for tools such as the Unity Editor, with no redirect to catch. Open
        /// VerificationUriComplete in the browser, then call CompleteDeviceLoginAsync. Needs a client with the device
        /// grant on (a Native client from the Tupic Developers console has it).
        /// </summary>
        public async Task<DeviceLogin> BeginDeviceLoginAsync(CancellationToken ct = default)
        {
            var r = await _http.SendAsync(new HttpRequestSpec
            {
                Method = "POST", Url = _env.DeviceAuthorizationEndpoint,
                Body = Encoding.UTF8.GetBytes(FormEncode(new Dictionary<string, string> { ["client_id"] = _env.ClientId, ["scope"] = Scope })),
                ContentType = "application/x-www-form-urlencoded",
            }, ct);
            if (!r.Ok) throw new TupicApiException("Device sign-in could not start (" + r.Status + "): " + ErrorOf(r) +
                                                   ". The client needs the device grant (a Native client in the Developers console).", r.Status);
            var j = r.JsonObject();
            var login = new DeviceLogin
            {
                DeviceCode = j.Str("device_code") ?? throw new TupicApiException("Keycloak returned no device code", r.Status),
                UserCode = j.Str("user_code"),
                VerificationUri = j.Str("verification_uri"),
                VerificationUriComplete = j.Str("verification_uri_complete") ?? j.Str("verification_uri"),
                Interval = TimeSpan.FromSeconds(Math.Max(1, j.Long("interval", 5))),
                ExpiresAt = Clock().AddSeconds(Math.Max(30, j.Long("expires_in", 600))),
            };
            if (!IsSafeHttpsUrl(login.VerificationUriComplete))
                throw new TupicApiException("Keycloak returned no usable sign-in page", r.Status);
            return login;
        }

        /// <summary>Device sign-in, step 2: polls until the person has signed in, then stores the tokens.</summary>
        public async Task<TokenSet> CompleteDeviceLoginAsync(DeviceLogin login, CancellationToken ct = default)
        {
            if (login == null) throw new ArgumentNullException(nameof(login));
            var interval = login.Interval;
            while (true)
            {
                if (Clock() >= login.ExpiresAt) throw new TupicApiException("Sign-in timed out: start again.", 0);
                await Delay(interval, ct);
                var form = new Dictionary<string, string>
                {
                    ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code",
                    ["client_id"] = _env.ClientId,
                    ["device_code"] = login.DeviceCode,
                };
                var r = await _http.SendAsync(new HttpRequestSpec
                {
                    Method = "POST", Url = _env.TokenEndpoint, Body = Encoding.UTF8.GetBytes(FormEncode(form)),
                    ContentType = "application/x-www-form-urlencoded",
                }, ct);
                if (r.Ok)
                {
                    await _lock.WaitAsync(ct);
                    try { return SaveTokens(r, form["grant_type"]); }
                    finally { _lock.Release(); }
                }
                string error = null;
                try { error = r.JsonObject().Str("error"); } catch (FormatException) { }
                if (error == "authorization_pending") continue;
                if (error == "slow_down") { interval += TimeSpan.FromSeconds(5); continue; }
                if (error == "access_denied") throw new TupicApiException("Sign-in was declined.", r.Status);
                if (error == "expired_token") throw new TupicApiException("Sign-in timed out: start again.", r.Status);
                throw new TupicApiException("Sign-in failed (" + r.Status + "): " + ErrorOf(r), r.Status);
            }
        }

        static bool IsSafeHttpsUrl(string url) =>
            Uri.TryCreate(url, UriKind.Absolute, out var u) && (u.Scheme == "https" || (u.Scheme == "http" && u.IsLoopback));

        static string ErrorOf(HttpResult r)
        {
            if (r.Error != null) return TupicLog.Redact(r.Error);
            try { var o = r.JsonObject(); return TupicLog.Redact((o.Str("error") ?? "") + (o.Str("error_description") is string d ? ": " + d : "")); }
            catch (FormatException) { return "HTTP " + r.Status; }
        }

        /// <summary>Automated tests against the local stack only (Keycloak's local e2e client).</summary>
        public Task<TokenSet> LoginWithPasswordForTestsAsync(string username, string password, CancellationToken ct = default)
        {
            if (!_env.AllowPasswordGrant || _env.Name != "local")
                throw new InvalidOperationException("The password grant is only for automated tests against the local stack.");
            return TokenRequest(new Dictionary<string, string>
            {
                ["grant_type"] = "password",
                ["client_id"] = _env.ClientId,
                ["username"] = username,
                ["password"] = password,
                ["scope"] = "openid",
            }, ct);
        }

        /// <summary>A valid access token: cached, refreshed RefreshMargin before expiry, one refresh for concurrent callers.</summary>
        public async Task<string> GetAccessTokenAsync(CancellationToken ct = default)
        {
            await _lock.WaitAsync(ct);
            try
            {
                var t = _store.Load() ?? throw new InvalidOperationException("Not signed in to Tupic.");
                if (Clock() < t.ExpiresAt - RefreshMargin) return t.AccessToken;
                if (string.IsNullOrEmpty(t.RefreshToken))
                    throw new InvalidOperationException(_hostToken ? "Token from the host page expired: ask the host for a new one."
                                                                   : "Session expired: sign in again.");
                var fresh = await TokenRequestUnlocked(new Dictionary<string, string>
                {
                    ["grant_type"] = "refresh_token",
                    ["client_id"] = _env.ClientId,
                    ["refresh_token"] = t.RefreshToken,
                }, ct);
                return fresh.AccessToken;
            }
            finally { _lock.Release(); }
        }

        public void SignOut() => _store.Clear();

        bool _hostToken;

        /// <summary>
        /// A game hosted on Tupic (the play frame) gets its token from the host page, like a web game: no refresh token,
        /// the host hands over a fresh one. Call again whenever the host sends one.
        /// </summary>
        public void UseHostToken(string accessToken, DateTimeOffset expiresAt)
        {
            if (string.IsNullOrEmpty(accessToken)) throw new ArgumentException("Host token is empty.", nameof(accessToken));
            _hostToken = true;
            _store.Save(new TokenSet { AccessToken = accessToken, ExpiresAt = expiresAt });
        }

        /// <summary>The claims of a JWT (not verified: the services verify; the game only reads sub and names).</summary>
        public static Dictionary<string, object> ReadClaims(string jwt)
        {
            var parts = (jwt ?? "").Split('.');
            if (parts.Length < 2) throw new FormatException("Not a JWT");
            var p = parts[1].Replace('-', '+').Replace('_', '/');
            p += new string('=', (4 - p.Length % 4) % 4);
            return Json.ParseObject(Encoding.UTF8.GetString(Convert.FromBase64String(p)));
        }

        public async Task<Dictionary<string, object>> CurrentClaimsAsync(CancellationToken ct = default) =>
            ReadClaims(await GetAccessTokenAsync(ct));

        async Task<TokenSet> TokenRequest(Dictionary<string, string> form, CancellationToken ct)
        {
            await _lock.WaitAsync(ct);
            try { return await TokenRequestUnlocked(form, ct); }
            finally { _lock.Release(); }
        }

        async Task<TokenSet> TokenRequestUnlocked(Dictionary<string, string> form, CancellationToken ct)
        {
            var r = await _http.SendAsync(new HttpRequestSpec
            {
                Method = "POST", Url = _env.TokenEndpoint, Body = Encoding.UTF8.GetBytes(FormEncode(form)),
                ContentType = "application/x-www-form-urlencoded",
            }, ct);
            if (!r.Ok)
            {
                string detail;
                try { var o = r.JsonObject(); detail = o.Str("error") + ": " + o.Str("error_description"); }
                catch (FormatException) { detail = "HTTP " + r.Status; }
                throw new TupicApiException("Keycloak token request failed (" + r.Status + "): " + TupicLog.Redact(detail), r.Status);
            }
            return SaveTokens(r, form["grant_type"]);
        }

        TokenSet SaveTokens(HttpResult r, string grantType)
        {
            var j = r.JsonObject();
            var tokens = new TokenSet
            {
                AccessToken = j.Str("access_token") ?? throw new TupicApiException("Keycloak returned no access token", r.Status),
                RefreshToken = j.Str("refresh_token") ?? _store.Load()?.RefreshToken,
                ExpiresAt = Clock().AddSeconds(Math.Max(1, j.Long("expires_in", 60))),
            };
            _store.Save(tokens);
            _hostToken = false;
            TupicLog.Info("Tupic sign-in: token obtained (" + grantType + ")");
            return tokens;
        }

        static string FormEncode(Dictionary<string, string> f)
        {
            var sb = new StringBuilder();
            foreach (var kv in f)
            {
                if (sb.Length > 0) sb.Append('&');
                sb.Append(Uri.EscapeDataString(kv.Key)).Append('=').Append(Uri.EscapeDataString(kv.Value ?? ""));
            }
            return sb.ToString();
        }

        static string RandomUrlSafe(int bytes)
        {
            var b = new byte[bytes];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(b);
            return Base64Url(b);
        }

        static string Base64Url(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }
}

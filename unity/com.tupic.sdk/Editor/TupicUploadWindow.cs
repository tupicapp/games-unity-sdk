// Tupic → Upload to Tupic Games: the path from a Unity project to a game on Tupic Games, without leaving the Editor.
//   1. Environment (development or production) and sign-in: device sign-in in the browser, no redirect to set up.
//   2. The game: one of yours, or a new one. The choice is kept in ProjectSettings/TupicGames.json, per environment,
//      so the next upload goes to the same game (commit the file to share it with your team).
//   3. Build and upload ("Build WebGL for Tupic", then upload), or upload a zip you built before.
//   4. Play it on Tupic Games, then send it for review; an admin publishes it.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Tupic.Core;
using Tupic.Unity;
using UnityEditor;
using UnityEngine;

namespace Tupic.Editor
{
    public sealed class TupicUploadWindow : EditorWindow
    {
        static readonly string[] EnvNames = { "Development (tupic.dev)", "Production (tupic.com)", "Local stack (tupic.app)" };
        static readonly string[] EnvKeys = { "development", "production", "local" };
        const string PrefEnv = "Tupic.Upload.Environment";
        const string PrefClient = "Tupic.Upload.ClientId";
        const string ProjectFile = "ProjectSettings/TupicGames.json";

        int _env;
        string _clientId = "games-unity";
        bool _advanced;
        TupicPublishing _publishing;
        string _user;
        DeviceLogin _deviceLogin;
        CancellationTokenSource _signInCancel;

        List<PublishedGame> _games;
        int _gameChoice;           // index into the popup: 0 = new game, then _games
        string _newName = "";
        bool _compress = true, _mobileTextures = true;

        bool _busy;
        string _busyText;
        float _progress = -1;
        string _error, _notice;
        string _uploadedGameId;
        long? _uploadedVersion;
        Vector2 _scroll;

        [MenuItem("Tupic/Upload to Tupic Games...")]
        public static void Open() => GetWindow<TupicUploadWindow>(false, "Tupic Games", true).minSize = new Vector2(380, 420);

        void OnEnable()
        {
            _env = Mathf.Clamp(EditorPrefs.GetInt(PrefEnv, 0), 0, EnvKeys.Length - 1);
            _clientId = EditorPrefs.GetString(PrefClient, "games-unity");
            if (string.IsNullOrEmpty(_newName)) _newName = PlayerSettings.productName;
            Connect();
        }

        void OnDisable() => _signInCancel?.Cancel();

        TupicEnvironment ChosenEnvironment()
        {
            switch (EnvKeys[_env])
            {
                case "production": return TupicEnvironment.Remote("production", "tupic.com", allowRemote: true, clientId: _clientId);
                case "local": return TupicEnvironment.Local(_clientId);
                default: return TupicEnvironment.Remote("development", "tupic.dev", allowRemote: true, clientId: _clientId);
            }
        }

        /// <summary>A client for the chosen environment; a sign-in from earlier in this Editor session is kept.</summary>
        void Connect()
        {
            _signInCancel?.Cancel();
            _deviceLogin = null;
            _games = null;
            _user = null;
            _error = _notice = null;
            _uploadedGameId = null;
            _publishing = new TupicPublishing(ChosenEnvironment(), new UnityWebRequestTransport(),
                new SessionTokenStore("Tupic.Upload.Tokens." + EnvKeys[_env] + "." + _clientId));
            if (_publishing.Auth.IsSignedIn) AfterSignIn();
        }

        void OnGUI()
        {
            _scroll = EditorGUILayout.BeginScrollView(_scroll);
            EditorGUILayout.LabelField("Upload to Tupic Games", EditorStyles.boldLabel);
            EditorGUILayout.Space();

            using (new EditorGUI.DisabledScope(_busy || _deviceLogin != null))
            {
                var env = EditorGUILayout.Popup("Environment", _env, EnvNames);
                if (env != _env) { _env = env; EditorPrefs.SetInt(PrefEnv, _env); Connect(); }
                _advanced = EditorGUILayout.Foldout(_advanced, "Advanced", true);
                if (_advanced)
                {
                    var client = EditorGUILayout.DelayedTextField("OAuth client ID", _clientId);
                    if (client != _clientId && !string.IsNullOrWhiteSpace(client))
                    {
                        _clientId = client.Trim();
                        EditorPrefs.SetString(PrefClient, _clientId);
                        Connect();
                    }
                    EditorGUILayout.HelpBox("Sign-in uses the device flow. If games-unity is not set up, create a Native client in the " +
                                            "Tupic Developers console and use its client ID.", MessageType.None);
                }
            }

            EditorGUILayout.Space();
            DrawSignIn();
            if (_user != null)
            {
                EditorGUILayout.Space();
                DrawGame();
                EditorGUILayout.Space();
                DrawUpload();
                if (_uploadedGameId != null)
                {
                    EditorGUILayout.Space();
                    DrawAfterUpload();
                }
            }

            if (_busy)
            {
                EditorGUILayout.Space();
                var rect = GUILayoutUtility.GetRect(18, 18, GUILayout.ExpandWidth(true));
                EditorGUI.ProgressBar(rect, _progress < 0 ? 0 : _progress, _busyText + (_progress >= 0 ? $" {Mathf.RoundToInt(_progress * 100)}%" : ""));
            }
            if (!string.IsNullOrEmpty(_notice)) EditorGUILayout.HelpBox(_notice, MessageType.Info);
            if (!string.IsNullOrEmpty(_error)) EditorGUILayout.HelpBox(_error, MessageType.Error);
            EditorGUILayout.EndScrollView();
        }

        // ── 1. Sign in ──
        void DrawSignIn()
        {
            EditorGUILayout.LabelField("1. Sign in", EditorStyles.boldLabel);
            if (_user != null)
            {
                EditorGUILayout.BeginHorizontal();
                EditorGUILayout.LabelField("Signed in as " + _user);
                if (GUILayout.Button("Sign out", GUILayout.Width(80)) && !_busy) { _publishing.Auth.SignOut(); Connect(); }
                EditorGUILayout.EndHorizontal();
                return;
            }
            if (_deviceLogin != null)
            {
                EditorGUILayout.HelpBox("Finish signing in in your browser. If it asks for a code, enter:", MessageType.Info);
                var big = new GUIStyle(EditorStyles.boldLabel) { fontSize = 20, alignment = TextAnchor.MiddleCenter };
                EditorGUILayout.SelectableLabel(_deviceLogin.UserCode ?? "", big, GUILayout.Height(30));
                EditorGUILayout.BeginHorizontal();
                if (GUILayout.Button("Open the sign-in page")) Application.OpenURL(_deviceLogin.VerificationUriComplete);
                if (GUILayout.Button("Cancel", GUILayout.Width(80))) { _signInCancel?.Cancel(); }
                EditorGUILayout.EndHorizontal();
                return;
            }
            using (new EditorGUI.DisabledScope(_busy))
                if (GUILayout.Button("Sign in with Tupic", GUILayout.Height(28))) SignIn();
        }

        async void SignIn()
        {
            _error = null;
            _signInCancel = new CancellationTokenSource();
            try
            {
                _deviceLogin = await _publishing.Auth.BeginDeviceLoginAsync(_signInCancel.Token);
                Application.OpenURL(_deviceLogin.VerificationUriComplete);
                Repaint();
                await _publishing.Auth.CompleteDeviceLoginAsync(_deviceLogin, _signInCancel.Token);
                _deviceLogin = null;
                AfterSignIn();
            }
            catch (OperationCanceledException) { _deviceLogin = null; }
            catch (Exception e) { _deviceLogin = null; _error = Message(e); }
            Repaint();
        }

        async void AfterSignIn()
        {
            try
            {
                var claims = await _publishing.Auth.CurrentClaimsAsync();
                _user = claims.Str("preferred_username") ?? claims.Str("email") ?? "you";
                await LoadGames();
            }
            catch (Exception e)
            {
                // A sign-in that cannot be used (expired, revoked) is dropped.
                _publishing.Auth.SignOut();
                _user = null;
                _error = Message(e);
            }
            Repaint();
        }

        // ── 2. The game ──
        void DrawGame()
        {
            EditorGUILayout.LabelField("2. Game on Tupic Games", EditorStyles.boldLabel);
            if (_games == null) { EditorGUILayout.LabelField("Loading your games..."); return; }
            using (new EditorGUI.DisabledScope(_busy))
            {
                var labels = new[] { "+ New game" }.Concat(_games.Select(g => $"{g.Name} ({g.Status}){(g.IsUnityUpload ? "" : " - not a Unity upload")}")).ToArray();
                EditorGUILayout.BeginHorizontal();
                var choice = EditorGUILayout.Popup("Game", _gameChoice, labels);
                if (GUILayout.Button("Refresh", GUILayout.Width(70))) _ = LoadGames();
                EditorGUILayout.EndHorizontal();
                if (choice != _gameChoice)
                {
                    _gameChoice = choice;
                    Remember(choice == 0 ? null : _games[choice - 1]);
                }
                if (_gameChoice == 0) _newName = EditorGUILayout.TextField("Name", _newName);
                else if (!_games[_gameChoice - 1].IsUnityUpload)
                    EditorGUILayout.HelpBox("This game was made with the Tupic engine. Uploading replaces its build with yours.", MessageType.Warning);
            }
        }

        async Task LoadGames()
        {
            try
            {
                _games = await _publishing.ListGamesAsync();
                var remembered = RememberedGameId();
                var i = _games.FindIndex(g => g.Id == remembered);
                _gameChoice = i >= 0 ? i + 1 : (_games.FindIndex(g => g.IsUnityUpload && g.Name == PlayerSettings.productName) + 1);
            }
            catch (Exception e) { _error = Message(e); _games = new List<PublishedGame>(); }
            Repaint();
        }

        // ── 3. Build and upload ──
        void DrawUpload()
        {
            EditorGUILayout.LabelField("3. Build and upload", EditorStyles.boldLabel);
            using (new EditorGUI.DisabledScope(_busy || _games == null))
            {
                _compress = EditorGUILayout.ToggleLeft("Brotli compression (smaller downloads)", _compress);
                _mobileTextures = EditorGUILayout.ToggleLeft("Phone textures too (ASTC, builds twice)", _mobileTextures);
                EditorGUILayout.BeginHorizontal();
                if (GUILayout.Button("Build and upload", GUILayout.Height(28)))
                    EditorApplication.delayCall += BuildAndUpload;  // never build from inside OnGUI
                if (GUILayout.Button("Upload a zip...", GUILayout.Height(28)))
                {
                    var path = EditorUtility.OpenFilePanel("tupic-unity-webgl.zip", BuildDir(), "zip");
                    if (!string.IsNullOrEmpty(path)) _ = Upload(path);
                }
                EditorGUILayout.EndHorizontal();
            }
        }

        static string BuildDir() => Path.GetFullPath(Path.Combine("Library", "TupicBuild"));

        async void BuildAndUpload()
        {
            _error = _notice = null;
            string zip;
            try
            {
                zip = TupicMenu.BuildWebGL(BuildDir(), new TupicBuildOptions { Compress = _compress, MobileTextures = _mobileTextures });
            }
            catch (Exception e) { _error = Message(e); Repaint(); return; }
            await Upload(zip);
        }

        async Task Upload(string zipPath)
        {
            _busy = true;
            _error = _notice = null;
            _uploadedGameId = null;
            try
            {
                var bytes = File.ReadAllBytes(zipPath);
                string gameId;
                if (_gameChoice == 0)
                {
                    _busyText = "Creating the game...";
                    _progress = -1;
                    Repaint();
                    var created = await _publishing.CreateGameAsync(string.IsNullOrWhiteSpace(_newName) ? PlayerSettings.productName : _newName);
                    Remember(created);
                    gameId = created.Id;
                }
                else gameId = _games[_gameChoice - 1].Id;

                _busyText = $"Uploading {bytes.Length / (1024f * 1024f):0.0} MB";
                _progress = 0;
                Repaint();
                var result = await _publishing.UploadUnityBuildAsync(gameId, bytes, p => { _progress = p; Repaint(); });
                _uploadedGameId = gameId;
                _uploadedVersion = result.Version;
                _notice = "Uploaded" + (result.Version.HasValue ? $" as version {result.Version}" : "") +
                          ". Play it on Tupic Games (on a phone too), then send it for review.";
                await LoadGames();
            }
            catch (Exception e) { _error = Message(e); }
            finally { _busy = false; _progress = -1; Repaint(); }
        }

        // ── 4. Play, review ──
        void DrawAfterUpload()
        {
            EditorGUILayout.LabelField("4. Play and publish", EditorStyles.boldLabel);
            var url = _publishing.PlayUrl(_uploadedGameId);
            EditorGUILayout.SelectableLabel(url, EditorStyles.textField, GUILayout.Height(18));
            using (new EditorGUI.DisabledScope(_busy))
            {
                EditorGUILayout.BeginHorizontal();
                if (GUILayout.Button("Play on Tupic Games")) Application.OpenURL(url);
                if (GUILayout.Button("Copy link")) EditorGUIUtility.systemCopyBuffer = url;
                if (GUILayout.Button("Send for review")) Review();
                EditorGUILayout.EndHorizontal();
            }
        }

        async void Review()
        {
            _busy = true;
            _busyText = "Sending for review...";
            _error = null;
            try
            {
                var status = await _publishing.SubmitForReviewAsync(_uploadedGameId);
                _notice = status == "already_public" ? "The game is already public." : "Sent for review. An admin will publish it.";
                await LoadGames();
            }
            catch (Exception e) { _error = Message(e); }
            finally { _busy = false; Repaint(); }
        }

        // ── The game chosen per environment, kept with the project ──
        string RememberedGameId()
        {
            try
            {
                if (!File.Exists(ProjectFile)) return null;
                return Json.ParseObject(File.ReadAllText(ProjectFile)).Obj(EnvKeys[_env])?.Str("game_id");
            }
            catch (Exception) { return null; }
        }

        void Remember(PublishedGame game)
        {
            Dictionary<string, object> all;
            try { all = File.Exists(ProjectFile) ? Json.ParseObject(File.ReadAllText(ProjectFile)) : new Dictionary<string, object>(); }
            catch (Exception) { all = new Dictionary<string, object>(); }
            if (game == null) all.Remove(EnvKeys[_env]);
            else all[EnvKeys[_env]] = new Dictionary<string, object> { ["game_id"] = game.Id, ["name"] = game.Name };
            File.WriteAllText(ProjectFile, Json.Serialize(all));
        }

        static string Message(Exception e) => TupicLog.Redact((e is AggregateException a ? a.InnerException ?? e : e).Message);
    }

    /// <summary>Tokens for this Editor session only (SessionState): they survive script reloads, not a restart.</summary>
    sealed class SessionTokenStore : ITokenStore
    {
        readonly string _key;
        public SessionTokenStore(string key) { _key = key; }

        public TokenSet Load()
        {
            var raw = SessionState.GetString(_key, "");
            if (string.IsNullOrEmpty(raw)) return null;
            try
            {
                var o = Json.ParseObject(raw);
                return new TokenSet
                {
                    AccessToken = o.Str("a"), RefreshToken = o.Str("r"),
                    ExpiresAt = DateTimeOffset.FromUnixTimeSeconds(o.Long("e", 0)),
                };
            }
            catch (FormatException) { return null; }
        }

        public void Save(TokenSet t) => SessionState.SetString(_key, Json.Serialize(new Dictionary<string, object>
        {
            ["a"] = t.AccessToken, ["r"] = t.RefreshToken, ["e"] = t.ExpiresAt.ToUnixTimeSeconds(),
        }));

        public void Clear() => SessionState.EraseString(_key);
    }
}

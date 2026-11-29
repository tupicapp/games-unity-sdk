# Changelog

All notable changes to the Tupic Game SDK. The format follows Keep a Changelog, and versions follow Semantic
Versioning (tags `vMAJOR.MINOR.PATCH`).

## [0.2.0] - Unreleased

### Added
- `TupicEnvironment.FromPlayFrame`: a build hosted on Tupic Games uses the environment of its play frame
  (development or production) instead of always the local stack. `TupicGame` uses it; the WebGL bridge exposes the
  frame's origin.
- "Build WebGL for Tupic" is tuned for phones: Brotli compression, a second data file with ASTC textures
  (`build.data_astc` in the manifest, loaded where the GPU decodes ASTC), a pixel ratio cap on phones
  (`mobile.max_pixel_ratio`), data caching, IL2CPP optimised for speed. `TupicBuildOptions` sets them; the project's
  Player settings are restored after the build. "Build WebGL for Tupic (quick: one texture format)" builds once.
- Batch flags `-tupicUncompressed` and `-tupicOneTextureFormat`.
- **Tupic → Upload to Tupic Games...**: device sign-in to development or production, pick or create the game (kept in
  `ProjectSettings/TupicGames.json`), build and upload with progress, play link, send for review.
- Core: `TupicPublishing` (list your games, create an upload game, upload a Unity build as multipart, send for review,
  play URL), device sign-in in `TupicAuth` (`BeginDeviceLoginAsync`, `CompleteDeviceLoginAsync`, RFC 8628),
  `TupicEnvironment.GamesWeb`, and `HttpRequestSpec.UploadProgress` (reported by `UnityWebRequestTransport`).

### Changed
- The token a hosted build gets is a play token for that game (games-core `POST /games/<id>/play-token`): scores and
  model reads work with it; Insights, Assets, Chain and Live refuse it.
- Brotli builds need games-core with compressed-build support (games-core#57). For an older games-core, build with
  `Compress = false`.

## [0.1.0] - 2026-11-22

First version.

### Core (engine-agnostic C#)
- JSON, an HTTP transport interface, log redaction (tokens and secrets never reach a log), and an environment guard
  (a real environment must be asked for explicitly).
- Sign-in with Keycloak: authorization code with PKCE (S256), refresh before expiry, and the host page's token for
  games hosted on Tupic.
- Scores and analytics (accepted event names only), Insights (calendar, theme, game registration), Chain
  (read-only reward stats), Assets (create plus upload), Live (relay), Models (glTF text: OBJ import, stats,
  validation, decode).

### Unity
- UnityWebRequest transport, WebGL host bridge, `TupicGame` component, text-model meshes, and the "Tupic Stars"
  sample.
- Tupic menu: sample scene, OBJ import, WebGL build for Tupic, batch entry point.

// The "Tupic" menu: sample scene, OBJ import as a text model (glTF 2.0 JSON with metadata), and the WebGL build in
// the format Tupic Games accepts (Build/ + tupic-unity.json, zipped), tuned for phones. Batch entry points for CI.
using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using Tupic.Core;
using Tupic.Unity;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace Tupic.Editor
{
    public static class TupicMenu
    {
        const string SamplePath = "Assets/Scenes/TupicSample.unity";
        const string ModelsDir = "Assets/Resources/TupicModels";
        public const string SdkVersion = "0.2.0";

        // A "T" from two boxes, as OBJ: the sample's text model.
        const string LogoObj =
            "v -1 0.6 -0.2\nv 1 0.6 -0.2\nv 1 1 -0.2\nv -1 1 -0.2\nv -1 0.6 0.2\nv 1 0.6 0.2\nv 1 1 0.2\nv -1 1 0.2\n" +
            "v -0.2 -1 -0.2\nv 0.2 -1 -0.2\nv 0.2 0.6 -0.2\nv -0.2 0.6 -0.2\nv -0.2 -1 0.2\nv 0.2 -1 0.2\nv 0.2 0.6 0.2\nv -0.2 0.6 0.2\n" +
            "f 1 2 3 4\nf 8 7 6 5\nf 1 5 6 2\nf 2 6 7 3\nf 3 7 8 4\nf 4 8 5 1\n" +
            "f 9 10 11 12\nf 16 15 14 13\nf 9 13 14 10\nf 10 14 15 11\nf 11 15 16 12\nf 12 16 13 9\n";

        [MenuItem("Tupic/Create Sample Scene")]
        public static void CreateSampleScene()
        {
            var model = ImportObjText(LogoObj, "tupic_logo.obj", "TupicLogo");
            var scene = EditorSceneManager.NewScene(NewSceneSetup.DefaultGameObjects, NewSceneMode.Single);
            var go = new GameObject("Tupic");
            go.AddComponent<TupicGame>();
            go.AddComponent<TupicSampleGame>().model = model;
            Directory.CreateDirectory("Assets/Scenes");
            EditorSceneManager.SaveScene(scene, SamplePath);
            EditorBuildSettings.scenes = new[] { new EditorBuildSettingsScene(SamplePath, true) };
            Debug.Log("[Tupic] Sample scene: " + SamplePath);
        }

        [MenuItem("Tupic/Import OBJ as Text Model...")]
        public static void ImportObjMenu()
        {
            var path = EditorUtility.OpenFilePanel("OBJ model", "", "obj");
            if (!string.IsNullOrEmpty(path)) ImportObjFile(path);
        }

        /// <summary>OBJ file -> glTF 2.0 text (buffers embedded) + metadata, under Assets/Resources/TupicModels.</summary>
        public static TextAsset ImportObjFile(string path) =>
            ImportObjText(File.ReadAllText(path), Path.GetFileName(path), Path.GetFileNameWithoutExtension(path));

        static TextAsset ImportObjText(string obj, string sourceFile, string name)
        {
            var gltf = GltfText.FromObj(obj, name);
            GltfText.Validate(gltf);
            var stats = GltfText.Stats(gltf);
            Directory.CreateDirectory(ModelsDir);
            var asset = $"{ModelsDir}/{name}.gltf.txt";
            File.WriteAllText(asset, gltf);
            string sha;
            using (var h = SHA256.Create()) sha = string.Concat(h.ComputeHash(System.Text.Encoding.UTF8.GetBytes(obj)).Select(b => b.ToString("x2")));
            File.WriteAllText($"{ModelsDir}/{name}.meta.json", Json.Serialize(new System.Collections.Generic.Dictionary<string, object>
            {
                ["name"] = name, ["format"] = "gltf", ["format_version"] = "2.0", ["vertex_count"] = stats.vertexCount,
                ["triangle_count"] = stats.triangleCount, ["texture_refs"] = stats.textureRefs.Cast<object>().ToList(),
                ["source_file"] = sourceFile, ["source_sha256"] = sha, ["created_by"] = Environment.UserName,
                ["created_at"] = DateTime.UtcNow.ToString("o"),
            }));
            AssetDatabase.Refresh();
            Debug.Log($"[Tupic] Text model {asset}: {stats.vertexCount} vertices, {stats.triangleCount} triangles");
            return AssetDatabase.LoadAssetAtPath<TextAsset>(asset);
        }

        /// <summary>Shaders the runtime creates materials from by name must be in the build (Always Included Shaders).</summary>
        static void AlwaysInclude(params string[] names)
        {
            var gs = AssetDatabase.LoadAssetAtPath<UnityEngine.Rendering.GraphicsSettings>("ProjectSettings/GraphicsSettings.asset");
            var so = new SerializedObject(gs);
            var list = so.FindProperty("m_AlwaysIncludedShaders");
            foreach (var n in names)
            {
                var sh = Shader.Find(n);
                if (sh == null) continue;
                var found = false;
                for (var i = 0; i < list.arraySize; i++) if (list.GetArrayElementAtIndex(i).objectReferenceValue == sh) found = true;
                if (found) continue;
                list.InsertArrayElementAtIndex(list.arraySize);
                list.GetArrayElementAtIndex(list.arraySize - 1).objectReferenceValue = sh;
            }
            so.ApplyModifiedProperties();
            AssetDatabase.SaveAssets();
        }

        [MenuItem("Tupic/Build WebGL for Tupic")]
        public static void BuildMenu()
        {
            var dir = EditorUtility.SaveFolderPanel("Output folder", "", "TupicBuild");
            if (!string.IsNullOrEmpty(dir)) BuildWebGL(dir);
        }

        [MenuItem("Tupic/Build WebGL for Tupic (quick: one texture format)")]
        public static void BuildQuickMenu()
        {
            var dir = EditorUtility.SaveFolderPanel("Output folder", "", "TupicBuild");
            if (!string.IsNullOrEmpty(dir)) BuildWebGL(dir, new TupicBuildOptions { MobileTextures = false });
        }

        /// <summary>
        /// The WebGL build Tupic Games plays, zipped to &lt;outDir&gt;/tupic-unity-webgl.zip with tupic-unity.json.
        /// Tuned for phones (see TupicBuildOptions); the project's own Player settings are put back afterwards.
        /// </summary>
        public static string BuildWebGL(string outDir, TupicBuildOptions options = null)
        {
            options = options ?? new TupicBuildOptions();
            AlwaysInclude("Standard", "Unlit/Color");
            var restore = new System.Collections.Generic.List<Action>();
            try
            {
                ApplyWebGLSettings(options, restore);
                var ext = options.Compress ? ".br" : "";
                var playerDir = Path.Combine(outDir, "WebGL");
                BuildPlayerTo(playerDir, options.MobileTextures ? "DXT" : null, restore);
                var build = new System.Collections.Generic.Dictionary<string, object>
                {
                    ["loader"] = "Build/WebGL.loader.js", ["framework"] = "Build/WebGL.framework.js" + ext,
                    ["data"] = "Build/WebGL.data" + ext, ["code"] = "Build/WebGL.wasm" + ext,
                };
                if (options.MobileTextures)
                {
                    // Phones decode ASTC on the GPU; DXT, the desktop format, they would decompress on the CPU at load
                    // time into 4-8x the memory. Only the data file differs, so the ASTC build contributes just that.
                    var astcDir = Path.Combine(outDir, "astc", "WebGL");
                    BuildPlayerTo(astcDir, "ASTC", restore);
                    File.Copy(Path.Combine(astcDir, "Build", "WebGL.data" + ext), Path.Combine(playerDir, "Build", "WebGL.astc.data" + ext), true);
                    build["data_astc"] = "Build/WebGL.astc.data" + ext;
                }
                var manifest = new System.Collections.Generic.Dictionary<string, object>
                {
                    ["format"] = "tupic-unity-webgl", ["version"] = 1, ["product_name"] = PlayerSettings.productName,
                    ["product_version"] = PlayerSettings.bundleVersion, ["unity_version"] = Application.unityVersion,
                    ["sdk"] = new System.Collections.Generic.Dictionary<string, object> { ["name"] = "com.tupic.sdk", ["version"] = SdkVersion },
                    ["build"] = build,
                    ["mobile"] = new System.Collections.Generic.Dictionary<string, object> { ["max_pixel_ratio"] = options.MobileMaxPixelRatio },
                };
                File.WriteAllText(Path.Combine(playerDir, "tupic-unity.json"), Json.Serialize(manifest));
                var zip = Path.Combine(outDir, "tupic-unity-webgl.zip");
                if (File.Exists(zip)) File.Delete(zip);
                using (var z = ZipFile.Open(zip, ZipArchiveMode.Create))
                {
                    z.CreateEntryFromFile(Path.Combine(playerDir, "tupic-unity.json"), "tupic-unity.json");
                    foreach (var path in build.Values.Cast<string>())
                        z.CreateEntryFromFile(Path.Combine(playerDir, path.Replace('/', Path.DirectorySeparatorChar)), path, System.IO.Compression.CompressionLevel.Fastest);
                }
                Debug.Log($"[Tupic] Package for Tupic Games: {zip} ({new FileInfo(zip).Length / (1024 * 1024.0):0.0} MB)");
                return zip;
            }
            finally
            {
                for (var i = restore.Count - 1; i >= 0; i--)
                {
                    try { restore[i](); }
                    catch (Exception e) { Debug.LogWarning("[Tupic] Could not restore a build setting: " + e.Message); }
                }
            }
        }

        static void BuildPlayerTo(string playerDir, string textureSubtarget, System.Collections.Generic.List<Action> restore)
        {
            if (textureSubtarget != null && !SetEnum(typeof(EditorUserBuildSettings), "webGLBuildSubtarget", textureSubtarget, restore))
                Debug.LogWarning("[Tupic] This Unity version has no WebGL texture subtarget setting; the build keeps the project's texture format.");
            if (Directory.Exists(playerDir)) Directory.Delete(playerDir, true);
            var scenes = EditorBuildSettings.scenes.Where(s => s.enabled).Select(s => s.path).ToArray();
            var report = BuildPipeline.BuildPlayer(scenes, playerDir, BuildTarget.WebGL, BuildOptions.None);
            if (report.summary.result != UnityEditor.Build.Reporting.BuildResult.Succeeded)
                throw new Exception("[Tupic] WebGL build failed: " + report.summary.result);
        }

        /// <summary>
        /// Settings that make a WebGL build fast on phones. Each one is recorded in restore first, so the project's
        /// own settings come back after the build. Settings this Unity version lacks are skipped with a log line.
        /// </summary>
        static void ApplyWebGLSettings(TupicBuildOptions options, System.Collections.Generic.List<Action> restore)
        {
            var compression = PlayerSettings.WebGL.compressionFormat;
            var fallback = PlayerSettings.WebGL.decompressionFallback;
            var caching = PlayerSettings.WebGL.dataCaching;
            var exceptions = PlayerSettings.WebGL.exceptionSupport;
            var company = PlayerSettings.companyName;
            restore.Add(() =>
            {
                PlayerSettings.WebGL.compressionFormat = compression;
                PlayerSettings.WebGL.decompressionFallback = fallback;
                PlayerSettings.WebGL.dataCaching = caching;
                PlayerSettings.WebGL.exceptionSupport = exceptions;
                PlayerSettings.companyName = company;
            });

            // Brotli: several times smaller to download; games-core serves it with Content-Encoding: br, so the
            // browser decodes it natively (no decompression fallback in JavaScript).
            PlayerSettings.WebGL.compressionFormat = options.Compress ? WebGLCompressionFormat.Brotli : WebGLCompressionFormat.Disabled;
            PlayerSettings.WebGL.decompressionFallback = false;
            // The data file is cached in IndexedDB: a second visit starts without downloading it again.
            PlayerSettings.WebGL.dataCaching = true;
            // Full exception support (with or without stack traces) slows every call; explicitly thrown exceptions
            // keep try/catch working. A project that chose None keeps it.
            if (exceptions == WebGLExceptionSupport.FullWithStacktrace || exceptions == WebGLExceptionSupport.FullWithoutStacktrace)
                PlayerSettings.WebGL.exceptionSupport = WebGLExceptionSupport.ExplicitlyThrownExceptionsOnly;
            PlayerSettings.companyName = "Tupic";

            // IL2CPP code tuned for speed rather than size, Release configuration; the discrete GPU where there is one.
            if (!CallWithEnum(typeof(PlayerSettings), "SetIl2CppCodeGeneration", "GetIl2CppCodeGeneration", "OptimizeSpeed", restore))
                Debug.Log("[Tupic] IL2CPP code generation setting not available; skipped.");
            if (!CallWithEnum(typeof(PlayerSettings), "SetIl2CppCompilerConfiguration", "GetIl2CppCompilerConfiguration", "Release", restore))
                Debug.Log("[Tupic] IL2CPP compiler configuration setting not available; skipped.");
            if (!SetEnum(typeof(PlayerSettings.WebGL), "powerPreference", "HighPerformance", restore))
                Debug.Log("[Tupic] WebGL power preference setting not available; skipped.");
        }

        /// <summary>Sets a static enum property by value name, if this Unity version has it; records the old value.</summary>
        static bool SetEnum(Type type, string property, string valueName, System.Collections.Generic.List<Action> restore)
        {
            var p = type.GetProperty(property, System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
            if (p == null || !p.CanWrite || !p.PropertyType.IsEnum || !Enum.IsDefined(p.PropertyType, valueName)) return false;
            var old = p.GetValue(null);
            restore.Add(() => p.SetValue(null, old));
            p.SetValue(null, Enum.Parse(p.PropertyType, valueName));
            return true;
        }

        /// <summary>Calls PlayerSettings.SetX(NamedBuildTarget.WebGL, enum value) if it exists; records GetX's value.</summary>
        static bool CallWithEnum(Type type, string setter, string getter, string valueName, System.Collections.Generic.List<Action> restore)
        {
            var target = UnityEditor.Build.NamedBuildTarget.WebGL;
            var flags = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static;
            var set = type.GetMethods(flags).FirstOrDefault(m => m.Name == setter && m.GetParameters().Length == 2 &&
                m.GetParameters()[0].ParameterType == target.GetType() && m.GetParameters()[1].ParameterType.IsEnum);
            if (set == null) return false;
            var enumType = set.GetParameters()[1].ParameterType;
            if (!Enum.IsDefined(enumType, valueName)) return false;
            var get = type.GetMethods(flags).FirstOrDefault(m => m.Name == getter && m.GetParameters().Length == 1 &&
                m.GetParameters()[0].ParameterType == target.GetType());
            if (get != null)
            {
                var old = get.Invoke(null, new object[] { target });
                restore.Add(() => set.Invoke(null, new object[] { target, old }));
            }
            set.Invoke(null, new object[] { target, Enum.Parse(enumType, valueName) });
            return true;
        }
    }

    /// <summary>How "Build WebGL for Tupic" builds. The defaults are what plays best on phones.</summary>
    public sealed class TupicBuildOptions
    {
        /// <summary>Brotli-compressed files (Tupic Games serves them with Content-Encoding). Off: uncompressed.</summary>
        public bool Compress = true;
        /// <summary>A second data file with ASTC textures, used on phones and tablets (about twice the build time).</summary>
        public bool MobileTextures = true;
        /// <summary>Device pixels per CSS pixel on phones and tablets: lower is faster; 1.5 looks sharp on most phones.</summary>
        public double MobileMaxPixelRatio = 1.5;
    }

    /// <summary>Batch mode: Unity -batchmode -quit -projectPath P -executeMethod Tupic.Editor.TupicBatch.SampleBuild -tupicOut DIR
    /// [-tupicUncompressed] [-tupicOneTextureFormat]</summary>
    public static class TupicBatch
    {
        public static void SampleBuild()
        {
            var args = Environment.GetCommandLineArgs();
            var i = Array.IndexOf(args, "-tupicOut");
            var outDir = i >= 0 && i + 1 < args.Length ? args[i + 1] : Path.GetFullPath("TupicBuild");
            TupicMenu.CreateSampleScene();
            TupicMenu.BuildWebGL(outDir, new TupicBuildOptions
            {
                Compress = Array.IndexOf(args, "-tupicUncompressed") < 0,
                MobileTextures = Array.IndexOf(args, "-tupicOneTextureFormat") < 0,
            });
        }
    }
}

using System.Globalization;
using UnityEngine;
using UnityEngine.SceneManagement;

// Post-processing and the cameras' HDR on the PS Vita (docs/performance.md).
// Every level's main camera has a PostProcessLayer (PPv2: Bloom at intensity 2-3.5 over a 1.5 threshold, a light
// lift/gain grading, a 0.3-0.4 vignette; the aiming's edge detection; XPostProcessing's glitches), whose Uber shader
// doesn't decompile, so the PS Vita can't draw it, and which would cost the GPU several full-screen passes a frame.
// With it off the rewriter (rewriter/Perf.cs, SkipPostProcessLayers) has PostProcessLayer.OnEnable call
// LayerEnabling first, which turns the component off before it makes anything: no command buffers, no
// OnRenderImage (a camera with one draws into a temporary texture and copies it), no per-frame work. Its volumes
// stay and the game's scripts still set their weights and settings; nothing reads them.
// What goes with it: the glow of the HDR sprites (Sprites/SpriteHDR), the grading's tint, the vignette, the poison's
// vignette and colour filter (ScreenFX), the aiming's edge lines, the glitches. AmplifyColor's LUT cameras (the
// darkness outside the lights, LightingMap, and the aiming's grey, AimingMask) are separate and stay.
//   -rub-postfx off|game     off: PostProcessLayer never runs (PS Vita default); game: as the game has it
//   -rub-hdr off|game        off: every camera without HDR and MSAA, as it starts to draw (PS Vita default; every
//                            camera of the game allows HDR, for Bloom)
//   -rub-vignette on|off     on: a fixed vignette sprite before the HUD in place of PPv2's (default off: a full screen
//                            of blending for the GPU). -rub-vignette-intensity <f> (0.35), -rub-vignette-smoothness <f> (0.4)
// Each layer kept off logs a RUB_POSTFX line (the first 8).
// Part of RubCompat; see Compat2018.cs.
namespace RubCompat
{
    public static class PostFx
    {
        static bool layersOff, hdrOff;
        static int skippedCount;

        static bool installed;

        // From Diag.Install, or from the first call the rewritten code makes (the first scene's objects start before Diag).
        internal static void Install(string[] args)
        {
            if (installed) return;
            installed = true;
            layersOff = RubFlags.Value(args, "-rub-postfx", "off", "game") == "off";
            hdrOff = RubFlags.Value(args, "-rub-hdr", "off", "game") == "off";
            if (hdrOff) Camera.onPreCull += WithoutHdr;
            if (RubFlags.Value(args, "-rub-lut-fold", "off", "off") == "on")  // memperf
                SceneManager.sceneLoaded += (scene, mode) => LutFold.Scan(scene);
            if (RubFlags.Value(args, "-rub-vignette", "off", "off") == "on")
                Vignette.Install(RubFlags.Number(args, "-rub-vignette-intensity", 0.35f), RubFlags.Number(args, "-rub-vignette-smoothness", 0.4f));
            string formats = "";
            if (RubFlags.Vita)
                foreach (RenderTextureFormat format in new[] { RenderTextureFormat.R8, RenderTextureFormat.ARGBHalf, RenderTextureFormat.RGB565 })
                    formats += " " + format + "=" + (SystemInfo.SupportsRenderTextureFormat(format) ? 1 : 0);
            Debug.Log("RUB_POSTFX layers " + (layersOff ? "off" : "game") + ", hdr " + (hdrOff ? "off" : "game") + formats);
        }

        // PostProcessLayer.OnEnable's start (rewriter SkipPostProcessLayers): true to return at once, the layer off.
        public static bool LayerEnabling(Behaviour layer)
        {
            if (!installed) Install(ProbeFiles.Args);
            if (!layersOff) return false;
            layer.enabled = false;
            if (++skippedCount <= 8) Debug.Log("RUB_POSTFX off: " + Hierarchy.Full(layer.transform));
            return true;
        }

        // PostProcessLayer.OnDisable's start: true to return at once. With the layers off none ever finished its OnEnable,
        // so none has anything to release (its OnDisable would stop on the fields OnEnable makes).
        public static bool LayerDisabling(Behaviour layer)
        {
            if (!installed) Install(ProbeFiles.Args);
            return layersOff;
        }

        static void WithoutHdr(Camera camera)
        {
            if (camera.allowHDR) camera.allowHDR = false;
            if (camera.allowMSAA) camera.allowMSAA = false;
        }
    }

    // memperf, -rub-lut-fold on|off (off by default until the console shows the picture is the same): each level's
    // AmplifyColor_Dark camera (depth 10, culling mask 0: it draws nothing) exists for its AmplifyColorEffect, the LUT
    // pass that darkens the picture outside the lights (LightingMap). A camera with an image effect renders into a
    // temporary texture with depth and, drawing nothing over a frame another camera drew, first copies the screen into it;
    // then the effect's pass writes the screen. Folded: the camera is turned off and its effect's OnRenderImage runs as
    // the main camera's (its parent's) image effect, on what the main camera drew. Same passes, one camera fewer (about
    // 0.7 ms of main thread on the PS Vita, Huntdown's measure), one full-screen copy fewer, 2-4 MB of temporaries fewer.
    // The aiming's AmplifyColor camera (AimingEffectGate turns it on while aiming) stays as it is.
    sealed class LutFold : MonoBehaviour
    {
        Camera dark, own;
        Behaviour effect;
        System.Action<RenderTexture, RenderTexture> render;

        internal static void Scan(Scene scene)
        {
            foreach (Camera cam in Object.FindObjectsOfType<Camera>())
            {
                if (!cam.enabled || cam.cullingMask != 0 || cam.targetTexture != null || cam.name.IndexOf("Dark", System.StringComparison.Ordinal) < 0)
                    continue;
                Behaviour fx = null;
                foreach (Behaviour b in cam.GetComponents<Behaviour>())
                    if (b != null && b.GetType().Name == "AmplifyColorEffect") fx = b;
                Camera main = cam.transform.parent != null ? cam.transform.parent.GetComponent<Camera>() : null;
                if (fx == null || main == null || main.targetTexture != null || main.GetComponent<LutFold>() != null) continue;
                System.Reflection.MethodInfo method = null;
                for (System.Type t = fx.GetType(); t != null && method == null; t = t.BaseType)
                    method = t.GetMethod("OnRenderImage", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public |
                                                          System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly);
                if (method == null) continue;
                var fold = main.gameObject.AddComponent<LutFold>();
                fold.dark = cam;
                fold.own = main;
                fold.effect = fx;
                fold.render = (System.Action<RenderTexture, RenderTexture>)System.Delegate.CreateDelegate(typeof(System.Action<RenderTexture, RenderTexture>), fx, method);
                cam.enabled = false;
                Debug.Log("RUB_LUT folded " + Hierarchy.Full(cam.transform) + " into " + main.name + " (" + scene.name + ")");
            }
        }

        void OnRenderImage(RenderTexture source, RenderTexture destination)
        {
            if (dark != null && effect != null && effect.enabled && dark.gameObject.activeInHierarchy)
            {
                dark.allowHDR = own.allowHDR;  // the effect picks its pass by its own camera's HDR
                render(source, destination);
            }
            else
                Graphics.Blit(source, destination);
        }
    }

    // -rub-vignette on: a black sprite, transparent at the centre, over the main camera's view at the front of its
    // last sorting layer, so the HUD (UICamera, depth 11) and AmplifyColor's grading (depth 10) come after it. Its
    // alpha is PPv2's classic vignette at its default roundness: 1 - (1 - |d|^2)^(5 smoothness), d = (uv - 0.5) 3 intensity.
    sealed class Vignette : MonoBehaviour
    {
        static Sprite sprite;
        SpriteRenderer shown;

        internal static void Install(float intensity, float smoothness)
        {
            const int width = 128, height = 72;
            var texture = new Texture2D(width, height, TextureFormat.RGBA32, false) { wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Bilinear, name = "RubVignette" };
            var pixels = new Color32[width * height];
            for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                {
                    float dx = Mathf.Abs((x + 0.5f) / width - 0.5f) * 3f * intensity, dy = Mathf.Abs((y + 0.5f) / height - 0.5f) * 3f * intensity;
                    float factor = Mathf.Pow(Mathf.Clamp01(1f - (dx * dx + dy * dy)), 5f * smoothness);
                    pixels[y * width + x] = new Color32(0, 0, 0, (byte)Mathf.RoundToInt((1f - factor) * 255f));
                }
            texture.SetPixels32(pixels);
            texture.Apply(false, true);
            sprite = Sprite.Create(texture, new Rect(0, 0, width, height), new Vector2(0.5f, 0.5f), width);  // 1 unit wide
            var holder = new GameObject("RubVignette");
            DontDestroyOnLoad(holder);
            holder.AddComponent<Vignette>();
            Debug.Log("RUB_POSTFX vignette intensity " + intensity.ToString(CultureInfo.InvariantCulture) + " smoothness " + smoothness.ToString(CultureInfo.InvariantCulture));
        }

        void LateUpdate()
        {
            Camera main = FrameCosts.MainCamera();
            if (main == null || !main.orthographic)
            {
                if (shown != null) shown.enabled = false;
                return;
            }
            if (shown == null || shown.transform.parent != main.transform)
            {
                if (shown != null) Destroy(shown.gameObject);
                var child = new GameObject("RubVignetteSprite");
                child.transform.SetParent(main.transform, false);
                shown = child.AddComponent<SpriteRenderer>();
                shown.sprite = sprite;
                SortingLayer[] layers = SortingLayer.layers;
                if (layers.Length > 0) shown.sortingLayerID = layers[layers.Length - 1].id;
                shown.sortingOrder = 32767;
                int mask = main.cullingMask, layer = 0;
                while (layer < 31 && (mask & (1 << layer)) == 0) layer++;
                child.layer = layer;
            }
            shown.enabled = true;
            float height = 2f * main.orthographicSize;
            shown.transform.localPosition = new Vector3(0f, 0f, main.nearClipPlane + 0.01f);
            shown.transform.localRotation = Quaternion.identity;
            Vector3 parentScale = main.transform.lossyScale;
            shown.transform.localScale = new Vector3(height * main.aspect / Safe(parentScale.x), height * 128f / 72f / Safe(parentScale.y), 1f);
        }

        static float Safe(float value)
        {
            return Mathf.Abs(value) < 1e-6f ? 1f : value;
        }
    }
}

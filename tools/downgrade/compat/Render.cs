using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text;
using UnityEngine;
using UnityEngine.SceneManagement;

// Rendering on the PS Vita (render agent; docs/performance.md, "Rendering").
//
// The console's engine spends about 20 us of the main thread on each renderer a camera draws, whatever its material,
// about 16 us more where the texture or material changes from the renderer before in drawing order, and about 0.7 ms on
// a camera with nothing to draw (Huntdown's and Butcher's measurements on the same console); dynamic batching changed
// nothing there. So the cuts here draw fewer renderers, fewer cameras and fewer material changes.
//
// Probes (off unless asked):
//   -rub-render-census <s>   every s seconds: each camera's main-thread time a frame (cull, draw, image effects after
//                            it; RUB_RENDER_TIME), and what it draws now: renderers in its culling mask and view, the
//                            material/texture changes in drawing order, distinct materials and textures, renderers with
//                            a MaterialPropertyBlock, material instances, alpha-0 sprites, BlendModeEffect/_2dxFX users,
//                            changes back to a texture already drawn in the same sorting layer (RUB_RENDER_CAM, _TOP);
//                            the Animators that run (RUB_ANIMATORS); the RectTransforms UGUI re-lays out (RUB_LAYOUT).
//                            The census itself is slow (a scan of every renderer): the frame it runs in is not timed.
//
// Cuts (each its flag; the PS Vita's default first):
//   -rub-static-sprites on|off   Sprites that never change (no Animator, script, Rigidbody2D or SortingGroup on them
//                            or above them, but the harmless SetAllChildsCullSR and CullSpriteRenddereByCamera) are drawn
//                            as one mesh per layer, sorting layer, order, material and texture, a second after their
//                            scene loads; the sprites' renderers are turned off. A few of them are checked each frame
//                            (on, active, moved, sprite, colour, order, material: all of them every -rub-static-check
//                            frames, default 8); a change puts the whole group back as sprites for the rest of the scene.
//                            NestlingLevel's 211 candles are three sprites each (flame, glow, light mask) plus 90
//                            skeletons: ~740 renderers in 8 meshes.
//   -rub-grass-share on|off  2DxFX GrassFX sprites (BeastLevel's 176) each have a material of their own, which
//                            _2dxFX_GrassFXManager sets to the same values every frame (one wind for all; Heat and
//                            Alpha per component): those with the same Heat and Alpha share one material, the manager
//                            sets 3 materials instead of 176, and neighbouring grass no longer changes material.
//   -rub-layout-filter on|off  UGUI re-lays out a RectTransform each time the engine reapplies its driven properties
//                            (RectTransform.reapplyDrivenProperties): BossUI's Animator animates 13 of its parts, so
//                            26 a frame in every boss fight, and for each UGUI's LayoutRebuilder looks for a layout
//                            group on the parent and a layout controller on it (two GetComponent calls, 13.5 us each on
//                            the console), to find none. With on, whether a RectTransform has either is remembered for
//                            5 s, and only those that do are marked for a rebuild, as before.
//   -rub-animator-half off|<names>  an experiment, off by default: the Animators whose controller has one of these
//                            comma-separated names (e.g. NestlingLava: 30 of NestlingLevel's 39 Animators, the Director
//                            phases' 4.8 ms) are updated by hand at half the frame rate, half of them each frame, with
//                            two frames' time: Animator.Update on a disabled Animator, its state kept.
//   -rub-dark-fold on|off    AmplifyColor_Dark, a camera that draws nothing, applies the
//                            level's darkness LUT after the main camera (a camera's cost, a copy of the frame and the
//                            LUT pass). With on, that camera is off and its AmplifyColorEffect's OnRenderImage runs as
//                            the main camera's last image effect: the same pass, without the camera and the copy.
//                            Whenever the game turns the dark camera on, it is turned off again and the fold applies;
//                            while its GameObject or effect is off, the main camera only copies. Should the effect's
//                            OnRenderImage throw, the fold stops for good and the dark camera is turned back on.
// Part of RubCompat; see Compat2018.cs.
namespace RubCompat
{
    public static class Render
    {
        static bool installed;
        internal static float censusEvery = -1f;
        internal static bool staticSprites, grassShare, darkFold, layoutFilter;
        internal static int staticCheck = 8;
        // perf5: static groups baked into a texture (-rub-static-bake)
        internal static bool bake;
        internal static float bakeScale = 0.5f, bakeOverlap = 2f, bakeMB = 6f;
        internal static bool bakeFlip;
        internal static HashSet<string> halfAnimators;
        static RenderRunner runner;

        internal static void Install(string[] args)
        {
            if (installed) return;
            installed = true;
            Perf5.Install(args);  // perf5
            censusEvery = System.Array.IndexOf(args, "-rub-render-census") < 0 ? -1f : RubFlags.Number(args, "-rub-render-census", 5f);
            staticSprites = RubFlags.Value(args, "-rub-static-sprites", "on", "off") == "on";
            grassShare = RubFlags.Value(args, "-rub-grass-share", "on", "off") == "on";
            darkFold = RubFlags.Value(args, "-rub-dark-fold", "on", "off") == "on";
            staticCheck = Mathf.Max(1, RubFlags.Int(args, "-rub-static-check", 8));
            layoutFilter = RubFlags.Value(args, "-rub-layout-filter", "on", "off") == "on";
            // perf5
            bake = staticSprites && RubFlags.Value(args, "-rub-static-bake", "off", "off") == "on";
            bakeScale = Mathf.Clamp(RubFlags.NumberAt(args, "-rub-static-bake", 2, 0.5f), 0.125f, 1f);
            bakeOverlap = Mathf.Max(1f, RubFlags.Number(args, "-rub-bake-overlap", 2f));
            bakeMB = RubFlags.Number(args, "-rub-bake-mb", 6f);
            bakeFlip = RubFlags.Has(args, "-rub-bake-flip");
            if (bake) Debug.Log("RUB_PERF5 static bake on: scale " + bakeScale.ToString("F3", CultureInfo.InvariantCulture) + " of the screen's texels, groups covering " +
                                bakeOverlap.ToString("F1", CultureInfo.InvariantCulture) + "x their area or more, at most " + bakeMB.ToString("F1", CultureInfo.InvariantCulture) + " MB a scene");
            string half = RubFlags.Value(args, "-rub-animator-half", "off", "off");
            if (half != "off") halfAnimators = new HashSet<string>(half.Split(','));
            if (layoutFilter) layoutFilter = LayoutFilter.Install();
            Debug.Log("RUB_RENDER static sprites " + (staticSprites ? "on (all checked every " + staticCheck + " frames)" : "off") +
                      ", grass materials " + (grassShare ? "shared" : "game") + ", dark camera " + (darkFold ? "folded into the main camera" : "game") +
                      ", layout marks " + (layoutFilter ? "filtered" : "game") +
                      (censusEvery > 0 ? ", census every " + censusEvery.ToString("F0", CultureInfo.InvariantCulture) + " s" : ""));
            if (halfAnimators != null) Debug.Log("RUB_RENDER Animators at half rate: " + string.Join(",", new List<string>(halfAnimators).ToArray()));
            if (!staticSprites && !grassShare && !darkFold && censusEvery <= 0 && halfAnimators == null) return;
            var go = new GameObject("RubRender");
            Object.DontDestroyOnLoad(go);
            // A MonoBehaviour of RubCompat's needs its MonoScript in the data build (globalgamemanagers.assets): a
            // code module on older data has none, and AddComponent gives null.
            try { runner = go.AddComponent<RenderRunner>(); } catch (System.Exception) { runner = null; }
            if (runner == null)
            {
                Debug.Log("RUB_RENDER this data build has no MonoScript for RenderRunner (made before compat/Render.cs): static sprites, grass and dark fold off");
                Object.Destroy(go);
                staticSprites = grassShare = darkFold = false;
                censusEvery = -1f;
                return;
            }
            SceneManager.sceneLoaded += (scene, mode) => runner.SceneLoaded(scene);
            SceneManager.sceneUnloaded += scene => runner.SceneUnloaded(scene);
        }

        internal static string Path(Transform t)
        {
            return Hierarchy.Path(t, 4);
        }
    }

    public sealed class RenderRunner : MonoBehaviour
    {
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        // ---- scene loads: grass materials, then static sprites, a second after the scene loads ----

        internal void SceneLoaded(Scene scene)
        {
            if (scene.name == "SceneTransition") return;
            if (Render.grassShare || Render.staticSprites || Render.halfAnimators != null) StartCoroutine(AfterLoad(scene));
        }

        internal void SceneUnloaded(Scene scene)
        {
            foreach (Group g in groups) if (g.scene == scene) ReleaseBake(g);  // perf5
            groups.RemoveAll(g => g.scene == scene);
            bakedBytes.Remove(scene.GetHashCode());
            members.RemoveAll(m => m.group == null || m.group.scene == scene);
        }

        IEnumerator AfterLoad(Scene scene)
        {
            float until = Time.realtimeSinceStartup + 1f;
            while (Time.realtimeSinceStartup < until) yield return null;
            if (!scene.isLoaded) yield break;
            if (Render.grassShare) ShareGrass(scene);
            if (Render.staticSprites) CombineStatic(scene);
            if (Render.halfAnimators != null) HalveAnimators(scene);
        }

        // -rub-animator-half
        sealed class Halved
        {
            internal Animator animator;
            internal float time;
        }

        readonly List<Halved> halved = new List<Halved>();
        int halfParity;

        void HalveAnimators(Scene scene)
        {
            int n = 0;
            foreach (GameObject root in scene.GetRootGameObjects())
                foreach (Animator a in root.GetComponentsInChildren<Animator>(true))
                {
                    if (a.runtimeAnimatorController == null || !Render.halfAnimators.Contains(a.runtimeAnimatorController.name)) continue;
                    if (halved.Exists(h => h.animator == a)) continue;
                    a.keepAnimatorControllerStateOnDisable = true;
                    a.enabled = false;
                    halved.Add(new Halved { animator = a });
                    n++;
                }
            if (n > 0) Debug.Log("RUB_RENDER " + scene.name + ": " + n + " Animators at half rate");
        }

        void UpdateHalved()
        {
            halfParity ^= 1;
            float dt = Time.deltaTime;
            for (int i = halved.Count - 1; i >= 0; i--)
            {
                Halved h = halved[i];
                if (h.animator == null)
                {
                    halved.RemoveAt(i);
                    continue;
                }
                if (h.animator.enabled) h.animator.enabled = false;  // the game turned it on again
                h.time += dt;
                if ((i & 1) != halfParity || !h.animator.gameObject.activeInHierarchy) continue;
                h.animator.Update(h.time);
                h.time = 0f;
            }
        }

        // -rub-grass-share
        static System.Type grassType, managerType;
        static FieldInfo heatField, alphaField, forceField;
        static MethodInfo rebuild;

        static void ShareGrass(Scene scene)
        {
            if (grassType == null)
            {
                // perf3: the PS Vita's assembly is Recovered.Firstpass (the plugin's name); "Assembly-CSharp-firstpass" only
                // resolves on the Windows Mono player, so on the console the share never ran (no 'grass ... share' line)
                grassType = System.Type.GetType("_2dxFX_GrassFX, Recovered.Firstpass") ?? System.Type.GetType("_2dxFX_GrassFX, Assembly-CSharp-firstpass");
                managerType = System.Type.GetType("_2dxFX_GrassFXManager, Recovered.Firstpass") ?? System.Type.GetType("_2dxFX_GrassFXManager, Assembly-CSharp-firstpass");
                if (grassType == null)
                {
                    Debug.Log("RUB_RENDER grass: no _2dxFX_GrassFX type, materials left as they are");
                    return;
                }
                const BindingFlags F = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                heatField = grassType.GetField("Heat", F);
                alphaField = grassType.GetField("_Alpha", F);
                forceField = grassType.GetField("ForceMaterial", F);
                if (managerType != null) rebuild = managerType.GetMethod("RebuildPrimary", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
            }
            if (heatField == null || alphaField == null) return;
            var shared = new Dictionary<string, Material>();
            int changed = 0, seen = 0;
            foreach (Object o in Object.FindObjectsOfType(grassType))
            {
                var grass = (MonoBehaviour)o;
                if (grass.gameObject.scene != scene) continue;
                if (forceField != null && forceField.GetValue(grass) as Material != null) continue;
                var sprite = grass.GetComponent<SpriteRenderer>();
                if (sprite == null) continue;
                Material material = sprite.sharedMaterial;
                if (material == null || material.shader == null || material.shader.name != "2DxFX/Standard/GrassFX") continue;
                seen++;
                string key = ((float)heatField.GetValue(grass)).ToString("R", Inv) + "/" + ((float)alphaField.GetValue(grass)).ToString("R", Inv) + "/" +
                             material.renderQueue + "/" + string.Join(" ", material.shaderKeywords);
                Material canonical;
                if (!shared.TryGetValue(key, out canonical))
                {
                    shared[key] = material;
                    continue;
                }
                if (canonical == material) continue;
                sprite.sharedMaterial = canonical;
                changed++;
            }
            if (changed > 0 && rebuild != null) rebuild.Invoke(null, null);
            if (seen > 0) Debug.Log("RUB_RENDER " + scene.name + ": grass " + seen + " sprites now share " + shared.Count + " materials (" + changed + " changed)");
        }

        // -rub-static-sprites
        sealed class Group
        {
            internal Scene scene;
            internal GameObject mesh;
            internal readonly List<Member> members = new List<Member>();
            internal bool dissolved;
            internal readonly List<RenderTexture> bakedTextures = new List<RenderTexture>();  // perf5: -rub-static-bake
            internal readonly List<Object> bakedObjects = new List<Object>();
        }

        sealed class Member
        {
            internal Group group;
            internal SpriteRenderer renderer;
            internal GameObject go;
            internal Transform transform;
            internal Sprite sprite;
            internal Color color;
            internal int order;
            internal Material material;
        }

        static readonly HashSet<string> HarmlessScripts = new HashSet<string> { "SetAllChildsCullSR", "CullSpriteRenddereByCamera" };
        readonly List<Group> groups = new List<Group>();
        readonly List<Member> members = new List<Member>();
        readonly HashSet<int> refused = new HashSet<int>();  // dissolved sprites, by renderer id: not combined again
        int checkIndex;

        static bool Eligible(SpriteRenderer sr, Dictionary<Transform, bool> staticAbove)
        {
            if (!sr.enabled || sr.sprite == null || sr.drawMode != SpriteDrawMode.Simple || sr.maskInteraction != SpriteMaskInteraction.None) return false;
            Material material = sr.sharedMaterial;
            if (material == null || sr.sharedMaterials.Length != 1) return false;  // (a SpriteRenderer always has a property block: its texture)
            // shaders other than the sprite ones may read the vertex colour where a SpriteRenderer gives _RendererColor
            if (sr.color != Color.white && !material.shader.name.StartsWith("Sprites/")) return false;
            return StaticAbove(sr.transform, staticAbove);
        }

        // Nothing on the transform or above it that moves, animates or re-sorts it.
        static readonly List<Component> scratch = new List<Component>();

        static bool StaticAbove(Transform t, Dictionary<Transform, bool> cache)
        {
            if (t == null) return true;
            bool known;
            if (cache.TryGetValue(t, out known)) return known;
            bool ok = !(t is RectTransform);
            if (ok)
            {
                scratch.Clear();
                t.GetComponents(scratch);
                foreach (Component c in scratch)
                {
                    if (c == null) continue;  // missing script
                    if (c is Transform || c is SpriteRenderer || c is Collider2D) continue;
                    var mb = c as MonoBehaviour;
                    if (mb != null && HarmlessScripts.Contains(mb.GetType().Name)) continue;
                    ok = false;  // Animator, Animation, Rigidbody2D, SortingGroup, ParticleSystem, scripts...
                    break;
                }
            }
            if (ok) ok = StaticAbove(t.parent, cache);
            cache[t] = ok;
            return ok;
        }

        void CombineStatic(Scene scene)
        {
            var cache = new Dictionary<Transform, bool>();
            var byKey = new Dictionary<string, List<SpriteRenderer>>();
            var order = new List<string>();
            int sprites = 0;
            var all = new List<SpriteRenderer>();
            foreach (GameObject root in scene.GetRootGameObjects())
            {
                if (!root.activeInHierarchy) continue;
                root.GetComponentsInChildren(false, all);
                foreach (SpriteRenderer sr in all)
                {
                    sprites++;
                    if (refused.Contains(sr.GetInstanceID()) || !Eligible(sr, cache)) continue;
                    Texture texture = sr.sprite.texture;
                    string key = sr.gameObject.layer + "/" + sr.sortingLayerID + "/" + sr.sortingOrder + "/" + sr.sharedMaterial.GetInstanceID() + "/" +
                                 (texture == null ? 0 : texture.GetInstanceID());
                    List<SpriteRenderer> list;
                    if (!byKey.TryGetValue(key, out list))
                    {
                        byKey[key] = list = new List<SpriteRenderer>();
                        order.Add(key);
                    }
                    list.Add(sr);
                }
            }
            int combined = 0, meshes = 0;
            foreach (string key in order)
            {
                List<SpriteRenderer> list = byKey[key];
                if (list.Count < 3) continue;
                // back to front, as Unity draws same-order sprites for an orthographic camera looking along +z
                list.Sort((a, b) => b.transform.position.z.CompareTo(a.transform.position.z));
                int start = 0;
                while (start < list.Count)
                {
                    int vertices = 0, end = start;
                    while (end < list.Count && vertices + list[end].sprite.vertices.Length <= 60000) vertices += list[end++].sprite.vertices.Length;
                    if (end == start) end = start + 1;
                    if (end - start >= 3)
                    {
                        Build(scene, list, start, end);
                        combined += end - start;
                        meshes++;
                    }
                    start = end;
                }
            }
            Debug.Log("RUB_RENDER " + scene.name + ": static sprites " + combined + " of " + sprites + " drawn as " + meshes + " meshes");
        }

        static readonly List<Vector3> vertexList = new List<Vector3>();
        static readonly List<Vector2> uvList = new List<Vector2>();
        static readonly List<Color32> colorList = new List<Color32>();
        static readonly List<int> triangleList = new List<int>();
        static MaterialPropertyBlock block;

        void Build(Scene scene, List<SpriteRenderer> list, int start, int end)
        {
            vertexList.Clear();
            uvList.Clear();
            colorList.Clear();
            triangleList.Clear();
            var group = new Group { scene = scene };
            SpriteRenderer first = list[start];
            for (int i = start; i < end; i++)
            {
                SpriteRenderer sr = list[i];
                Sprite sprite = sr.sprite;
                Vector2[] v = sprite.vertices, uv = sprite.uv;
                ushort[] tris = sprite.triangles;
                Matrix4x4 m = sr.transform.localToWorldMatrix;
                float fx = sr.flipX ? -1f : 1f, fy = sr.flipY ? -1f : 1f;
                Color32 color = sr.color;
                int baseIndex = vertexList.Count;
                for (int k = 0; k < v.Length; k++)
                {
                    vertexList.Add(m.MultiplyPoint3x4(new Vector3(v[k].x * fx, v[k].y * fy, 0f)));
                    uvList.Add(uv[k]);
                    colorList.Add(color);
                }
                // the winding of a mirrored sprite reversed, for shaders that cull back faces
                bool mirrored = m.determinant * fx * fy < 0f;
                for (int k = 0; k + 2 < tris.Length; k += 3)
                {
                    triangleList.Add(baseIndex + tris[k]);
                    triangleList.Add(baseIndex + (mirrored ? tris[k + 2] : tris[k + 1]));
                    triangleList.Add(baseIndex + (mirrored ? tris[k + 1] : tris[k + 2]));
                }
                var member = new Member
                {
                    group = group, renderer = sr, go = sr.gameObject, transform = sr.transform, sprite = sprite, color = sr.color,
                    order = sr.sortingOrder, material = sr.sharedMaterial,
                };
                group.members.Add(member);
            }
            var mesh = new Mesh { name = "RubStatic" };
            if (vertexList.Count > 65535) mesh.indexFormat = UnityEngine.Rendering.IndexFormat.UInt32;
            mesh.SetVertices(vertexList);
            mesh.SetUVs(0, uvList);
            mesh.SetColors(colorList);
            mesh.SetTriangles(triangleList, 0);
            mesh.RecalculateBounds();
            var go = new GameObject("RubStatic " + first.name);
            SceneManager.MoveGameObjectToScene(go, scene);
            go.layer = first.gameObject.layer;
            go.AddComponent<MeshFilter>().sharedMesh = mesh;
            var mr = go.AddComponent<MeshRenderer>();
            mr.sharedMaterial = first.sharedMaterial;
            mr.sortingLayerID = first.sortingLayerID;
            mr.sortingOrder = first.sortingOrder;
            mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            mr.receiveShadows = false;
            mr.lightProbeUsage = UnityEngine.Rendering.LightProbeUsage.Off;
            mr.reflectionProbeUsage = UnityEngine.Rendering.ReflectionProbeUsage.Off;
            mr.motionVectorGenerationMode = MotionVectorGenerationMode.ForceNoMotion;
            if (block == null) block = new MaterialPropertyBlock();
            block.Clear();
            if (first.sprite.texture != null) block.SetTexture("_MainTex", first.sprite.texture);
            if (first.sprite.associatedAlphaSplitTexture != null) block.SetTexture("_AlphaTex", first.sprite.associatedAlphaSplitTexture);
            // what a SpriteRenderer gives the sprite shaders (UnitySprites.cginc): its colour is in the vertices here
            block.SetColor("_RendererColor", Color.white);
            block.SetVector("_Flip", new Vector4(1f, 1f, 1f, 1f));
            block.SetFloat("EnableExternalAlpha", first.sprite.associatedAlphaSplitTexture != null ? 1f : 0f);
            mr.SetPropertyBlock(block);
            group.mesh = go;
            if (Render.bake) Bake(group, mesh, mr, first, list, start, end);  // perf5
            foreach (Member member in group.members)
            {
                member.renderer.enabled = false;
                member.transform.hasChanged = false;
                members.Add(member);
            }
            groups.Add(group);
        }

        // A few members a frame: all of them every -rub-static-check frames.
        void CheckStatic()
        {
            int count = members.Count;
            if (count == 0) return;
            int n = Mathf.Min(count, Mathf.CeilToInt(count / (float)Render.staticCheck));
            for (int i = 0; i < n; i++)
            {
                if (checkIndex >= members.Count) checkIndex = 0;
                if (members.Count == 0) return;
                Member m = members[checkIndex++];
                if (m.group.dissolved) continue;
                string why = null;
                if (m.renderer == null) why = "destroyed";
                else if (m.renderer.enabled) why = "turned on";
                else if (!m.go.activeInHierarchy) why = "deactivated";
                else if (m.transform.hasChanged) why = "moved";
                else if (m.renderer.sprite != m.sprite) why = "sprite";
                else if (m.renderer.color != m.color) why = "colour";
                else if (m.renderer.sortingOrder != m.order) why = "order";
                else if (m.renderer.sharedMaterial != m.material) why = "material";
                if (why != null) Dissolve(m.group, m, why);
            }
            if (dirty)
            {
                members.RemoveAll(x => x.group.dissolved);
                groups.RemoveAll(x => x.dissolved);
                dirty = false;
            }
        }

        bool dirty;

        // ---- perf5: -rub-static-bake ----
        // A static group under Sprites/Default (premultiplied alpha, One OneMinusSrcAlpha) whose sprites cover their
        // area several times over (NestlingLevel's 211 candle glows, its light masks) is drawn once into textures, tiles
        // of Tile texels over the group's bounds where a sprite reaches, cleared to transparent black, and shown as one
        // quad per tile under the premultiplied particle shader (texture x vertex colour x vertex alpha, all white: the
        // texture as it is, One OneMinusSrcAlpha). Blending over is associative, so the tiles give the group's own result:
        // its sprites are drawn together already (one mesh, one sorting slot). The GPU fills each tile once instead of
        // every sprite's area. The tiles have bakeScale of the screen's texels per unit (the glows and masks are smooth).
        static Shader premultiplied;
        static bool premultipliedLooked;
        readonly Dictionary<int, long> bakedBytes = new Dictionary<int, long>();
        static UnityEngine.Rendering.CommandBuffer bakeBuffer;
        const int Tile = 256;

        void Bake(Group group, Mesh mesh, MeshRenderer mr, SpriteRenderer first, List<SpriteRenderer> list, int start, int end)
        {
            Material material = first.sharedMaterial;
            if (material == null || material.shader == null || material.shader.name != "Sprites/Default") return;
            if (first.sprite.associatedAlphaSplitTexture != null) return;
            Camera view = Camera.main;
            if (view == null || !view.orthographic || view.orthographicSize <= 0f) return;
            if (!premultipliedLooked)
            {
                premultipliedLooked = true;
                premultiplied = Shader.Find("Legacy Shaders/Particles/Alpha Blended Premultiply");
                Debug.Log("RUB_PERF5 bake shader " + (premultiplied != null && premultiplied.isSupported ? "found" : "MISSING: no bakes"));
            }
            if (premultiplied == null || !premultiplied.isSupported) return;
            Bounds b = mesh.bounds;
            float perUnit = Screen.height / (2f * view.orthographicSize) * Render.bakeScale;
            float tileUnits = Tile / perUnit;
            int nx = Mathf.Max(1, Mathf.CeilToInt(b.size.x / tileUnits)), ny = Mathf.Max(1, Mathf.CeilToInt(b.size.y / tileUnits));
            if (nx * ny > 4096) return;
            var used = new bool[nx * ny];
            float sum = 0f;
            for (int i = start; i < end; i++)
            {
                Bounds sb = list[i].bounds;
                sum += sb.size.x * sb.size.y;
                int x0 = Mathf.Clamp(Mathf.FloorToInt((sb.min.x - b.min.x) / tileUnits), 0, nx - 1), x1 = Mathf.Clamp(Mathf.FloorToInt((sb.max.x - b.min.x) / tileUnits), 0, nx - 1);
                int y0 = Mathf.Clamp(Mathf.FloorToInt((sb.min.y - b.min.y) / tileUnits), 0, ny - 1), y1 = Mathf.Clamp(Mathf.FloorToInt((sb.max.y - b.min.y) / tileUnits), 0, ny - 1);
                for (int y = y0; y <= y1; y++) for (int x = x0; x <= x1; x++) used[y * nx + x] = true;
            }
            int tiles = 0;
            foreach (bool u in used) if (u) tiles++;
            float tilesArea = tiles * tileUnits * tileUnits;
            if (tiles == 0 || sum < tilesArea * Render.bakeOverlap)
            {
                Debug.Log("RUB_PERF5 not baked: " + first.name + "@" + first.sortingLayerName + " " + (end - start) + " sprites cover " + (tiles == 0 ? 0f : sum / tilesArea).ToString("F2", Inv) + "x their " + tiles + " tiles");
                return;
            }
            long bytes = (long)tiles * Tile * Tile * 4, spent;
            bakedBytes.TryGetValue(group.scene.GetHashCode(), out spent);
            if (spent + bytes > Render.bakeMB * 1048576f) { Debug.Log("RUB_PERF5 bake skipped (scene budget): " + first.name + " " + tiles + " tiles"); return; }
            if (bakeBuffer == null) bakeBuffer = new UnityEngine.Rendering.CommandBuffer { name = "RubBake" };
            float v0 = Render.bakeFlip ? 1f : 0f, v1 = Render.bakeFlip ? 0f : 1f;
            var white = new Color32(255, 255, 255, 255);
            float z = b.center.z;
            Matrix4x4 flipZ = Matrix4x4.Scale(new Vector3(1f, 1f, -1f));
            float half = tileUnits * 0.5f;
            Matrix4x4 projection = Matrix4x4.Ortho(-half, half, -half, half, 0.01f, b.size.z + 2f);
            for (int y = 0; y < ny; y++)
                for (int x = 0; x < nx; x++)
                {
                    if (!used[y * nx + x]) continue;
                    float cx = b.min.x + (x + 0.5f) * tileUnits, cy = b.min.y + (y + 0.5f) * tileUnits;
                    var rt = new RenderTexture(Tile, Tile, 0, RenderTextureFormat.ARGB32) { name = "RubBake " + first.name, filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp, useMipMap = false };
                    if (!rt.Create()) { Destroy(rt); continue; }
                    // an orthographic view of the tile, looking along +z as the game's cameras do
                    Matrix4x4 viewMatrix = flipZ * Matrix4x4.TRS(new Vector3(cx, cy, b.min.z - 1f), Quaternion.identity, Vector3.one).inverse;
                    bakeBuffer.Clear();
                    bakeBuffer.SetRenderTarget(rt);
                    bakeBuffer.ClearRenderTarget(false, true, new Color(0f, 0f, 0f, 0f));
                    bakeBuffer.SetViewProjectionMatrices(viewMatrix, projection);
                    bakeBuffer.DrawMesh(mesh, Matrix4x4.identity, material, 0, 0, block);
                    Graphics.ExecuteCommandBuffer(bakeBuffer);
                    var quad = new Mesh { name = "RubBaked" };
                    quad.vertices = new[] { new Vector3(cx - half, cy - half, z), new Vector3(cx + half, cy - half, z), new Vector3(cx - half, cy + half, z), new Vector3(cx + half, cy + half, z) };
                    quad.uv = new[] { new Vector2(0f, v0), new Vector2(1f, v0), new Vector2(0f, v1), new Vector2(1f, v1) };
                    quad.colors32 = new[] { white, white, white, white };
                    quad.triangles = new[] { 0, 2, 1, 2, 3, 1 };
                    quad.RecalculateBounds();
                    var shown = new Material(premultiplied) { name = "RubBaked " + first.name, mainTexture = rt };
                    var tile = new GameObject("RubBaked " + first.name);
                    tile.layer = group.mesh.layer;
                    tile.transform.SetParent(group.mesh.transform, false);
                    tile.AddComponent<MeshFilter>().sharedMesh = quad;
                    var tr = tile.AddComponent<MeshRenderer>();
                    tr.sharedMaterial = shown;
                    tr.sortingLayerID = mr.sortingLayerID;
                    tr.sortingOrder = mr.sortingOrder;
                    tr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                    tr.receiveShadows = false;
                    tr.lightProbeUsage = UnityEngine.Rendering.LightProbeUsage.Off;
                    tr.reflectionProbeUsage = UnityEngine.Rendering.ReflectionProbeUsage.Off;
                    group.bakedTextures.Add(rt);
                    group.bakedObjects.Add(quad);
                    group.bakedObjects.Add(shown);
                }
            bakeBuffer.Clear();
            RenderTexture.active = null;
            if (group.bakedTextures.Count == 0) return;
            mr.enabled = false;  // the group's own mesh stays, off, for a dissolve; its tiles draw it
            bakedBytes[group.scene.GetHashCode()] = spent + bytes;
            Debug.Log("RUB_PERF5 baked " + (end - start) + " sprites (" + first.name + "@" + first.sortingLayerName + ", layer " + first.gameObject.layer +
                      ") covering " + (sum / tilesArea).ToString("F1", Inv) + "x their " + tiles + " tiles of " + Tile + " (bounds " + b.size.x.ToString("F1", Inv) + "x" +
                      b.size.y.ToString("F1", Inv) + ", " + (bytes / 1048576f).ToString("F2", Inv) + " MB)");
        }

        void ReleaseBake(Group group)
        {
            foreach (Object o in group.bakedObjects) if (o != null) Destroy(o);
            foreach (RenderTexture rt in group.bakedTextures)
            {
                if (rt == null) continue;
                rt.Release();
                Destroy(rt);
            }
            group.bakedObjects.Clear();
            group.bakedTextures.Clear();
        }

        void Dissolve(Group group, Member cause, string why)
        {
            group.dissolved = true;
            dirty = true;
            foreach (Member m in group.members)
            {
                if (m.renderer == null) continue;
                refused.Add(m.renderer.GetInstanceID());
                m.renderer.enabled = true;  // an inactive one is drawn again only if the game reactivates it, as before
            }
            ReleaseBake(group);  // perf5
            if (group.mesh != null)
            {
                var filter = group.mesh.GetComponent<MeshFilter>();
                if (filter != null && filter.sharedMesh != null) Destroy(filter.sharedMesh);
                Destroy(group.mesh);
            }
            Debug.Log("RUB_RENDER static group of " + group.members.Count + " back to sprites (" + why + ": " +
                      (cause.transform != null ? Render.Path(cause.transform) : "?") + ")");
        }

        // ---- the dark camera folded into the main camera ----

        sealed class Fold
        {
            internal Camera dark;
            internal Behaviour effect;
            internal DarkFold target;
        }

        readonly List<Fold> folds = new List<Fold>();
        float nextFoldScan;

        void ScanFolds()
        {
            folds.RemoveAll(f => f.dark == null || f.effect == null || f.target == null);
            foreach (Camera camera in Camera.allCameras)  // enabled cameras only: the ones not folded yet
            {
                if (camera.name != "AmplifyColor_Dark") continue;
                Behaviour effect = null;
                foreach (MonoBehaviour mb in camera.GetComponents<MonoBehaviour>())
                    if (mb != null && mb.GetType().Name == "AmplifyColorEffect") effect = mb;
                if (effect == null) continue;
                Camera main = null;
                for (Transform t = camera.transform.parent; t != null && main == null; t = t.parent)
                {
                    Camera c = t.GetComponent<Camera>();
                    if (c != null && c.targetTexture == null && c.name == "Main Camera") main = c;
                }
                if (main == null) main = FrameCosts.MainCamera();
                if (main == null || main.depth >= camera.depth) continue;
                Fold fold = folds.Find(f => f.dark == camera);
                if (fold == null)
                {
                    var target = main.GetComponent<DarkFold>();
                    if (target == null)
                    {
                        try { target = main.gameObject.AddComponent<DarkFold>(); } catch (System.Exception) { target = null; }
                    }
                    if (target == null)
                    {
                        Debug.Log("RUB_RENDER no MonoScript for DarkFold in this data build: dark camera left as is");
                        Render.darkFold = false;
                        return;
                    }
                    fold = new Fold { dark = camera, effect = effect, target = target };
                    target.Set(effect);
                    folds.Add(fold);
                    Debug.Log("RUB_RENDER dark camera folded into " + Render.Path(main.transform));
                }
                camera.enabled = false;
            }
        }

        void Update()
        {
            if (halved.Count > 0) UpdateHalved();
        }

        void LateUpdate()
        {
            if (Render.staticSprites) CheckStatic();
            if (Render.darkFold && !DarkFold.broken)
            {
                // the game turning a dark camera back on: cheap check of the known ones each frame, a scan each second
                foreach (Fold f in folds)
                    if (f.dark != null && f.dark.enabled) f.dark.enabled = false;
                if (Time.unscaledTime >= nextFoldScan)
                {
                    nextFoldScan = Time.unscaledTime + 1f;
                    ScanFolds();
                }
            }
            if (Render.censusEvery > 0) CensusTick();
        }

        // ---- census ----

        sealed class CameraTime
        {
            internal string name;
            internal double cull, draw, after;
            internal int frames;
        }

        readonly Dictionary<int, CameraTime> cameraTimes = new Dictionary<int, CameraTime>();
        readonly System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();
        CameraTime current;
        long mark;
        int phase;  // 0 none, 1 culling, 2 drawing, 3 after (image effects)
        bool timing, hooked;
        float nextCensus;
        int censusFrame = -1, timedFrames;
        double frameRender;
        readonly Dictionary<int, int> layoutCounts = new Dictionary<int, int>();
        readonly Dictionary<int, RectTransform> layoutObjects = new Dictionary<int, RectTransform>();
        int layoutFrames;

        void Hook()
        {
            hooked = true;
            Camera.onPreCull += c => CameraEvent(c, 1);
            Camera.onPreRender += c => CameraEvent(c, 2);
            Camera.onPostRender += c => CameraEvent(c, 3);
            RectTransform.reapplyDrivenProperties += rt =>
            {
                if (rt == null) return;
                int id = rt.GetInstanceID();
                int n;
                layoutCounts.TryGetValue(id, out n);
                layoutCounts[id] = n + 1;
                layoutObjects[id] = rt;
            };
            StartCoroutine(EndOfFrames());
            nextCensus = Time.realtimeSinceStartup + Render.censusEvery;
        }

        void Close(long now)
        {
            if (current == null) return;
            double ms = (now - mark) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            if (phase == 1) current.cull += ms;
            else if (phase == 2) current.draw += ms;
            else if (phase == 3) current.after += ms;
            frameRender += ms;
        }

        void CameraEvent(Camera camera, int next)
        {
            if (!timing) return;
            long now = clock.ElapsedTicks;
            if (next == 1 || current == null)
            {
                Close(now);
                CameraTime time;
                int id = camera.GetInstanceID();
                if (!cameraTimes.TryGetValue(id, out time)) cameraTimes[id] = time = new CameraTime { name = camera.name.Replace(' ', '_') };
                current = time;
                current.frames++;
            }
            else Close(now);
            mark = now;
            phase = next;
        }

        IEnumerator EndOfFrames()
        {
            var end = new WaitForEndOfFrame();
            while (true)
            {
                yield return end;
                if (timing)
                {
                    Close(clock.ElapsedTicks);
                    timedFrames++;
                }
                current = null;
                phase = 0;
                timing = Time.frameCount != censusFrame;  // the census frame's own scan isn't timed
            }
        }

        void CensusTick()
        {
            if (!hooked) Hook();
            layoutFrames++;
            if (Time.realtimeSinceStartup < nextCensus) return;
            nextCensus = Time.realtimeSinceStartup + Render.censusEvery;
            censusFrame = Time.frameCount + 1;
            timing = false;
            try
            {
                ReportTimes();
                Census();
                ReportAnimators();
                ReportLayout();
            }
            catch (System.Exception e)
            {
                Debug.Log("RUB_RENDER census failed: " + e);
            }
        }

        void ReportTimes()
        {
            if (timedFrames == 0) return;
            var line = new StringBuilder("RUB_RENDER_TIME ms/frame over ").Append(timedFrames).Append(" frames: cameras=")
                .Append((frameRender / timedFrames).ToString("F2", Inv));
            foreach (CameraTime t in cameraTimes.Values)
            {
                if (t.frames == 0) continue;
                line.Append(' ').Append(t.name).Append("=cull ").Append((t.cull / timedFrames).ToString("F2", Inv))
                    .Append("+draw ").Append((t.draw / timedFrames).ToString("F2", Inv))
                    .Append("+after ").Append((t.after / timedFrames).ToString("F2", Inv))
                    .Append(" (x").Append((t.frames / (float)timedFrames).ToString("F1", Inv)).Append(')');
                t.cull = t.draw = t.after = 0;
                t.frames = 0;
            }
            Debug.Log(line.ToString());
            timedFrames = 0;
            frameRender = 0;
        }

        sealed class Drawn
        {
            internal Renderer renderer;
            internal int sortLayer, order;
            internal float distance;
            internal int material, texture;
            internal string textureName, materialName;
        }

        static readonly List<MonoBehaviour> behaviours = new List<MonoBehaviour>();

        void Census()
        {
            Renderer[] renderers = FindObjectsOfType<Renderer>();
            Camera[] cameras = Camera.allCameras;
            System.Array.Sort(cameras, (a, b) => a.depth.CompareTo(b.depth));
            foreach (Camera camera in cameras)
            {
                Plane[] planes = GeometryUtility.CalculateFrustumPlanes(camera);
                Vector3 position = camera.transform.position, forward = camera.transform.forward;
                var drawn = new List<Drawn>();
                int pblock = 0, alpha0 = 0, instances = 0, blend = 0, fx2d = 0;
                var shaders = new Dictionary<string, int>();
                foreach (Renderer r in renderers)
                {
                    if (!r.enabled || !r.gameObject.activeInHierarchy || ((camera.cullingMask >> r.gameObject.layer) & 1) == 0) continue;
                    if (!GeometryUtility.TestPlanesAABB(planes, r.bounds)) continue;
                    Material m = r.sharedMaterial;
                    Texture tex = null;
                    var sr = r as SpriteRenderer;
                    if (sr != null)
                    {
                        if (sr.sprite != null) tex = sr.sprite.texture;
                        if (sr.color.a <= 0.004f) alpha0++;
                    }
                    else if (m != null && m.HasProperty("_MainTex")) tex = m.mainTexture;
                    if (r.HasPropertyBlock()) pblock++;
                    if (m != null && m.name.EndsWith("(Instance)")) instances++;
                    r.GetComponents(behaviours);
                    foreach (MonoBehaviour b in behaviours)
                    {
                        if (b == null) continue;
                        string n = b.GetType().Name;
                        if (n == "BlendModeEffect") blend++;
                        else if (n.StartsWith("_2dxFX")) fx2d++;
                    }
                    string shader = m == null || m.shader == null ? "none" : m.shader.name.Replace(' ', '_');
                    int sc;
                    shaders.TryGetValue(shader, out sc);
                    shaders[shader] = sc + 1;
                    drawn.Add(new Drawn
                    {
                        renderer = r, sortLayer = SortingLayer.GetLayerValueFromID(r.sortingLayerID), order = r.sortingOrder,
                        distance = Vector3.Dot(r.bounds.center - position, forward),
                        material = m == null ? 0 : m.GetInstanceID(), texture = tex == null ? 0 : tex.GetInstanceID(),
                        textureName = tex == null ? "none" : tex.name.Replace(' ', '_'), materialName = m == null ? "none" : m.name.Replace(' ', '_'),
                    });
                }
                // Unity's order for the transparent queue: sorting layer, order, then back to front
                drawn.Sort((a, b) => a.sortLayer != b.sortLayer ? a.sortLayer.CompareTo(b.sortLayer) : a.order != b.order ? a.order.CompareTo(b.order) : b.distance.CompareTo(a.distance));
                int breaks = 0, revisits = 0;
                var seen = new HashSet<long>();
                var pairs = new Dictionary<string, int>();
                for (int i = 0; i < drawn.Count; i++)
                {
                    Drawn d = drawn[i];
                    long key = ((long)d.material << 32) ^ (uint)d.texture;
                    if (i > 0)
                    {
                        Drawn p = drawn[i - 1];
                        if (p.sortLayer != d.sortLayer) seen.Clear();
                        if (p.material != d.material || p.texture != d.texture)
                        {
                            breaks++;
                            if (seen.Contains(key)) revisits++;
                            string pair = (p.texture != d.texture ? p.textureName + ">" + d.textureName : p.materialName + ">" + d.materialName);
                            int pc;
                            pairs.TryGetValue(pair, out pc);
                            pairs[pair] = pc + 1;
                        }
                    }
                    seen.Add(key);
                }
                var materials = new HashSet<int>();
                var textures = new HashSet<int>();
                var names = new Dictionary<string, int>();
                foreach (Drawn d in drawn)
                {
                    materials.Add(d.material);
                    textures.Add(d.texture);
                    string n = d.renderer.name.TrimEnd('0', '1', '2', '3', '4', '5', '6', '7', '8', '9', ' ', '(', ')', '_').Replace(' ', '_');
                    int c;
                    names.TryGetValue(n, out c);
                    names[n] = c + 1;
                }
                Debug.Log("RUB_RENDER_CAM " + camera.name.Replace(' ', '_') + " depth=" + camera.depth.ToString("F0", Inv) + " mask=0x" + camera.cullingMask.ToString("x") +
                          " target=" + (camera.targetTexture == null ? "screen" : camera.targetTexture.name.Replace(' ', '_')) +
                          " drawn=" + drawn.Count + " breaks=" + breaks + " revisits=" + revisits + " materials=" + materials.Count + " textures=" + textures.Count +
                          " propertyBlocks=" + pblock + " instances=" + instances + " alpha0=" + alpha0 + " blendModes=" + blend + " fx2d=" + fx2d);
                if (drawn.Count > 0)
                    Debug.Log("RUB_RENDER_TOP " + camera.name.Replace(' ', '_') + " names: " + Top(names, 14) + " | shaders: " + Top(shaders, 8) + " | changes: " + Top(pairs, 8));
            }
        }

        static string Top(Dictionary<string, int> counts, int n)
        {
            var list = new List<KeyValuePair<string, int>>(counts);
            list.Sort((a, b) => b.Value.CompareTo(a.Value));
            var text = new StringBuilder();
            for (int i = 0; i < list.Count && i < n; i++) text.Append(i == 0 ? "" : " ").Append(list[i].Key).Append('=').Append(list[i].Value);
            return text.ToString();
        }

        static readonly List<Renderer> childRenderers = new List<Renderer>();

        void ReportAnimators()
        {
            int on = 0, offscreen = 0, always = 0, timeline = 0;
            var names = new Dictionary<string, int>();
            var hidden = new Dictionary<string, int>();
            foreach (Animator a in FindObjectsOfType<Animator>())
            {
                if (!a.isActiveAndEnabled) continue;
                on++;
                if (a.cullingMode == AnimatorCullingMode.AlwaysAnimate) always++;
                if (a.hasBoundPlayables) timeline++;
                string name = (a.runtimeAnimatorController != null ? a.runtimeAnimatorController.name : a.name).Replace(' ', '_');
                int c;
                names.TryGetValue(name, out c);
                names[name] = c + 1;
                a.GetComponentsInChildren(false, childRenderers);
                bool visible = false;
                foreach (Renderer r in childRenderers)
                    if (r.isVisible) { visible = true; break; }
                if (!visible)
                {
                    offscreen++;
                    hidden.TryGetValue(name, out c);
                    hidden[name] = c + 1;
                }
            }
            Debug.Log("RUB_ANIMATORS on=" + on + " alwaysAnimate=" + always + " timelineBound=" + timeline + " noVisibleRenderer=" + offscreen +
                      " | " + Top(names, 12) + " | not visible: " + Top(hidden, 8));
        }

        void ReportLayout()
        {
            int frames = Mathf.Max(1, layoutFrames);
            int total = 0;
            var top = new List<KeyValuePair<int, int>>(layoutCounts);
            foreach (KeyValuePair<int, int> p in top) total += p.Value;
            top.Sort((a, b) => b.Value.CompareTo(a.Value));
            var line = new StringBuilder("RUB_LAYOUT reapplied RectTransforms ").Append((total / (float)frames).ToString("F1", Inv)).Append("/frame");
            for (int i = 0; i < top.Count && i < 10; i++)
            {
                RectTransform rt;
                if (!layoutObjects.TryGetValue(top[i].Key, out rt) || rt == null) continue;
                line.Append(' ').Append(Render.Path(rt)).Append('=').Append((top[i].Value / (float)frames).ToString("F1", Inv));
                // what drives it: the layout components on it and its parent
                Transform parent = rt.parent;
                line.Append('[');
                AppendDrivers(line, rt);
                line.Append('/');
                if (parent != null) AppendDrivers(line, parent);
                line.Append(']');
            }
            Debug.Log(line.ToString());
            layoutCounts.Clear();
            layoutObjects.Clear();
            layoutFrames = 0;
        }

        static readonly List<Behaviour> drivers = new List<Behaviour>();

        static void AppendDrivers(StringBuilder line, Transform t)
        {
            t.GetComponents(drivers);
            bool any = false;
            foreach (Behaviour b in drivers)
            {
                if (b == null) continue;
                string n = b.GetType().Name;
                if (n.Contains("Layout") || n.Contains("Fitter") || n == "Animator" || n.Contains("Scroll") || n.Contains("Text") || n.Contains("Canvas"))
                {
                    line.Append(any ? "," : "").Append(n);
                    any = true;
                }
            }
        }
    }

    // -rub-layout-filter: UGUI's LayoutRebuilder.ReapplyDrivenProperties, with its answer remembered per RectTransform.
    static class LayoutFilter
    {
        struct Known
        {
            internal bool layout;
            internal float until;
        }

        static readonly Dictionary<int, Known> known = new Dictionary<int, Known>();
        static readonly List<Component> found = new List<Component>();

        internal static bool Install()
        {
            System.Type rebuilder = typeof(UnityEngine.UI.LayoutRebuilder);
            System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(rebuilder.TypeHandle);  // it subscribes there
            MethodInfo original = rebuilder.GetMethod("ReapplyDrivenProperties", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
            if (original == null)
            {
                Debug.Log("RUB_RENDER layout filter: LayoutRebuilder.ReapplyDrivenProperties not found, left as is");
                return false;
            }
            var handler = (RectTransform.ReapplyDrivenProperties)System.Delegate.CreateDelegate(typeof(RectTransform.ReapplyDrivenProperties), original);
            RectTransform.reapplyDrivenProperties -= handler;
            RectTransform.reapplyDrivenProperties += Reapply;
            return true;
        }

        static void Reapply(RectTransform driven)
        {
            if (driven == null) return;
            int id = driven.GetInstanceID();
            float now = Time.unscaledTime;
            Known k;
            if (!known.TryGetValue(id, out k) || now >= k.until)
            {
                // what LayoutRebuilder.MarkLayoutForRebuild looks for, enabled or not (it checks that itself)
                k.layout = Has<UnityEngine.UI.ILayoutController>(driven) || (driven.parent != null && Has<UnityEngine.UI.ILayoutGroup>(driven.parent));
                k.until = now + 5f;
                known[id] = k;
            }
            if (k.layout) UnityEngine.UI.LayoutRebuilder.MarkLayoutForRebuild(driven);
        }

        static bool Has<T>(Transform t)
        {
            found.Clear();
            t.GetComponents(typeof(T), found);
            return found.Count > 0;
        }
    }

    // -rub-dark-fold: on the main camera, the dark camera's AmplifyColorEffect as this camera's last image effect.
    public sealed class DarkFold : MonoBehaviour
    {
        Behaviour effect;
        static MethodInfo onRenderImage;
        readonly object[] args = new object[2];

        internal void Set(Behaviour amplify)
        {
            effect = amplify;
            if (onRenderImage == null)
                for (System.Type t = amplify.GetType(); t != null && onRenderImage == null; t = t.BaseType)
                    onRenderImage = t.GetMethod("OnRenderImage", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly);
        }

        internal static bool broken;

        void OnRenderImage(RenderTexture source, RenderTexture destination)
        {
            if (!broken && effect != null && effect.isActiveAndEnabled && onRenderImage != null)
            {
                args[0] = source;
                args[1] = destination;
                try
                {
                    onRenderImage.Invoke(effect, args);
                    return;
                }
                catch (System.Exception e)
                {
                    broken = true;
                    Debug.Log("RUB_RENDER dark camera fold failed, dark camera back on: " + (e.InnerException ?? e));
                    var camera = effect.GetComponent<Camera>();
                    if (camera != null) camera.enabled = true;
                }
            }
            Graphics.Blit(source, destination);
        }
    }
    // perf5: the GPU side of the fights' frame (docs/performance.md, "Round 5: the GPU side").
    //   -rub-ab hide=none/<regex>   (MultiRun's run-time switch) renderers whose key matches, as Perf3's -rub-hide's
    //                            'Name@SortingLayer/Shader' (digits dropped, spaces as _), are turned off for set B and back on
    //                            for set A, in the same fight: what a layer costs, without a second boot. '/' separates A
    //                            from B in -rub-ab, so write '.' for the key's '/' (Shader_Graphs.WaterReflection). Only the
    //                            renderers there at the switch are turned off (a scan each switch, in both sets alike).
    //                            Several keys joined by ',': one run of -rub-scenes A,B,C can price a layer in each scene.
    public static class Perf5
    {
        static System.Text.RegularExpressions.Regex hide;
        static string hideText = "none";
        static readonly List<Renderer> hidden = new List<Renderer>();
        static int lastScanned;

        internal static bool SetHide(string value)
        {
            System.Text.RegularExpressions.Regex next = null;
            if (value != "none" && value != "game")
            {
                // several keys joined by ',' (the runner allows no '|'): any of them
                try { next = new System.Text.RegularExpressions.Regex("(" + value.Replace(",", ")|(") + ")"); }
                catch (System.ArgumentException) { return false; }
            }
            foreach (Renderer r in hidden) if (r != null) r.enabled = true;
            hidden.Clear();
            hide = next;
            hideText = value;
            // the same scan in both sets, so the switch itself costs both the same
            var counts = new Dictionary<string, int>();
            int scanned = 0;
            foreach (Renderer r in Object.FindObjectsOfType<Renderer>())
            {
                scanned++;
                if (hide == null || !r.enabled) continue;
                string k = Perf3.Key(r);
                if (!hide.IsMatch(k)) continue;
                r.enabled = false;
                hidden.Add(r);
                int n;
                counts.TryGetValue(k, out n);
                counts[k] = n + 1;
            }
            lastScanned = scanned;
            var line = new StringBuilder("RUB_PERF5 hide ").Append(value).Append(": ").Append(hidden.Count).Append(" of ").Append(scanned).Append(" renderers off");
            foreach (KeyValuePair<string, int> p in counts) line.Append(' ').Append(p.Key).Append('=').Append(p.Value);
            Debug.Log(line.ToString());
            return true;
        }

        internal static string ReadHide()
        {
            return hideText;
        }

        //   -rub-resolution <w>x<h>|game   the back buffer's size (Screen.SetResolution), e.g. 720x408: the PS Vita's display
        //                            scales a smaller frame buffer to the screen, and every layer the main camera draws costs
        //                            (w*h)/(960*544) of its fill. Also a -rub-ab switch ('resolution=game/720x408').
        static string resolutionText = "game";
        static int gameWidth, gameHeight;

        internal static void Install(string[] args)
        {
            gameWidth = Screen.width;
            gameHeight = Screen.height;
            string r = RubFlags.Value(args, "-rub-resolution");
            if (r != null && r != "game" && !SetResolution(r)) Debug.Log("RUB_PERF5 resolution refused: '" + r + "' (want <w>x<h>, 64-960 x 64-544)");
            string m = RubFlags.Value(args, "-rub-mask-scale");
            if (m != null)
            {
                string names = RubFlags.Word(args, "-rub-mask-scale", 2);
                if (names != null && !names.StartsWith("-rub-")) maskNames = names.Split(',');
                Debug.Log("RUB_PERF5 mask scale " + (SetMaskScale(m) ? m : "refused: '" + m + "'") + " for " + string.Join(",", maskNames));
            }
        }

        internal static bool SetResolution(string value)
        {
            int w = gameWidth, h = gameHeight;
            if (value != "game")
            {
                string[] parts = value.Split('x');
                if (parts.Length != 2 || !int.TryParse(parts[0], out w) || !int.TryParse(parts[1], out h) || w < 64 || h < 64 || w > 1920 || h > 1088) return false;
            }
            Screen.SetResolution(w, h, Screen.fullScreen);
            resolutionText = value;
            Debug.Log("RUB_PERF5 resolution " + value + ": Screen.SetResolution(" + w + ", " + h + ") from " + Screen.width + "x" + Screen.height);
            return true;
        }

        //   -rub-mask-scale <f>|game [names]  the screen masks RenderTextureResizeWithScreen sizes (the game's own resizer,
        //                            which its graphics quality already scales: Medium 0.5, Low 0.25) at most f of the screen:
        //                            the masks named (comma-separated; default LightingMap) or 'all'. Their resizers re-apply
        //                            the size every frame, so it is also a -rub-ab switch ('mask-scale=game/0.25').
        static float maskScale = -1f;
        static string maskScaleText = "game";
        static string[] maskNames = { "LightingMap" };
        static readonly Dictionary<int, bool> maskById = new Dictionary<int, bool>();

        internal static float MaskScale(float scale, RenderTexture rt)
        {
            if (maskScale <= 0f || rt == null || scale <= maskScale) return scale;
            int id = rt.GetInstanceID();
            bool named;
            if (!maskById.TryGetValue(id, out named))
            {
                maskById[id] = named = maskNames.Length == 1 && maskNames[0] == "all" || System.Array.IndexOf(maskNames, rt.name) >= 0;
                if (named) Debug.Log("RUB_PERF5 mask scale " + rt.name + ": at most " + maskScale.ToString("0.###", CultureInfo.InvariantCulture) + " of the screen");
            }
            return named ? maskScale : scale;
        }

        internal static bool SetMaskScale(string value)
        {
            float f;
            if (value == "game") f = -1f;
            else if (!float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out f) || !(f >= 0.0625f && f <= 1f)) return false;
            maskScale = f;
            maskScaleText = value;
            return true;
        }

        internal static string ReadMaskScale()
        {
            return maskScaleText;
        }

        // what the screen is now: "game" while at the game's own size, else <w>x<h>
        internal static string ReadResolution()
        {
            return Screen.width == gameWidth && Screen.height == gameHeight ? "game" : Screen.width + "x" + Screen.height;
        }
    }
}

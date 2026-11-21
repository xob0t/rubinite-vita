using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using UnityEngine;
using UnityEngine.Animations;
using UnityEngine.Audio;
using UnityEngine.EventSystems;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Networking;
using UnityEngine.Playables;
using UnityEngine.Rendering;
using UnityEngine.Tilemaps;
using UnityEngine.UI;
using Object = UnityEngine.Object;

// Unity 2019-6000.3 types and members that the game, its packages (TextMeshPro, Timeline, Cinemachine, UniTask,
// Coffee.UIParticle, PostProcessing, 2D Tilemap Extras) and its other plugins use and Unity 2018.2 lacks, by the
// naming convention in Compat2018.cs: a missing type Namespace.Name is RubCompat.Namespace_Name (a nested
// Outer/Inner is Namespace_Outer__Inner), a missing member Namespace.Type::M a static
// RubCompat.Namespace_Type.M with the instance first (by ref for structs).
// What has no 2018.2 counterpart does nothing and returns a default; the comments say where that loses something.
// Part of RubCompat; see Compat2018.cs.
namespace RubCompat
{
    // ---------------------------------------------------------------- objects and components

    public enum UnityEngine_FindObjectsInactive
    {
        Exclude = 0,
        Include = 1,
    }

    public enum UnityEngine_FindObjectsSortMode
    {
        None = 0,
        InstanceID = 1,
    }

    // Object.FindObjectsByType: FindObjectsOfType, which leaves inactive objects out; with Include, the scene
    // objects among Resources.FindObjectsOfTypeAll. Sorted by instance ID when asked.
    public static class UnityEngine_Object
    {
        public static Object[] FindObjectsByType(Type type, UnityEngine_FindObjectsInactive inactive, UnityEngine_FindObjectsSortMode sort)
        {
            Object[] found = inactive == UnityEngine_FindObjectsInactive.Include
                ? Resources.FindObjectsOfTypeAll(type).Where(InScene).ToArray()
                : Object.FindObjectsOfType(type);
            if (sort == UnityEngine_FindObjectsSortMode.InstanceID)
                Array.Sort(found, (a, b) => a.GetInstanceID().CompareTo(b.GetInstanceID()));
            return found;
        }

        public static Object[] FindObjectsByType(Type type, UnityEngine_FindObjectsSortMode sort)
        {
            return FindObjectsByType(type, UnityEngine_FindObjectsInactive.Exclude, sort);
        }

        public static T[] FindObjectsByType<T>(UnityEngine_FindObjectsInactive inactive, UnityEngine_FindObjectsSortMode sort) where T : Object
        {
            return FindObjectsByType(typeof(T), inactive, sort).Cast<T>().ToArray();
        }

        public static T[] FindObjectsByType<T>(UnityEngine_FindObjectsSortMode sort) where T : Object
        {
            return FindObjectsByType<T>(UnityEngine_FindObjectsInactive.Exclude, sort);
        }

        public static T FindFirstObjectByType<T>() where T : Object { return Object.FindObjectOfType<T>(); }
        public static T FindAnyObjectByType<T>() where T : Object { return Object.FindObjectOfType<T>(); }

        // Unity 6's editor-side dirtying; a player has nothing to mark.
        public static void MarkDirty(Object target) { }

        public static UnityEngine_EntityId GetEntityId(Object target)
        {
            return new UnityEngine_EntityId(target == null ? 0 : target.GetInstanceID());
        }

        static bool InScene(Object found)
        {
            var component = found as Component;
            GameObject owner = component != null ? component.gameObject : found as GameObject;
            return owner != null && owner.scene.IsValid();
        }
    }

    // Unity 6.2's EntityId: an instance ID by another name.
    public struct UnityEngine_EntityId : IEquatable<UnityEngine_EntityId>, IComparable<UnityEngine_EntityId>
    {
        readonly int id;
        public UnityEngine_EntityId(int id) { this.id = id; }
        public static UnityEngine_EntityId get_None() { return default(UnityEngine_EntityId); }
        public bool Equals(UnityEngine_EntityId other) { return id == other.id; }
        public override bool Equals(object other) { return other is UnityEngine_EntityId && Equals((UnityEngine_EntityId)other); }
        public override int GetHashCode() { return id; }
        public int CompareTo(UnityEngine_EntityId other) { return id.CompareTo(other.id); }
        public override string ToString() { return id.ToString(); }
        public static bool operator ==(UnityEngine_EntityId a, UnityEngine_EntityId b) { return a.id == b.id; }
        public static bool operator !=(UnityEngine_EntityId a, UnityEngine_EntityId b) { return a.id != b.id; }
        public static bool operator <(UnityEngine_EntityId a, UnityEngine_EntityId b) { return a.id < b.id; }
        public static bool operator >(UnityEngine_EntityId a, UnityEngine_EntityId b) { return a.id > b.id; }
        public static bool operator <=(UnityEngine_EntityId a, UnityEngine_EntityId b) { return a.id <= b.id; }
        public static bool operator >=(UnityEngine_EntityId a, UnityEngine_EntityId b) { return a.id >= b.id; }
        public static implicit operator int(UnityEngine_EntityId entity) { return entity.id; }
        public static implicit operator UnityEngine_EntityId(int id) { return new UnityEngine_EntityId(id); }
    }

    static class Hierarchy6
    {
        // GetComponentInParent(includeInactive): 2018.2's skips inactive objects.
        internal static T InParent<T>(Transform start, bool includeInactive)
        {
            for (Transform current = start; current != null; current = current.parent)
            {
                if (!includeInactive && !current.gameObject.activeInHierarchy) continue;
                T found = current.GetComponent<T>();
                if (found != null && !found.Equals(null)) return found;
            }
            return default(T);
        }
    }

    public static class UnityEngine_Transform
    {
        public static void GetPositionAndRotation(Transform transform, out Vector3 position, out Quaternion rotation)
        {
            position = transform.position;
            rotation = transform.rotation;
        }

        public static void GetLocalPositionAndRotation(Transform transform, out Vector3 position, out Quaternion rotation)
        {
            position = transform.localPosition;
            rotation = transform.localRotation;
        }

        public static void SetLocalPositionAndRotation(Transform transform, Vector3 position, Quaternion rotation)
        {
            transform.localPosition = position;
            transform.localRotation = rotation;
        }
    }

    // MonoBehaviour.destroyCancellationToken (2022.2): cancelled when the behaviour is destroyed, by a hidden
    // component on its object.
    public static class UnityEngine_MonoBehaviour
    {
        static readonly ConditionalWeakTable<MonoBehaviour, CancellationTokenSource> sources =
            new ConditionalWeakTable<MonoBehaviour, CancellationTokenSource>();

        public static CancellationToken get_destroyCancellationToken(MonoBehaviour behaviour)
        {
            CancellationTokenSource source;
            if (sources.TryGetValue(behaviour, out source)) return source.Token;
            source = new CancellationTokenSource();
            sources.Add(behaviour, source);
            if (behaviour == null)
            {
                source.Cancel();
                return source.Token;
            }
            var watcher = behaviour.gameObject.GetComponent<DestroyWatcher>() ?? behaviour.gameObject.AddComponent<DestroyWatcher>();
            watcher.hideFlags = HideFlags.HideInInspector;
            watcher.Sources.Add(source);
            return source.Token;
        }

        public sealed class DestroyWatcher : MonoBehaviour
        {
            internal readonly List<CancellationTokenSource> Sources = new List<CancellationTokenSource>();

            void OnDestroy()
            {
                foreach (CancellationTokenSource source in Sources)
                {
                    try { source.Cancel(); }
                    catch (Exception exception) { Debug.LogException(exception); }
                }
                Sources.Clear();
            }
        }
    }

    // ---------------------------------------------------------------- physics

    // Unity 6 renamed Rigidbody(2D).velocity and drag.
    public static class UnityEngine_Rigidbody2D
    {
        public static Vector2 get_linearVelocity(Rigidbody2D body) { return body.velocity; }
        public static void set_linearVelocity(Rigidbody2D body, Vector2 value) { body.velocity = value; }
        public static float get_linearVelocityX(Rigidbody2D body) { return body.velocity.x; }
        public static float get_linearVelocityY(Rigidbody2D body) { return body.velocity.y; }
        public static void set_linearVelocityX(Rigidbody2D body, float value) { body.velocity = new Vector2(value, body.velocity.y); }
        public static void set_linearVelocityY(Rigidbody2D body, float value) { body.velocity = new Vector2(body.velocity.x, value); }
        public static float get_linearDamping(Rigidbody2D body) { return body.drag; }
        public static void set_linearDamping(Rigidbody2D body, float value) { body.drag = value; }
        public static float get_angularDamping(Rigidbody2D body) { return body.angularDrag; }
        public static void set_angularDamping(Rigidbody2D body, float value) { body.angularDrag = value; }
    }

    public static class UnityEngine_Rigidbody
    {
        public static Vector3 get_linearVelocity(Rigidbody body) { return body.velocity; }
        public static void set_linearVelocity(Rigidbody body, Vector3 value) { body.velocity = value; }
        public static float get_linearDamping(Rigidbody body) { return body.drag; }
        public static void set_linearDamping(Rigidbody body, float value) { body.drag = value; }
        public static float get_angularDamping(Rigidbody body) { return body.angularDrag; }
        public static void set_angularDamping(Rigidbody body, float value) { body.angularDrag = value; }
    }

    public static class UnityEngine_Collider2D
    {
        static Collider2D[] buffer = new Collider2D[64];

        // Overlap(ContactFilter2D, List<Collider2D>) (2020.1): 2018.2's OverlapCollider fills an array.
        public static int Overlap(Collider2D collider, ContactFilter2D filter, List<Collider2D> results)
        {
            int count;
            while ((count = collider.OverlapCollider(filter, buffer)) == buffer.Length) buffer = new Collider2D[buffer.Length * 2];
            results.Clear();
            for (int i = 0; i < count; i++) results.Add(buffer[i]);
            return count;
        }

        // A collider's outline as a mesh (2019.3), for PugTool's gizmos only.
        public static Mesh CreateMesh(Collider2D collider, bool useBodyPosition, bool useBodyRotation) { return null; }
    }

    // ---------------------------------------------------------------- rendering

    public static class UnityEngine_Renderer
    {
        // forceRenderingOff (2019.3) stops drawing without disabling the component; here it disables it, so a game
        // that sets both sees the last one win.
        public static bool get_forceRenderingOff(Renderer renderer) { return !renderer.enabled; }
        public static void set_forceRenderingOff(Renderer renderer, bool value) { renderer.enabled = !value; }
        public static Bounds get_localBounds(Renderer renderer) { return renderer.bounds; }
        public static void set_bounds(Renderer renderer, Bounds value) { }
        public static void set_localBounds(Renderer renderer, Bounds value) { }
    }

    public static class UnityEngine_MaterialPropertyBlock
    {
        // Has* (2021.1). 2018.2 can't tell a property set to zero from one not set: any value in a block counts.
        public static bool HasFloat(MaterialPropertyBlock block, int name) { return !block.isEmpty; }
        public static bool HasColor(MaterialPropertyBlock block, int name) { return !block.isEmpty; }
        public static bool HasVector(MaterialPropertyBlock block, int name) { return !block.isEmpty; }
        public static bool HasTexture(MaterialPropertyBlock block, int name) { return !block.isEmpty; }
        public static bool HasProperty(MaterialPropertyBlock block, int name) { return !block.isEmpty; }
        public static bool HasFloat(MaterialPropertyBlock block, string name) { return !block.isEmpty; }
        public static bool HasColor(MaterialPropertyBlock block, string name) { return !block.isEmpty; }
    }

    public static class UnityEngine_Texture2D
    {
        public static bool Reinitialize(Texture2D texture, int width, int height) { return texture.Resize(width, height); }

        public static bool Reinitialize(Texture2D texture, int width, int height, TextureFormat format, bool hasMipMap)
        {
            return texture.Resize(width, height, format, hasMipMap);
        }

        // GetPixelData(mipLevel) (2020.1): 2018.2 reads the whole texture's data, which starts with mip 0.
        public static Unity.Collections.NativeArray<T> GetPixelData<T>(Texture2D texture, int mipLevel) where T : struct
        {
            return texture.GetRawTextureData<T>();
        }

        public static void SetPixelData<T>(Texture2D texture, T[] data, int mipLevel, int sourceDataStartIndex) where T : struct
        {
            Unity.Collections.NativeArray<T> raw = texture.GetRawTextureData<T>();
            int count = Math.Min(raw.Length, data.Length - sourceDataStartIndex);
            for (int i = 0; i < count; i++) raw[i] = data[sourceDataStartIndex + i];
        }
    }

    public static class UnityEngine_Matrix4x4
    {
        public static bool Inverse3DAffine(Matrix4x4 input, ref Matrix4x4 result)
        {
            result = input.inverse;
            return true;
        }
    }

    public static class UnityEngine_Camera
    {
        public static float FieldOfViewToFocalLength(float fieldOfView, float sensorSize)
        {
            return sensorSize * 0.5f / Mathf.Tan(fieldOfView * 0.5f * Mathf.Deg2Rad);
        }

        public static float FocalLengthToFieldOfView(float focalLength, float sensorSize)
        {
            return focalLength <= 0f ? 0f : 2f * Mathf.Atan(sensorSize * 0.5f / focalLength) * Mathf.Rad2Deg;
        }

        // Physical camera properties (2019.1 and later); 2D cameras never use them.
        public static float get_focusDistance(Camera camera) { return 10f; }
        public static void set_focusDistance(Camera camera, float value) { }
        public static UnityEngine_Camera__GateFitMode get_gateFit(Camera camera) { return UnityEngine_Camera__GateFitMode.Horizontal; }
        public static void set_gateFit(Camera camera, UnityEngine_Camera__GateFitMode value) { }
    }

    public enum UnityEngine_Camera__GateFitMode
    {
        None = 0,
        Vertical = 1,
        Horizontal = 2,
        Fill = 3,
        Overscan = 4,
    }

    public static class UnityEngine_SystemInfo
    {
        public static bool IsFormatSupported(GraphicsFormat format, UnityEngine_Experimental_Rendering_GraphicsFormatUsage usage)
        {
            return SystemInfo.IsFormatSupported(format, (FormatUsage)(int)usage);
        }

        public static bool get_usesLoadStoreActions() { return false; }
    }

    // GraphicsFormatUsage (2023.1) replaced FormatUsage; the values are FormatUsage's bits.
    [Flags]
    public enum UnityEngine_Experimental_Rendering_GraphicsFormatUsage
    {
        None = 0,
        Sample = 1,
        Linear = 2,
        Sparse = 4,
        Render = 16,
        Blend = 32,
        GetPixels = 64,
        SetPixels = 128,
        SetPixels32 = 256,
        ReadPixels = 512,
        LoadStore = 1024,
        MSAA2x = 2048,
        MSAA4x = 4096,
        MSAA8x = 8192,
        StencilSampling = 65536,
    }

    public static class UnityEngine_Experimental_Rendering_GraphicsFormatUtility
    {
        public static GraphicsFormat GetGraphicsFormat(RenderTextureFormat format, RenderTextureReadWrite readWrite)
        {
            bool srgb = readWrite == RenderTextureReadWrite.sRGB ||
                        (readWrite == RenderTextureReadWrite.Default && QualitySettings.activeColorSpace == ColorSpace.Linear);
            return GraphicsFormatUtility.GetGraphicsFormat(format, srgb);
        }
    }

    public static class UnityEngine_Rendering_GraphicsSettings
    {
        public static UnityEngine.Experimental.Rendering.RenderPipelineAsset get_currentRenderPipeline()
        {
            return GraphicsSettings.renderPipelineAsset;
        }

        public static UnityEngine.Experimental.Rendering.RenderPipelineAsset get_defaultRenderPipeline()
        {
            return GraphicsSettings.renderPipelineAsset;
        }
    }

    public static class UnityEngine_RenderTextureDescriptor
    {
        public static void set_mipCount(ref RenderTextureDescriptor descriptor, int value) { descriptor.useMipMap = value != 1; }
        public static int get_mipCount(ref RenderTextureDescriptor descriptor) { return descriptor.useMipMap ? -1 : 1; }
    }

    public enum UnityEngine_Rendering_SinglePassStereoMode
    {
        None = 0,
        SideBySide = 1,
        Instancing = 2,
        Multiview = 3,
    }

    public static class UnityEngine_Rendering_CommandBuffer
    {
        public static void SetSinglePassStereo(CommandBuffer buffer, UnityEngine_Rendering_SinglePassStereoMode mode) { }
    }

    public static class UnityEngine_XR_XRSettings
    {
        public static UnityEngine_XR_XRSettings__StereoRenderingMode get_stereoRenderingMode()
        {
            return UnityEngine_XR_XRSettings__StereoRenderingMode.MultiPass;
        }
    }

    public enum UnityEngine_XR_XRSettings__StereoRenderingMode
    {
        MultiPass = 0,
        SinglePass = 1,
        SinglePassInstanced = 2,
        SinglePassMultiview = 3,
    }

    public static class UnityEngine_Canvas
    {
        // The project's colour space is gamma, as the PS Vita's, so vertex colours are gamma either way.
        public static bool get_vertexColorAlwaysGammaSpace(Canvas canvas) { return true; }
        public static void set_vertexColorAlwaysGammaSpace(Canvas canvas, bool value) { }
    }

    public static class UnityEngine_Font
    {
        public static string[] GetPathsToOSFonts() { return new string[0]; }
    }

    // Unity 6's ParticleSystemRenderer.BakeMesh options; 2018.2 bakes with or without the transform.
    [Flags]
    public enum UnityEngine_ParticleSystemBakeMeshOptions
    {
        BakeRotationAndScale = 1,
        BakePosition = 2,
        Default = 1,
    }

    public static class UnityEngine_ParticleSystemRenderer
    {
        public static void BakeMesh(ParticleSystemRenderer renderer, Mesh mesh, Camera camera, UnityEngine_ParticleSystemBakeMeshOptions options)
        {
            renderer.BakeMesh(mesh, camera, (options & UnityEngine_ParticleSystemBakeMeshOptions.BakePosition) != 0);
        }

        public static void BakeTrailsMesh(ParticleSystemRenderer renderer, Mesh mesh, Camera camera, UnityEngine_ParticleSystemBakeMeshOptions options)
        {
            renderer.BakeTrailsMesh(mesh, camera, (options & UnityEngine_ParticleSystemBakeMeshOptions.BakePosition) != 0);
        }
    }

    public static class UnityEngine_ParticleSystem
    {
        static ParticleSystem.Particle[] scratch = new ParticleSystem.Particle[0];

        // GetParticles(particles, size) (2019.2): 2018.2 fills the whole array.
        public static int GetParticles(ParticleSystem system, ParticleSystem.Particle[] particles, int size)
        {
            if (size >= particles.Length) return system.GetParticles(particles);
            if (scratch.Length != size) scratch = new ParticleSystem.Particle[size];
            int count = system.GetParticles(scratch);
            Array.Copy(scratch, particles, count);
            return count;
        }

        public static int GetParticles(ParticleSystem system, ParticleSystem.Particle[] particles, int size, int offset)
        {
            if (offset == 0) return GetParticles(system, particles, size);
            var all = new ParticleSystem.Particle[system.particleCount];
            int count = system.GetParticles(all);
            int taken = Math.Max(0, Math.Min(size, count - offset));
            Array.Copy(all, offset, particles, 0, taken);
            return taken;
        }
    }

    // A particle job's data (2019.3), in the signatures of Coffee.UIParticle's jobs; 2018.2 runs no particle jobs.
    public struct UnityEngine_ParticleSystemJobs_ParticleSystemJobData
    {
        public int count { get { return 0; } }
    }

    // ---------------------------------------------------------------- animation

    public static class UnityEngine_Animator
    {
        // keepAnimatorStateOnDisable (2018.3, called keepAnimatorControllerStateOnDisable there) and
        // writeDefaultValuesOnDisable (2022.1): 2018.2's animators reset when disabled.
        public static bool get_keepAnimatorStateOnDisable(Animator animator) { return false; }
        public static void set_keepAnimatorStateOnDisable(Animator animator, bool value) { }
        public static bool get_keepAnimatorControllerStateOnDisable(Animator animator) { return false; }
        public static void set_keepAnimatorControllerStateOnDisable(Animator animator, bool value) { }
        public static bool get_writeDefaultValuesOnDisable(Animator animator) { return false; }
        public static void set_writeDefaultValuesOnDisable(Animator animator, bool value) { }
        public static void WriteDefaultValues(Animator animator) { }
    }

    public static class UnityEngine_AnimationClip
    {
        // Timeline asks this to pick its root offset mode (rubinite-bugs: compat/Bugs.cs TimelineRoot): true for the
        // clips with a root position curve, so the tracks' transform offsets get applied as in Unity 6.
        public static bool get_hasGenericRootTransform(AnimationClip clip) { return RubCompat.TimelineRoot.HasRoot(clip); }
        public static bool get_hasMotionCurves(AnimationClip clip) { return false; }
        public static bool get_hasRootCurves(AnimationClip clip) { return false; }
    }

    public static class UnityEngine_Avatar
    {
        public static HumanDescription get_humanDescription(Avatar avatar) { return default(HumanDescription); }
    }

    public static class UnityEngine_Animations_AnimationClipPlayable
    {
        // 2018.2 plays the clip's own loop setting; TimelineRoot (compat/Bugs.cs) keeps Timeline's choice for the root.
        public static void SetLoopTime(ref AnimationClipPlayable playable, bool value) { RubCompat.TimelineRoot.SetLoop(playable.GetHandle(), null, value); }
        public static void SetOverrideLoopTime(ref AnimationClipPlayable playable, bool value) { RubCompat.TimelineRoot.SetLoop(playable.GetHandle(), value, null); }
        public static bool GetOverrideLoopTime(ref AnimationClipPlayable playable) { return false; }
        public static bool GetLoopTime(ref AnimationClipPlayable playable) { return false; }
    }

    public static class UnityEngine_Animations_AnimationMixerPlayable
    {
        public static AnimationMixerPlayable Create(PlayableGraph graph, int inputCount)
        {
            return AnimationMixerPlayable.Create(graph, inputCount, false);
        }
    }

    public static class UnityEngine_Animations_AnimationLayerMixerPlayable
    {
        public static AnimationLayerMixerPlayable Create(PlayableGraph graph, int inputCount, bool singleLayerOptimization)
        {
            return AnimationLayerMixerPlayable.Create(graph, inputCount);
        }
    }

    // Timeline's internal animation playables (2018.3-2019): an offset of the root, motion as deltas, the
    // root's scale removed. Here each is a pass-through (the offset one 2018.2's own with no offset), an IPlayable (Timeline passes them
    // to PlayableGraph.Connect<U, V>: without the interface IL2CPP throws MethodAccessException on GetHandle). The offsets aren't lost:
    // each offset mixer is registered with compat/Bugs.cs TimelineRoot (rubinite-bugs), which writes the bound
    // Animators' root positions after the animators run, offsets applied (2018.2 has no root motion without an
    // Avatar, so its own offset playable would do nothing for the game's Animators).
    public struct UnityEngine_Animations_AnimationOffsetPlayable : IPlayable
    {
        readonly Playable node;
        UnityEngine_Animations_AnimationOffsetPlayable(Playable node) { this.node = node; }
        public static UnityEngine_Animations_AnimationOffsetPlayable Null { get { return default(UnityEngine_Animations_AnimationOffsetPlayable); } }

        // 2018.2's own (internal) AnimationOffsetPlayable with no offset, not a mixer: Timeline's
        // AnimationOutputWeightProcessor sets the parent's input weight of every AnimationMixerPlayable it finds to that
        // mixer's weight sum each frame, so a pass-through mixer under each clip held every clip of a track at weight 1
        // (all of a cutscene track's clips blended at once). A pass-through mixer only if the native one can't be made.
        public static UnityEngine_Animations_AnimationOffsetPlayable Create(PlayableGraph graph, Vector3 position, Quaternion rotation, int inputCount)
        {
            Playable node = NativeOffset.Create(graph, inputCount);
            if (!node.IsValid()) node = PassThrough.Create(graph, inputCount);
            RubCompat.TimelineRoot.Register(graph, node.GetHandle(), position, rotation);
            return new UnityEngine_Animations_AnimationOffsetPlayable(node);
        }

        public PlayableHandle GetHandle() { return node.GetHandle(); }
        public Vector3 GetPosition() { return RubCompat.TimelineRoot.GetPosition(node.GetHandle()); }
        public void SetPosition(Vector3 value) { RubCompat.TimelineRoot.SetPosition(node.GetHandle(), value); }
        public Quaternion GetRotation() { return RubCompat.TimelineRoot.GetRotation(node.GetHandle()); }
        public void SetRotation(Quaternion value) { RubCompat.TimelineRoot.SetRotation(node.GetHandle(), value); }
        public bool Equals(UnityEngine_Animations_AnimationOffsetPlayable other) { return GetHandle() == other.GetHandle(); }
        public static implicit operator Playable(UnityEngine_Animations_AnimationOffsetPlayable playable) { return playable.node; }

        public static explicit operator UnityEngine_Animations_AnimationOffsetPlayable(Playable playable)
        {
            return new UnityEngine_Animations_AnimationOffsetPlayable(playable);
        }
    }

    // UnityEngine.Animations.AnimationOffsetPlayable.Create(graph, zero, identity, inputCount) by reflection (the type is
    // internal to UnityEngine.AnimationModule), as a Playable.
    static class NativeOffset
    {
        static bool looked;
        static MethodInfo create, toPlayable;

        internal static Playable Create(PlayableGraph graph, int inputCount)
        {
            try
            {
                if (!looked)
                {
                    looked = true;
                    Type type = typeof(AnimationMixerPlayable).Assembly.GetType("UnityEngine.Animations.AnimationOffsetPlayable", false);
                    if (type != null)
                    {
                        create = type.GetMethod("Create", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, null,
                                                new[] { typeof(PlayableGraph), typeof(Vector3), typeof(Quaternion), typeof(int) }, null);
                        foreach (MethodInfo m in type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
                            if (m.Name == "op_Implicit" && m.ReturnType == typeof(Playable)) toPlayable = m;
                    }
                    Debug.Log("RUB_TLROOT native AnimationOffsetPlayable " + (create != null && toPlayable != null ? "found" : "NOT found: pass-through mixers"));
                }
                if (create == null || toPlayable == null) return Playable.Null;
                object offset = create.Invoke(null, new object[] { graph, Vector3.zero, Quaternion.identity, inputCount });
                return (Playable)toPlayable.Invoke(null, new[] { offset });
            }
            catch (Exception e)
            {
                Debug.Log("RUB_TLROOT native AnimationOffsetPlayable failed: " + e.Message);
                create = null;
                return Playable.Null;
            }
        }
    }

    public struct UnityEngine_Animations_AnimationMotionXToDeltaPlayable : IPlayable
    {
        readonly AnimationMixerPlayable mixer;
        UnityEngine_Animations_AnimationMotionXToDeltaPlayable(AnimationMixerPlayable mixer) { this.mixer = mixer; }
        public static UnityEngine_Animations_AnimationMotionXToDeltaPlayable Null { get { return default(UnityEngine_Animations_AnimationMotionXToDeltaPlayable); } }

        public static UnityEngine_Animations_AnimationMotionXToDeltaPlayable Create(PlayableGraph graph)
        {
            return new UnityEngine_Animations_AnimationMotionXToDeltaPlayable(PassThrough.Create(graph, 1));
        }

        public PlayableHandle GetHandle() { return mixer.GetHandle(); }
        public bool IsAbsoluteMotion() { return true; }
        public void SetAbsoluteMotion(bool value) { }
        public static implicit operator Playable(UnityEngine_Animations_AnimationMotionXToDeltaPlayable playable) { return playable.mixer; }
    }

    public struct UnityEngine_Animations_AnimationRemoveScalePlayable : IPlayable
    {
        readonly AnimationMixerPlayable mixer;
        UnityEngine_Animations_AnimationRemoveScalePlayable(AnimationMixerPlayable mixer) { this.mixer = mixer; }
        public static UnityEngine_Animations_AnimationRemoveScalePlayable Null { get { return default(UnityEngine_Animations_AnimationRemoveScalePlayable); } }

        public static UnityEngine_Animations_AnimationRemoveScalePlayable Create(PlayableGraph graph, int inputCount)
        {
            return new UnityEngine_Animations_AnimationRemoveScalePlayable(PassThrough.Create(graph, inputCount));
        }

        public PlayableHandle GetHandle() { return mixer.GetHandle(); }
        public static implicit operator Playable(UnityEngine_Animations_AnimationRemoveScalePlayable playable) { return playable.mixer; }
    }

    static class PassThrough
    {
        internal static AnimationMixerPlayable Create(PlayableGraph graph, int inputCount)
        {
            AnimationMixerPlayable mixer = AnimationMixerPlayable.Create(graph, inputCount, false);
            for (int i = 0; i < inputCount; i++) mixer.SetInputWeight(i, 1f);
            return mixer;
        }
    }

    public interface UnityEngine_Animations_IAnimationWindowPreview
    {
        void StartPreview();
        void StopPreview();
        void UpdatePreviewGraph(PlayableGraph graph);
        Playable BuildPreviewGraph(PlayableGraph graph, Playable inputPlayable);
    }

    // ---------------------------------------------------------------- playables and Timeline

    // PlayableDirector and PlayableGraph frame rates (2021.2): Timeline asks for them; 2018.2's graphs run on time.
    public struct UnityEngine_Playables_FrameRate : IEquatable<UnityEngine_Playables_FrameRate>
    {
        readonly double fps;
        UnityEngine_Playables_FrameRate(double fps) { this.fps = fps; }

        public static readonly UnityEngine_Playables_FrameRate k_23_976Fps = new UnityEngine_Playables_FrameRate(24000.0 / 1001.0);
        public static readonly UnityEngine_Playables_FrameRate k_24Fps = new UnityEngine_Playables_FrameRate(24);
        public static readonly UnityEngine_Playables_FrameRate k_25Fps = new UnityEngine_Playables_FrameRate(25);
        public static readonly UnityEngine_Playables_FrameRate k_29_97Fps = new UnityEngine_Playables_FrameRate(30000.0 / 1001.0);
        public static readonly UnityEngine_Playables_FrameRate k_30Fps = new UnityEngine_Playables_FrameRate(30);
        public static readonly UnityEngine_Playables_FrameRate k_50Fps = new UnityEngine_Playables_FrameRate(50);
        public static readonly UnityEngine_Playables_FrameRate k_59_94Fps = new UnityEngine_Playables_FrameRate(60000.0 / 1001.0);
        public static readonly UnityEngine_Playables_FrameRate k_60Fps = new UnityEngine_Playables_FrameRate(60);

        public double rate { get { return fps; } }
        public bool dropFrame { get { return false; } }
        public bool IsValid() { return fps > 0; }
        public static UnityEngine_Playables_FrameRate DoubleToFrameRate(double rate) { return new UnityEngine_Playables_FrameRate(rate); }
        public bool Equals(UnityEngine_Playables_FrameRate other) { return fps == other.fps; }
        public override bool Equals(object other) { return other is UnityEngine_Playables_FrameRate && Equals((UnityEngine_Playables_FrameRate)other); }
        public override int GetHashCode() { return fps.GetHashCode(); }
        public static bool operator ==(UnityEngine_Playables_FrameRate a, UnityEngine_Playables_FrameRate b) { return a.fps == b.fps; }
        public static bool operator !=(UnityEngine_Playables_FrameRate a, UnityEngine_Playables_FrameRate b) { return a.fps != b.fps; }
    }

    public static class UnityEngine_Playables_PlayableGraph
    {
        public static bool IsMatchFrameRateEnabled(ref PlayableGraph graph) { return false; }
        public static UnityEngine_Playables_FrameRate GetFrameRate(ref PlayableGraph graph) { return default(UnityEngine_Playables_FrameRate); }
        public static void EnableMatchFrameRate(ref PlayableGraph graph, UnityEngine_Playables_FrameRate rate) { }
        public static void DisableMatchFrameRate(ref PlayableGraph graph) { }
        public static void SynchronizeEvaluation(ref PlayableGraph graph, PlayableGraph other) { }
    }

    public static class UnityEngine_Playables_PlayableDirector
    {
        public static void Play(PlayableDirector director, UnityEngine_Playables_FrameRate rate) { director.Play(); }
    }

    public static class UnityEngine_Playables_FrameData
    {
        public static PlayState get_effectivePlayState(ref FrameData data)
        {
            return data.effectiveWeight > 0f || data.evaluationType == FrameData.EvaluationType.Playback ? PlayState.Playing : PlayState.Paused;
        }

        public static PlayableOutput get_output(ref FrameData data) { return PlayableOutput.Null; }
    }

    public static class UnityEngine_Playables_PlayableExtensions
    {
        public static void SetTimeWrapMode<U>(U playable, DirectorWrapMode value) where U : struct, IPlayable { }
        public static DirectorWrapMode GetTimeWrapMode<U>(U playable) where U : struct, IPlayable { return DirectorWrapMode.None; }
    }

    // Timeline's notifications (2019.1): markers that reach receivers on the output's object, Signals among them.
    // 2018.2's graphs have none, so the outputs' receivers are kept here and a pushed notification goes straight
    // to them, in the frame Timeline pushes it.
    public interface UnityEngine_Playables_INotification
    {
        PropertyName id { get; }
    }

    public interface UnityEngine_Playables_INotificationReceiver
    {
        void OnNotify(Playable origin, UnityEngine_Playables_INotification notification, object context);
    }

    public static class UnityEngine_Playables_PlayableOutputExtensions
    {
        static readonly Dictionary<PlayableOutputHandle, List<UnityEngine_Playables_INotificationReceiver>> receivers =
            new Dictionary<PlayableOutputHandle, List<UnityEngine_Playables_INotificationReceiver>>();

        public static void AddNotificationReceiver<U>(U output, UnityEngine_Playables_INotificationReceiver receiver) where U : struct, IPlayableOutput
        {
            List<UnityEngine_Playables_INotificationReceiver> list;
            if (!receivers.TryGetValue(output.GetHandle(), out list)) receivers[output.GetHandle()] = list = new List<UnityEngine_Playables_INotificationReceiver>();
            if (!list.Contains(receiver)) list.Add(receiver);
        }

        public static void RemoveNotificationReceiver<U>(U output, UnityEngine_Playables_INotificationReceiver receiver) where U : struct, IPlayableOutput
        {
            List<UnityEngine_Playables_INotificationReceiver> list;
            if (receivers.TryGetValue(output.GetHandle(), out list)) list.Remove(receiver);
        }

        public static UnityEngine_Playables_INotificationReceiver[] GetNotificationReceivers<U>(U output) where U : struct, IPlayableOutput
        {
            List<UnityEngine_Playables_INotificationReceiver> list;
            return receivers.TryGetValue(output.GetHandle(), out list) ? list.ToArray() : new UnityEngine_Playables_INotificationReceiver[0];
        }

        public static void PushNotification<U>(U output, Playable origin, UnityEngine_Playables_INotification notification, object context)
            where U : struct, IPlayableOutput
        {
            List<UnityEngine_Playables_INotificationReceiver> list;
            if (!receivers.TryGetValue(output.GetHandle(), out list)) return;
            foreach (UnityEngine_Playables_INotificationReceiver receiver in list.ToArray())
            {
                var behaviour = receiver as Object;
                if (behaviour is Object && behaviour == null) continue;
                try { receiver.OnNotify(origin, notification, context); }
                catch (Exception exception) { Debug.LogException(exception); }
            }
        }
    }

    public static class UnityEngine_Audio_AudioClipPlayable
    {
        public static void SetVolume(ref AudioClipPlayable playable, float value) { }
        public static void SetStereoPan(ref AudioClipPlayable playable, float value) { }
        public static void SetSpatialBlend(ref AudioClipPlayable playable, float value) { }
        public static float GetVolume(ref AudioClipPlayable playable) { return 1f; }
        public static float GetStereoPan(ref AudioClipPlayable playable) { return 0f; }
        public static float GetSpatialBlend(ref AudioClipPlayable playable) { return 0f; }
    }

    // ---------------------------------------------------------------- UI

    public static class UnityEngine_UI_Image
    {
        // useSpriteMesh (2019.1): images draw their sprite's rectangle.
        public static bool get_useSpriteMesh(Image image) { return false; }
        public static void set_useSpriteMesh(Image image, bool value) { }
    }

    public static class UnityEngine_UI_Slider
    {
        static readonly MethodInfo set = typeof(Slider).GetMethod("Set", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public,
            null, new[] { typeof(float), typeof(bool) }, null);

        public static void SetValueWithoutNotify(Slider slider, float value) { set.Invoke(slider, new object[] { value, false }); }
    }

    public static class UnityEngine_UI_Toggle
    {
        static readonly MethodInfo set = typeof(Toggle).GetMethod("Set", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public,
            null, new[] { typeof(bool), typeof(bool) }, null);

        public static void SetIsOnWithoutNotify(Toggle toggle, bool value) { set.Invoke(toggle, new object[] { value, false }); }
    }

    public static class UnityEngine_UI_Scrollbar
    {
        public static void SetValueWithoutNotify(Scrollbar scrollbar, float value)
        {
            UnityEngine.UI.Scrollbar.ScrollEvent saved = scrollbar.onValueChanged;
            scrollbar.onValueChanged = new UnityEngine.UI.Scrollbar.ScrollEvent();
            scrollbar.value = value;
            scrollbar.onValueChanged = saved;
        }
    }

    public static class UnityEngine_EventSystems_PointerEventData
    {
        // pointerClick (2020.1): the object that got the click.
        static readonly ConditionalWeakTable<PointerEventData, GameObject[]> clicks = new ConditionalWeakTable<PointerEventData, GameObject[]>();

        public static GameObject get_pointerClick(PointerEventData data)
        {
            GameObject[] click;
            return clicks.TryGetValue(data, out click) ? click[0] : data.pointerPress;
        }

        public static void set_pointerClick(PointerEventData data, GameObject value)
        {
            clicks.GetValue(data, d => new GameObject[1])[0] = value;
        }
    }

    // TextMeshPro's help link attribute.
    [AttributeUsage(AttributeTargets.All)]
    public class UnityEngine_UIModuleHelpURL : Attribute
    {
        public UnityEngine_UIModuleHelpURL(string url) { }
    }

    // ---------------------------------------------------------------- misc engine

    public static class UnityEngine_Resolution
    {
        public static UnityEngine_RefreshRate get_refreshRateRatio(ref Resolution resolution)
        {
            return new UnityEngine_RefreshRate { numerator = (uint)resolution.refreshRate, denominator = 1 };
        }
    }

    public struct UnityEngine_RefreshRate
    {
        public uint numerator;
        public uint denominator;
        public double value { get { return denominator == 0 ? 0 : (double)numerator / denominator; } }
    }

    public enum UnityEngine_Networking_UnityWebRequest__Result
    {
        InProgress = 0,
        Success = 1,
        ConnectionError = 2,
        ProtocolError = 3,
        DataProcessingError = 4,
    }

    public static class UnityEngine_Networking_UnityWebRequest
    {
        public static UnityEngine_Networking_UnityWebRequest__Result get_result(UnityWebRequest request)
        {
            if (request.isNetworkError) return UnityEngine_Networking_UnityWebRequest__Result.ConnectionError;
            if (request.isHttpError) return UnityEngine_Networking_UnityWebRequest__Result.ProtocolError;
            return request.isDone ? UnityEngine_Networking_UnityWebRequest__Result.Success : UnityEngine_Networking_UnityWebRequest__Result.InProgress;
        }
    }

    public static class UnityEngine_Tilemaps_TileAnimationData
    {
        public static void set_flags(ref TileAnimationData data, UnityEngine_Tilemaps_TileAnimationFlags value) { }
        public static UnityEngine_Tilemaps_TileAnimationFlags get_flags(ref TileAnimationData data) { return UnityEngine_Tilemaps_TileAnimationFlags.None; }
    }

    [Flags]
    public enum UnityEngine_Tilemaps_TileAnimationFlags
    {
        None = 0,
        LoopOnce = 1,
        PauseAnimation = 2,
        UpdatePhysics = 4,
        UnscaledTime = 8,
        SyncAnimation = 16,
    }

    // The pixel perfect camera's snapping (2019.1's engine side): 2018.2 snaps nothing.
    public static class UnityEngine_U2D_PixelPerfectRendering
    {
        public static float get_pixelSnapSpacing() { return 0f; }
        public static void set_pixelSnapSpacing(float value) { }
    }

    // Unity.Profiling categories (2020.1); the player has no profiler to report to.
    public struct Unity_Profiling_ProfilerCategory
    {
        readonly ushort id;
        public Unity_Profiling_ProfilerCategory(ushort id) { this.id = id; }
        public Unity_Profiling_ProfilerCategory(string name) { id = 0; }
        public static Unity_Profiling_ProfilerCategory get_Scripts() { return default(Unity_Profiling_ProfilerCategory); }
        public static Unity_Profiling_ProfilerCategory get_Render() { return default(Unity_Profiling_ProfilerCategory); }
        public static Unity_Profiling_ProfilerCategory get_Internal() { return default(Unity_Profiling_ProfilerCategory); }
        public static Unity_Profiling_ProfilerCategory get_Audio() { return default(Unity_Profiling_ProfilerCategory); }
        public static Unity_Profiling_ProfilerCategory get_Animation() { return default(Unity_Profiling_ProfilerCategory); }
    }

    // PlayerLoop.GetCurrentPlayerLoop (2019.3): 2018.2 sets a loop but only gives back the default one, so every
    // SetPlayerLoop comes here (the rewriter's AlwaysShimmed) and the loop set last is the current one. UniTask and
    // the game each add their systems to the current loop: with the default one, the second would drop the first's.
    public static class UnityEngine_Experimental_LowLevel_PlayerLoop
    {
        static UnityEngine.Experimental.LowLevel.PlayerLoopSystem? current;

        // The first time, the default loop with an empty TimeUpdate phase in front, where Unity 2020.2's loop has it:
        // UniTask's PlayerLoopHelper.Initialize stops ("Target PlayerLoopSystem does not found") on a loop without
        // one, before it sets its runners in, and then no UniTask ever continues. The phase runs the systems put
        // in it, at the start of the frame as 2020's does.
        public static UnityEngine.Experimental.LowLevel.PlayerLoopSystem GetCurrentPlayerLoop()
        {
            if (current.HasValue) return current.Value;
            var loop = UnityEngine.Experimental.LowLevel.PlayerLoop.GetDefaultPlayerLoop();
            var phases = new List<UnityEngine.Experimental.LowLevel.PlayerLoopSystem>(loop.subSystemList);
            phases.Insert(0, new UnityEngine.Experimental.LowLevel.PlayerLoopSystem
            {
                type = typeof(UnityEngine_PlayerLoop_TimeUpdate),
                subSystemList = new[]
                {
                    new UnityEngine.Experimental.LowLevel.PlayerLoopSystem { type = typeof(UnityEngine_PlayerLoop_TimeUpdate.WaitForLastPresentationAndUpdateTime) },
                },
            });
            loop.subSystemList = phases.ToArray();
            return loop;
        }

        // Unity gets Phases' timed copy with -rub-phases (compat/Phases.cs), the loop itself without; current stays
        // the loop as set, for the next caller to add to.
        public static void SetPlayerLoop(UnityEngine.Experimental.LowLevel.PlayerLoopSystem loop)
        {
            UnityEngine.Experimental.LowLevel.PlayerLoop.SetPlayerLoop(Phases.Instrument(loop));
            current = loop;
        }
    }

    // The job system's state (TextMeshPro asks whether it runs inside a job): 2018.2's game code never does.
    public static class Unity_Jobs_LowLevel_Unsafe_JobsUtility
    {
        public static bool get_IsExecutingJob() { return false; }
    }

    // The player loop's TimeUpdate phase (2020.2), which 2018.2's loop lacks: UniTask looks it up to put its
    // TimeUpdate timing in, and finds nothing there.
    public struct UnityEngine_PlayerLoop_TimeUpdate
    {
        public struct WaitForLastPresentationAndUpdateTime
        {
        }
    }

    // ---------------------------------------------------------------- pools (2021.1)

    public class UnityEngine_Pool_ObjectPool<T> : IDisposable where T : class
    {
        readonly Stack<T> stack = new Stack<T>();
        readonly Func<T> create;
        readonly Action<T> onGet, onRelease, onDestroy;
        readonly bool collectionCheck;
        readonly int maxSize;

        public UnityEngine_Pool_ObjectPool(Func<T> createFunc, Action<T> actionOnGet = null, Action<T> actionOnRelease = null,
            Action<T> actionOnDestroy = null, bool collectionCheck = true, int defaultCapacity = 10, int maxSize = 10000)
        {
            if (createFunc == null) throw new ArgumentNullException("createFunc");
            create = createFunc;
            onGet = actionOnGet;
            onRelease = actionOnRelease;
            onDestroy = actionOnDestroy;
            this.collectionCheck = collectionCheck;
            this.maxSize = maxSize;
        }

        public int CountAll { get; private set; }
        public int CountActive { get { return CountAll - CountInactive; } }
        public int CountInactive { get { return stack.Count; } }

        public T Get()
        {
            T element;
            if (stack.Count == 0)
            {
                element = create();
                CountAll++;
            }
            else element = stack.Pop();
            if (onGet != null) onGet(element);
            return element;
        }

        public void Release(T element)
        {
            if (collectionCheck && stack.Count > 0 && stack.Contains(element))
                throw new InvalidOperationException("Trying to release an object that has already been released to the pool.");
            if (onRelease != null) onRelease(element);
            if (stack.Count < maxSize) stack.Push(element);
            else
            {
                CountAll--;
                if (onDestroy != null) onDestroy(element);
            }
        }

        public void Clear()
        {
            if (onDestroy != null)
                foreach (T element in stack) onDestroy(element);
            stack.Clear();
            CountAll = 0;
        }

        public void Dispose() { Clear(); }
    }

    public class UnityEngine_Pool_CollectionPool<TCollection, TItem> where TCollection : class, ICollection<TItem>, new()
    {
        static readonly UnityEngine_Pool_ObjectPool<TCollection> pool =
            new UnityEngine_Pool_ObjectPool<TCollection>(() => new TCollection(), null, c => c.Clear());

        public static TCollection Get() { return pool.Get(); }
        public static void Release(TCollection toRelease) { pool.Release(toRelease); }
    }

    public class UnityEngine_Pool_ListPool<T> : UnityEngine_Pool_CollectionPool<List<T>, T>
    {
    }

    // ---------------------------------------------------------------- .NET Standard 2.1

    public static class System_Math
    {
        public static float Clamp(float value, float min, float max) { return value < min ? min : value > max ? max : value; }
        public static int Clamp(int value, int min, int max) { return value < min ? min : value > max ? max : value; }
        public static double Clamp(double value, double min, double max) { return value < min ? min : value > max ? max : value; }
        public static long Clamp(long value, long min, long max) { return value < min ? min : value > max ? max : value; }
    }

    public struct System_HashCode
    {
        int hash;

        public static int Combine<T1>(T1 a) { return Mix(17, a); }
        public static int Combine<T1, T2>(T1 a, T2 b) { return Mix(Mix(17, a), b); }
        public static int Combine<T1, T2, T3>(T1 a, T2 b, T3 c) { return Mix(Mix(Mix(17, a), b), c); }
        public static int Combine<T1, T2, T3, T4>(T1 a, T2 b, T3 c, T4 d) { return Mix(Mix(Mix(Mix(17, a), b), c), d); }

        public void Add<T>(T value) { hash = Mix(hash == 0 ? 17 : hash, value); }
        public int ToHashCode() { return hash; }

        static int Mix<T>(int seed, T value)
        {
            unchecked { return seed * 31 + (value == null ? 0 : value.GetHashCode()); }
        }
    }

    // ValueTask (System.Threading.Tasks.Extensions): UniTask converts to and from it, which the game never does.
    public enum System_Threading_Tasks_Sources_ValueTaskSourceStatus
    {
        Pending = 0,
        Succeeded = 1,
        Faulted = 2,
        Canceled = 3,
    }

    [Flags]
    public enum System_Threading_Tasks_Sources_ValueTaskSourceOnCompletedFlags
    {
        None = 0,
        UseSchedulingContext = 1,
        FlowExecutionContext = 2,
    }

    public interface System_Threading_Tasks_Sources_IValueTaskSource
    {
        System_Threading_Tasks_Sources_ValueTaskSourceStatus GetStatus(short token);
        void OnCompleted(Action<object> continuation, object state, short token, System_Threading_Tasks_Sources_ValueTaskSourceOnCompletedFlags flags);
        void GetResult(short token);
    }

    public interface System_Threading_Tasks_Sources_IValueTaskSource<TResult>
    {
        System_Threading_Tasks_Sources_ValueTaskSourceStatus GetStatus(short token);
        void OnCompleted(Action<object> continuation, object state, short token, System_Threading_Tasks_Sources_ValueTaskSourceOnCompletedFlags flags);
        TResult GetResult(short token);
    }

    public struct System_Threading_Tasks_ValueTask
    {
        readonly System_Threading_Tasks_Sources_IValueTaskSource source;
        readonly short token;

        public System_Threading_Tasks_ValueTask(System_Threading_Tasks_Sources_IValueTaskSource source, short token)
        {
            this.source = source;
            this.token = token;
        }

        public bool IsCompleted
        {
            get { return source == null || source.GetStatus(token) != System_Threading_Tasks_Sources_ValueTaskSourceStatus.Pending; }
        }

        public System_Runtime_CompilerServices_ValueTaskAwaiter GetAwaiter() { return new System_Runtime_CompilerServices_ValueTaskAwaiter(this); }

        internal void Wait(Action continuation)
        {
            if (source == null) continuation();
            else source.OnCompleted(s => ((Action)s)(), continuation, token, System_Threading_Tasks_Sources_ValueTaskSourceOnCompletedFlags.None);
        }

        internal void Result()
        {
            if (source != null) source.GetResult(token);
        }
    }

    public struct System_Runtime_CompilerServices_ValueTaskAwaiter : ICriticalNotifyCompletion
    {
        readonly System_Threading_Tasks_ValueTask task;
        internal System_Runtime_CompilerServices_ValueTaskAwaiter(System_Threading_Tasks_ValueTask task) { this.task = task; }
        public bool IsCompleted { get { return task.IsCompleted; } }
        public void GetResult() { task.Result(); }
        public void OnCompleted(Action continuation) { task.Wait(continuation); }
        public void UnsafeOnCompleted(Action continuation) { task.Wait(continuation); }
    }

    // ValueTask<T>'s constructor from a source: 2018.2's mscorlib has ValueTask<T> without sources, so the source's
    // result goes through a task.
    public static class System_Threading_Tasks_ValueTask<T>
    {
        public static System.Threading.Tasks.ValueTask<T> ctor(System_Threading_Tasks_Sources_IValueTaskSource<T> source, short token)
        {
            if (source.GetStatus(token) == System_Threading_Tasks_Sources_ValueTaskSourceStatus.Succeeded)
                return new System.Threading.Tasks.ValueTask<T>(source.GetResult(token));
            var completion = new System.Threading.Tasks.TaskCompletionSource<T>();
            source.OnCompleted(_ =>
            {
                try { completion.TrySetResult(source.GetResult(token)); }
                catch (OperationCanceledException) { completion.TrySetCanceled(); }
                catch (Exception exception) { completion.TrySetException(exception); }
            }, null, token, System_Threading_Tasks_Sources_ValueTaskSourceOnCompletedFlags.None);
            return new System.Threading.Tasks.ValueTask<T>(completion.Task);
        }
    }

    // ---------------------------------------------------------------- Awaitable (2023.1), for UniTask's adapters

    public class UnityEngine_Awaitable
    {
        Action continuation;
        bool done;

        internal void Complete()
        {
            done = true;
            Action next = continuation;
            continuation = null;
            if (next != null) next();
        }

        public static UnityEngine_Awaitable EndOfFrameAsync(CancellationToken cancellationToken)
        {
            var awaitable = new UnityEngine_Awaitable();
            AwaitableRunner.Run(awaitable, new WaitForEndOfFrame());
            return awaitable;
        }

        public static UnityEngine_Awaitable NextFrameAsync(CancellationToken cancellationToken)
        {
            var awaitable = new UnityEngine_Awaitable();
            AwaitableRunner.Run(awaitable, null);
            return awaitable;
        }

        public static UnityEngine_Awaitable WaitForSecondsAsync(float seconds, CancellationToken cancellationToken)
        {
            var awaitable = new UnityEngine_Awaitable();
            AwaitableRunner.Run(awaitable, new WaitForSeconds(seconds));
            return awaitable;
        }

        public void Cancel() { }
        public bool IsCompleted { get { return done; } }
        public Awaiter GetAwaiter() { return new Awaiter(this); }

        public struct Awaiter : ICriticalNotifyCompletion
        {
            readonly UnityEngine_Awaitable awaitable;
            internal Awaiter(UnityEngine_Awaitable awaitable) { this.awaitable = awaitable; }
            public bool IsCompleted { get { return awaitable.done; } }
            public void GetResult() { }

            public void OnCompleted(Action continuation)
            {
                if (awaitable.done) continuation();
                else awaitable.continuation += continuation;
            }

            public void UnsafeOnCompleted(Action continuation) { OnCompleted(continuation); }
        }
    }

    public class UnityEngine_Awaitable<T>
    {
        Action continuation;
        bool done;
        T result;

        internal void Complete(T value)
        {
            result = value;
            done = true;
            Action next = continuation;
            continuation = null;
            if (next != null) next();
        }

        public bool IsCompleted { get { return done; } }
        public Awaiter GetAwaiter() { return new Awaiter(this); }

        public struct Awaiter : ICriticalNotifyCompletion
        {
            readonly UnityEngine_Awaitable<T> awaitable;
            internal Awaiter(UnityEngine_Awaitable<T> awaitable) { this.awaitable = awaitable; }
            public bool IsCompleted { get { return awaitable.done; } }
            public T GetResult() { return awaitable.result; }

            public void OnCompleted(Action continuation)
            {
                if (awaitable.done) continuation();
                else awaitable.continuation += continuation;
            }

            public void UnsafeOnCompleted(Action continuation) { OnCompleted(continuation); }
        }
    }

    sealed class AwaitableRunner : MonoBehaviour
    {
        static AwaitableRunner instance;

        internal static void Run(UnityEngine_Awaitable awaitable, object wait)
        {
            if (instance == null)
            {
                var host = new GameObject("RubAwaitableRunner");
                host.hideFlags = HideFlags.HideAndDontSave;
                DontDestroyOnLoad(host);
                instance = host.AddComponent<AwaitableRunner>();
            }
            instance.StartCoroutine(Wait(awaitable, wait));
        }

        static IEnumerator Wait(UnityEngine_Awaitable awaitable, object wait)
        {
            yield return wait;
            awaitable.Complete();
        }
    }

    // Object.InstantiateAsync's operation (2022.3.20): UniTask's adapter only reads its result. An AsyncOperation, as
    // Unity 6's is: UniTask calls AsyncOperation's isDone and completed on it, which IL2CPP's C++ only compiles when
    // the type derives from it. Nothing makes one (the game never calls InstantiateAsync).
    public class UnityEngine_AsyncInstantiateOperation : AsyncOperation
    {
        public Object[] Result { get { return new Object[0]; } }
        public void Cancel() { }
        public bool IsWaitingForSceneActivation() { return false; }
        public void WaitForCompletion() { }
    }

    public class UnityEngine_AsyncInstantiateOperation<T> : UnityEngine_AsyncInstantiateOperation where T : Object
    {
        public new T[] Result { get { return new T[0]; } }
    }
}

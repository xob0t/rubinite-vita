// Stand-in for com.unity.2d.animation's SpriteSkin (Unity.2D.Animation.Runtime) on Unity 2018.2.
//
// The game's package deforms skinned sprites in Burst jobs over Unity.Collections, which 2018.2 lacks. Rubinite
// has 12 of them, all QueenLevel's WhiteLine: a 16 by 0.08 unit line on a chain of 89 bones that PinePie's
// ChainBones swings every frame. This one deforms on the CPU in LateUpdate, after ChainBones and the animators,
// into the SpriteRenderer's deformable buffer (2018.2's SpriteRendererDataAccessExtensions), so the renderer
// keeps its material, colour, sorting and the clips that animate them.
//
// The port's builder writes sprites without their skin (no bind poses, no bone weights), so the skin comes with
// this component: tools/downgrade/spriteshape_rules.py writes the game's own (its Sprite's bind poses, and each
// vertex's position and bone weights) into the scenes as the m_Skin* fields. A built sprite's vertices are the same
// points as the game's (the builder triangulates the game's outline), and each takes the weights of the nearest.
// Without a skin the sprite draws as it is, undeformed.
//
// tools/downgrade/spriteshape_rules.py compiles this file into the rewritten assemblies.

using Unity.Jobs;
using UnityEngine.Experimental.U2D;

namespace UnityEngine.U2D.Animation
{
    public sealed class SpriteSkin : MonoBehaviour
    {
        [SerializeField] Transform m_RootBone;
        [SerializeField] Transform[] m_BoneTransforms = new Transform[0];
        // The skin, from the port's asset rule: 16 floats per bone (row by row), and per vertex x, y (units from
        // the pivot), four bone indices and four weights.
        [SerializeField] float[] m_SkinBindPoses = new float[0];
        [SerializeField] float[] m_SkinVertices = new float[0];
        [SerializeField] int[] m_SkinBones = new int[0];
        [SerializeField] float[] m_SkinWeights = new float[0];

        SpriteRenderer m_Renderer;
        Sprite m_BoundSprite;
        Vector3[] m_Rest;
        int[] m_Nearest;
        Matrix4x4[] m_BindPoses;
        Matrix4x4[] m_Pose;
        bool m_Deforming;

        public Transform rootBone { get { return m_RootBone; } }
        public Transform[] boneTransforms { get { return m_BoneTransforms; } }

        void OnEnable()
        {
            m_Renderer = GetComponent<SpriteRenderer>();
            m_BoundSprite = null;
        }

        void OnDisable()
        {
            if (m_Deforming && m_Renderer != null)
                m_Renderer.DeactivateDeformableBuffer();
            m_Deforming = false;
        }

        void LateUpdate()
        {
            if (m_Renderer == null)
                return;
            Sprite sprite = m_Renderer.sprite;
            if (sprite != m_BoundSprite)
                Bind(sprite);
            if (m_Rest == null)
                return;
            int bones = m_BindPoses.Length;
            Matrix4x4 toLocal = transform.worldToLocalMatrix;
            for (int b = 0; b < bones; b++)
            {
                Transform bone = m_BoneTransforms[b];
                if (bone == null)
                    return;
                m_Pose[b] = toLocal * bone.localToWorldMatrix * m_BindPoses[b];
            }
            var vertices = m_Renderer.GetDeformableVertices();
            if (vertices.Length != m_Rest.Length)
                return;
            Vector3 min = new Vector3(float.MaxValue, float.MaxValue, 0f), max = new Vector3(float.MinValue, float.MinValue, 0f);
            for (int i = 0; i < m_Rest.Length; i++)
            {
                Vector3 rest = m_Rest[i];
                int k = m_Nearest[i] * 4;
                Vector3 sum = Vector3.zero;
                for (int j = 0; j < 4; j++)
                {
                    float weight = m_SkinWeights[k + j];
                    if (weight > 0f)
                        sum += m_Pose[m_SkinBones[k + j]].MultiplyPoint3x4(rest) * weight;
                }
                vertices[i] = sum;
                min = Vector3.Min(min, sum);
                max = Vector3.Max(max, sum);
            }
            m_Renderer.UpdateDeformableBuffer(default(JobHandle));
            m_Deforming = true;
            SetLocalBounds(new Bounds((min + max) * 0.5f, max - min));
        }

        // The renderer culls by the sprite's own bounds, which the swinging line leaves: the deformed bounds go to
        // 2018.2's internal SpriteRendererDataAccessExtensions.SetLocalAABB, as 2D Animation's SpriteSkin set them
        // (link.xml keeps the method on the PS Vita: asset_rules.PLATFORM_LINK_PRESERVE).
        static System.Reflection.MethodInfo s_SetLocalAABB;
        static bool s_LookedUp;
        readonly object[] m_BoundsArgs = new object[2];

        void SetLocalBounds(Bounds bounds)
        {
            if (!s_LookedUp)
            {
                s_LookedUp = true;
                s_SetLocalAABB = typeof(SpriteRendererDataAccessExtensions).GetMethod("SetLocalAABB",
                    System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
            }
            if (s_SetLocalAABB == null)
                return;
            m_BoundsArgs[0] = m_Renderer;
            m_BoundsArgs[1] = bounds;
            s_SetLocalAABB.Invoke(null, m_BoundsArgs);
        }

        // The built sprite's vertices and the skin vertex each takes its weights from; m_Rest null when the skin
        // doesn't fit (no skin, a bone missing, an index out of range).
        void Bind(Sprite sprite)
        {
            m_BoundSprite = sprite;
            m_Rest = null;
            if (m_Deforming)
                m_Renderer.DeactivateDeformableBuffer();
            m_Deforming = false;
            int bones = m_SkinBindPoses.Length / 16;
            int skinCount = m_SkinVertices.Length / 2;
            if (sprite == null || bones == 0 || bones > m_BoneTransforms.Length || skinCount == 0
                || m_SkinBones.Length != skinCount * 4 || m_SkinWeights.Length != skinCount * 4)
                return;
            for (int i = 0; i < m_SkinBones.Length; i++)
            {
                if (m_SkinBones[i] < 0 || m_SkinBones[i] >= bones)
                    return;
            }
            m_BindPoses = new Matrix4x4[bones];
            m_Pose = new Matrix4x4[bones];
            for (int b = 0; b < bones; b++)
            {
                Matrix4x4 m = new Matrix4x4();
                for (int r = 0; r < 4; r++)
                    for (int c = 0; c < 4; c++)
                        m[r, c] = m_SkinBindPoses[b * 16 + r * 4 + c];
                m_BindPoses[b] = m;
            }
            Vector2[] built = sprite.vertices;
            Vector3[] rest = new Vector3[built.Length];
            int[] nearest = new int[built.Length];
            for (int i = 0; i < built.Length; i++)
            {
                float best = float.MaxValue;
                for (int s = 0; s < skinCount; s++)
                {
                    float dx = m_SkinVertices[s * 2] - built[i].x, dy = m_SkinVertices[s * 2 + 1] - built[i].y;
                    float d = dx * dx + dy * dy;
                    if (d < best)
                    {
                        best = d;
                        nearest[i] = s;
                    }
                }
                rest[i] = built[i];
            }
            m_Nearest = nearest;
            m_Rest = rest;
        }
    }
}

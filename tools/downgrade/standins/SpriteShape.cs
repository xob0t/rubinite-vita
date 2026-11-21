// Stand-in for com.unity.2d.spriteshape's runtime (Unity.2D.SpriteShape.Runtime) on Unity 2018.2.
//
// The game's package (10.x) generates its geometry in Burst jobs over Unity.Collections, which 2018.2 lacks.
// Unity 2018.1 to 2018.3 have the generator in the engine instead (SpriteShapeUtility, the SpriteShape module),
// which the package's 1.x versions called. This assembly has the package's serialized types under their own
// names (the scenes and the two profiles name their scripts by this assembly's GUID and the classes' hashes),
// and its SpriteShapeController hands the spline and profile to that generator when it is enabled, filling the
// scene's own SpriteShapeRenderer, whose colour the game's clips animate.
//
// Rubinite's 109 shapes are closed, static (no code or clip edits a spline), and tinted with flat colours over
// white textures. The generator's parameters are the package's (UpdateSpriteShapeParameters, UpdateSpriteData):
// fill, edge sprites by angle range, corner sprites, adaptive UVs. A shape with no profile generates nothing,
// as the package's does.
//
// tools/downgrade/spriteshape_rules.py compiles this file into the rewritten assemblies.

using System;
using System.Collections.Generic;
using UnityEngine.Experimental.U2D;

namespace UnityEngine.U2D
{
    public enum ShapeTangentMode
    {
        Linear = 0,
        Continuous = 1,
        Broken = 2,
    }

    public enum CornerType
    {
        OuterTopLeft,
        OuterTopRight,
        OuterBottomLeft,
        OuterBottomRight,
        InnerTopLeft,
        InnerTopRight,
        InnerBottomLeft,
        InnerBottomRight,
    }

    public enum Corner
    {
        Disable = 0,
        Automatic = 1,
        Stretched = 2,
    }

    [Serializable]
    public class SplineControlPoint
    {
        public Vector3 position;
        public Vector3 leftTangent;
        public Vector3 rightTangent;
        public ShapeTangentMode mode;
        public float height = 1f;
        public int spriteIndex;
        public bool corner;
        [SerializeField] Corner m_CornerMode;

        public Corner cornerMode
        {
            get { return m_CornerMode; }
            set { m_CornerMode = value; }
        }
    }

    [Serializable]
    public class Spline
    {
        [SerializeField] bool m_IsOpenEnded;
        [SerializeField] List<SplineControlPoint> m_ControlPoints = new List<SplineControlPoint>();

        public bool isOpenEnded
        {
            get { return m_IsOpenEnded; }
            set { m_IsOpenEnded = value; }
        }

        public int GetPointCount() { return m_ControlPoints.Count; }
        public Vector3 GetPosition(int index) { return m_ControlPoints[index].position; }
        public Vector3 GetLeftTangent(int index) { return m_ControlPoints[index].leftTangent; }
        public Vector3 GetRightTangent(int index) { return m_ControlPoints[index].rightTangent; }
        public ShapeTangentMode GetTangentMode(int index) { return m_ControlPoints[index].mode; }
        public float GetHeight(int index) { return m_ControlPoints[index].height; }
        public int GetSpriteIndex(int index) { return m_ControlPoints[index].spriteIndex; }
        public Corner GetCornerMode(int index) { return m_ControlPoints[index].cornerMode; }
    }

    [Serializable]
    public class AngleRange
    {
        [SerializeField] float m_Start;
        [SerializeField] float m_End;
        [SerializeField] int m_Order;
        [SerializeField] List<Sprite> m_Sprites = new List<Sprite>();

        public float start { get { return m_Start; } set { m_Start = value; } }
        public float end { get { return m_End; } set { m_End = value; } }
        public int order { get { return m_Order; } set { m_Order = value; } }
        public List<Sprite> sprites { get { return m_Sprites; } set { m_Sprites = value; } }
    }

    [Serializable]
    public class CornerSprite
    {
        [SerializeField] CornerType m_CornerType;
        [SerializeField] List<Sprite> m_Sprites = new List<Sprite>();

        public CornerType cornerType { get { return m_CornerType; } set { m_CornerType = value; } }
        public List<Sprite> sprites { get { return m_Sprites; } set { m_Sprites = value; } }
    }

    public class SpriteShape : ScriptableObject
    {
        [SerializeField] List<AngleRange> m_Angles = new List<AngleRange>();
        [SerializeField] Texture2D m_FillTexture;
        [SerializeField] List<CornerSprite> m_CornerSprites = new List<CornerSprite>();
        [SerializeField] float m_FillOffset;
        [SerializeField] bool m_UseSpriteBorders = true;

        public List<AngleRange> angleRanges { get { return m_Angles; } set { m_Angles = value; } }
        public Texture2D fillTexture { get { return m_FillTexture; } set { m_FillTexture = value; } }
        public List<CornerSprite> cornerSprites { get { return m_CornerSprites; } set { m_CornerSprites = value; } }
        public float fillOffset { get { return m_FillOffset; } set { m_FillOffset = value; } }
        public bool useSpriteBorders { get { return m_UseSpriteBorders; } set { m_UseSpriteBorders = value; } }
    }

    public class SpriteShapeController : MonoBehaviour
    {
        // The package's fields the generator reads; the scenes' others (colliders, shadows, geometry cache,
        // modifiers) have nothing to do in Rubinite and aren't kept.
        [SerializeField] Spline m_Spline = new Spline();
        [SerializeField] SpriteShape m_SpriteShape;
        [SerializeField] float m_FillPixelPerUnit = 100f;
        [SerializeField] float m_StretchTiling = 1f;
        [SerializeField] int m_SplineDetail = 16;
        [SerializeField] bool m_AdaptiveUV = true;
        [SerializeField] bool m_StretchUV;
        [SerializeField] bool m_WorldSpaceUV;
        [SerializeField] float m_CornerAngleThreshold = 30f;

        public Spline spline { get { return m_Spline; } }
        public SpriteShape spriteShape { get { return m_SpriteShape; } set { m_SpriteShape = value; } }

        void OnEnable()
        {
            // Every time: the renderer's geometry is the generator's only copy, and a shape is a handful of points.
            Generate();
        }

        // Fills the SpriteShapeRenderer on this GameObject; false when there's nothing to generate.
        public bool Generate()
        {
            SpriteShapeRenderer renderer = GetComponent<SpriteShapeRenderer>();
            SpriteShapeParameters parameters;
            ShapeControlPoint[] points;
            SpriteShapeMetaData[] metaData;
            AngleRangeInfo[] angleRanges;
            Sprite[] edges, corners;
            if (renderer == null || !Inputs(out parameters, out points, out metaData, out angleRanges, out edges, out corners))
                return false;
            SpriteShapeUtility.GenerateSpriteShape(renderer, parameters, points, metaData, angleRanges, edges, corners);
            return true;
        }

        // The same geometry in a mesh, for checking the port's shapes in the editor: null when there's none.
        public int[] Generate(Mesh mesh)
        {
            SpriteShapeParameters parameters;
            ShapeControlPoint[] points;
            SpriteShapeMetaData[] metaData;
            AngleRangeInfo[] angleRanges;
            Sprite[] edges, corners;
            if (!Inputs(out parameters, out points, out metaData, out angleRanges, out edges, out corners))
                return null;
            return SpriteShapeUtility.Generate(mesh, parameters, points, metaData, angleRanges, edges, corners);
        }

        bool Inputs(out SpriteShapeParameters parameters, out ShapeControlPoint[] points, out SpriteShapeMetaData[] metaData,
            out AngleRangeInfo[] angleRanges, out Sprite[] edges, out Sprite[] corners)
        {
            parameters = new SpriteShapeParameters();
            points = null;
            metaData = null;
            angleRanges = null;
            edges = null;
            corners = null;
            // The package draws nothing without a profile: no fill texture and no sprites.
            if (m_SpriteShape == null || !ValidSpline())
                return false;
            int count = m_Spline.GetPointCount();
            points = new ShapeControlPoint[count];
            metaData = new SpriteShapeMetaData[count];
            for (int i = 0; i < count; i++)
            {
                points[i].position = m_Spline.GetPosition(i);
                points[i].leftTangent = m_Spline.GetLeftTangent(i);
                points[i].rightTangent = m_Spline.GetRightTangent(i);
                points[i].mode = (int)m_Spline.GetTangentMode(i);
                metaData[i].height = m_Spline.GetHeight(i);
                metaData[i].spriteIndex = (uint)Mathf.Max(0, m_Spline.GetSpriteIndex(i));
                // The package's corner mode; the engine's generator has only automatic corners.
                metaData[i].corner = m_Spline.GetCornerMode(i) != Corner.Disable;
            }

            // UpdateSpriteData: the angle ranges by order with at least one sprite, their sprites in one array; the
            // first sprite of each corner, when any is set.
            List<AngleRange> ranges = new List<AngleRange>(m_SpriteShape.angleRanges);
            ranges.Sort((a, b) => a.order.CompareTo(b.order));
            List<Sprite> edgeList = new List<Sprite>();
            List<AngleRangeInfo> infos = new List<AngleRangeInfo>();
            foreach (AngleRange range in ranges)
            {
                if (!range.sprites.Exists(s => s != null))
                    continue;
                List<int> indices = new List<int>();
                foreach (Sprite sprite in range.sprites)
                {
                    edgeList.Add(sprite);
                    indices.Add(edgeList.Count - 1);
                }
                AngleRangeInfo info = new AngleRangeInfo();
                info.start = range.start;
                info.end = range.end;
                info.order = (uint)range.order;
                info.sprites = indices.ToArray();
                infos.Add(info);
            }
            List<Sprite> cornerList = new List<Sprite>();
            if (m_SpriteShape.cornerSprites.Exists(c => c.sprites.Count > 0 && c.sprites[0] != null))
            {
                foreach (CornerSprite corner in m_SpriteShape.cornerSprites)
                    cornerList.Add(corner.sprites.Count > 0 ? corner.sprites[0] : null);
            }
            edges = edgeList.ToArray();
            corners = cornerList.ToArray();
            angleRanges = infos.ToArray();

            // UpdateSpriteShapeParameters.
            parameters.transform = m_WorldSpaceUV ? transform.localToWorldMatrix : Matrix4x4.identity;
            parameters.fillTexture = m_SpriteShape.fillTexture;
            parameters.fillScale = m_StretchUV ? (uint)m_StretchTiling : (uint)m_FillPixelPerUnit;
            parameters.splineDetail = (uint)m_SplineDetail;
            parameters.angleThreshold = m_CornerAngleThreshold >= 0f && m_CornerAngleThreshold < 90f ? m_CornerAngleThreshold : 89.9999f;
            parameters.borderPivot = m_SpriteShape.fillOffset;
            parameters.carpet = !m_Spline.isOpenEnded;
            parameters.smartSprite = m_SpriteShape.cornerSprites.Count == 0;
            parameters.adaptiveUV = m_AdaptiveUV;
            parameters.spriteBorders = m_SpriteShape.useSpriteBorders;
            return true;
        }

        // The package's ValidateSpline: two points at least, no two neighbours closer than 0.001 squared.
        bool ValidSpline()
        {
            int count = m_Spline.GetPointCount();
            if (count < 2)
                return false;
            for (int i = 0; i < count - 1; i++)
            {
                if ((m_Spline.GetPosition(i) - m_Spline.GetPosition(i + 1)).sqrMagnitude < 0.001f)
                    return false;
            }
            return true;
        }
    }
}

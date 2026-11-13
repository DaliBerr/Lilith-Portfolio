using UnityEngine;
using UnityEngine.UI;

namespace Vocalith.UI
{
    public enum UIPageSurface { Front, Back, Shadow }

    /// <summary>Cylindrical paper fold; UVs stay attached to the old page as its mesh curls.</summary>
    [RequireComponent(typeof(CanvasRenderer))]
    public sealed class UIPageCurlGraphic : MaskableGraphic
    {
        [SerializeField] private UIPageSurface surface;
        private Texture page;
        private float progress;
        private bool reverse;
        public override Texture mainTexture => surface == UIPageSurface.Front && page != null ? page : Texture2D.whiteTexture;

        public void Sample(Texture texture, float value, bool backwards)
        {
            page = texture; progress = Mathf.Clamp01(value); reverse = backwards;
            SetVerticesDirty(); SetMaterialDirty();
        }

        protected override void OnPopulateMesh(VertexHelper vh)
        {
            vh.Clear();
            if (progress >= 1f) return;
            Rect rect = rectTransform.rect;
            float t = progress * progress * (3f - 2f * progress);
            float fold = Mathf.Lerp(1.08f, -.18f, t);
            const float radius = .12f;
            if (surface == UIPageSurface.Shadow)
            {
                float strength = Mathf.Sin(progress * Mathf.PI) * .28f;
                for (int i = 0; i < 16; i++)
                {
                    float a = (i - 8f) / 8f;
                    float x0 = fold + a * .16f, x1 = x0 + .02f;
                    Color tint = new(0f, 0f, 0f, strength * (1f - Mathf.Abs(a)));
                    AddQuad(vh, rect, new Vector2(x0, 0), new Vector2(x0, 1), new Vector2(x1, 1), new Vector2(x1, 0), tint);
                }
                return;
            }
            const int columns = 96, rows = 12;
            for (int x = 0; x < columns; x++)
            for (int y = 0; y < rows; y++)
            {
                float u0 = x / (float)columns, u1 = (x + 1f) / columns;
                float v0 = y / (float)rows, v1 = (y + 1f) / rows;
                float middleAngle = Angle((u0 + u1) * .5f, (v0 + v1) * .5f, fold, radius);
                bool back = middleAngle > Mathf.PI * .5f;
                if (back != (surface == UIPageSurface.Back)) continue;
                int first = vh.currentVertCount;
                AddPageVertex(vh, rect, u0, v0, fold, radius, back);
                AddPageVertex(vh, rect, u0, v1, fold, radius, back);
                AddPageVertex(vh, rect, u1, v1, fold, radius, back);
                AddPageVertex(vh, rect, u1, v0, fold, radius, back);
                vh.AddTriangle(first, first + 1, first + 2); vh.AddTriangle(first + 2, first + 3, first);
            }
        }

        private static float Angle(float u, float v, float fold, float radius) => Mathf.Clamp((u - fold - (v - .5f) * .08f) / radius, 0f, Mathf.PI);

        private void AddPageVertex(VertexHelper vh, Rect r, float u, float v, float fold, float radius, bool back)
        {
            float f = fold + (v - .5f) * .08f;
            float distance = Mathf.Max(0f, u - f);
            float angle = Angle(u, v, fold, radius);
            float z = radius * (1f - Mathf.Cos(angle));
            float x = u <= f ? u : f + radius * Mathf.Sin(angle) - Mathf.Max(0f, distance - Mathf.PI * radius);
            float perspective = 1f + z * .36f;
            float yy = .5f + (v - .5f) * perspective;
            float shade = .7f + .3f * Mathf.Abs(Mathf.Cos(angle));
            Color tint = back ? new Color(.72f, .69f, .62f, 1f) * new Color(shade, shade, shade, 1f) : new Color(shade, shade, shade, 1f);
            vh.AddVert(new Vector3(Mathf.LerpUnclamped(r.xMin, r.xMax, reverse ? 1f - x : x), Mathf.LerpUnclamped(r.yMin, r.yMax, yy)), tint * color, new Vector2(reverse ? 1f - u : u, v));
        }

        private void AddQuad(VertexHelper vh, Rect r, Vector2 a, Vector2 b, Vector2 c, Vector2 d, Color tint)
        {
            int first = vh.currentVertCount;
            foreach (Vector2 p in new[] { a, b, c, d })
                vh.AddVert(new Vector3(Mathf.LerpUnclamped(r.xMin, r.xMax, reverse ? 1f - p.x : p.x), Mathf.LerpUnclamped(r.yMin, r.yMax, p.y)), tint, Vector2.zero);
            vh.AddTriangle(first, first + 1, first + 2); vh.AddTriangle(first + 2, first + 3, first);
        }
    }
}

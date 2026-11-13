using UnityEngine;
using UnityEngine.UI;

namespace Vocalith.UI
{
    /// <summary>A full-canvas curtain with an irregular brush edge and a covered midpoint.</summary>
    [AddComponentMenu("UI/Ink Wipe Graphic")]
    [RequireComponent(typeof(CanvasRenderer))]
    public sealed class UIInkWipeGraphic : MaskableGraphic
    {
        private float progress;
        public void Sample(float value)
        {
            progress = Mathf.Clamp01(value);
            SetVerticesDirty();
        }

        protected override void OnPopulateMesh(VertexHelper vh)
        {
            vh.Clear();
            if (progress <= 0f || progress >= 1f) return;
            Rect r = rectTransform.rect;
            bool uncover = progress > .5f;
            float t = uncover ? Mathf.InverseLerp(.56f, 1f, progress) : Mathf.InverseLerp(0f, .44f, progress);
            t = t * t * (3f - 2f * t);
            float edge = Mathf.Lerp(r.xMin - 65f, r.xMax + 65f, t);
            const int rows = 80;
            for (int row = 0; row < rows; row++)
            {
                float y0 = Mathf.Lerp(r.yMin, r.yMax, row / (float)rows);
                float y1 = Mathf.Lerp(r.yMin, r.yMax, (row + 1f) / rows);
                float x0 = Mathf.Clamp(edge + EdgeNoise(y0), r.xMin, r.xMax);
                float x1 = Mathf.Clamp(edge + EdgeNoise(y1), r.xMin, r.xMax);
                int n = vh.currentVertCount;
                vh.AddVert(new Vector3(uncover ? x0 : r.xMin, y0), color, Vector2.zero);
                vh.AddVert(new Vector3(uncover ? x1 : r.xMin, y1), color, Vector2.zero);
                vh.AddVert(new Vector3(uncover ? r.xMax : x1, y1), color, Vector2.zero);
                vh.AddVert(new Vector3(uncover ? r.xMax : x0, y0), color, Vector2.zero);
                vh.AddTriangle(n, n + 1, n + 2); vh.AddTriangle(n + 2, n + 3, n);
            }
        }

        private static float EdgeNoise(float y) => Mathf.Sin(y * .018f) * 20f + Mathf.Sin(y * .071f) * 11f + Mathf.Sin(y * .19f) * 4f;
    }
}

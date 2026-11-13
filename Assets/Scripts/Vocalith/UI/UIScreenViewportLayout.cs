using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;

namespace Vocalith.UI
{
    /// <summary>仅调整现有 UI 层的可用区域和裁剪，不创建替代布局。</summary>
    internal sealed class UIScreenViewportLayout
    {
        private readonly Dictionary<RectTransform, RectMask2D> ownedMasks = new();
        private readonly List<Canvas> canvases = new();
        private readonly List<RectTransform> destroyedLayers = new();
        internal Rect Viewport { get; private set; } = new(0f, 0f, 1f, 1f);

        internal bool SetViewport(Rect viewport)
        {
            if (float.IsNaN(viewport.x) || float.IsNaN(viewport.y) ||
                float.IsNaN(viewport.width) || float.IsNaN(viewport.height) ||
                float.IsInfinity(viewport.x) || float.IsInfinity(viewport.y) ||
                float.IsInfinity(viewport.width) || float.IsInfinity(viewport.height)) return false;
            float x = Mathf.Clamp(viewport.x, 0f, 0.9999f);
            float y = Mathf.Clamp(viewport.y, 0f, 0.9999f);
            Rect safe = new(x, y, Mathf.Clamp(viewport.width, 0.0001f, 1f - x),
                Mathf.Clamp(viewport.height, 0.0001f, 1f - y));
            if (Viewport == safe) return false;
            Viewport = safe;
            return true;
        }

        internal void ApplyToLayer(RectTransform layer)
        {
            layer.anchorMin = Viewport.min;
            layer.anchorMax = Viewport.max;
            bool needsClip = Viewport != new Rect(0f, 0f, 1f, 1f);
            if (!ownedMasks.TryGetValue(layer, out RectMask2D mask) && needsClip && layer.GetComponent<RectMask2D>() == null)
            {
                mask = layer.gameObject.AddComponent<RectMask2D>();
                ownedMasks.Add(layer, mask);
            }
            if (mask != null) mask.enabled = needsClip;
        }

        internal Vector2 AdjustReferenceResolution(Vector2 reference)
            => new(reference.x / Viewport.width, reference.y / Viewport.height);

        internal void ApplyOverrideCanvasClipping(Canvas root)
        {
            if (root == null) return;
            destroyedLayers.Clear();
            foreach (var pair in ownedMasks)
            {
                if (pair.Key == null || pair.Value == null) destroyedLayers.Add(pair.Key);
                else if (Viewport == new Rect(0f, 0f, 1f, 1f)) pair.Value.enabled = false;
            }
            foreach (RectTransform layer in destroyedLayers) ownedMasks.Remove(layer);
            if (Viewport == new Rect(0f, 0f, 1f, 1f)) return;

            // TMP 下拉列表等独立排序 Canvas 会绕过祖先遮罩，需要在它自身裁剪。
            RectTransform rootRect = (RectTransform)root.transform;
            Vector3 min = rootRect.TransformPoint(rootRect.rect.min + Vector2.Scale(rootRect.rect.size, Viewport.min));
            Vector3 max = rootRect.TransformPoint(rootRect.rect.min + Vector2.Scale(rootRect.rect.size, Viewport.max));
            root.GetComponentsInChildren(false, canvases);
            foreach (Canvas canvas in canvases)
            {
                if (canvas == root || !canvas.overrideSorting || canvas.transform is not RectTransform rect) continue;
                if (!ownedMasks.TryGetValue(rect, out RectMask2D mask))
                {
                    if (rect.GetComponent<RectMask2D>() != null) continue;
                    mask = rect.gameObject.AddComponent<RectMask2D>();
                    ownedMasks.Add(rect, mask);
                }
                Vector2 localMin = rect.InverseTransformPoint(min);
                Vector2 localMax = rect.InverseTransformPoint(max);
                mask.padding = new Vector4(Mathf.Max(0f, localMin.x - rect.rect.xMin),
                    Mathf.Max(0f, localMin.y - rect.rect.yMin), Mathf.Max(0f, rect.rect.xMax - localMax.x),
                    Mathf.Max(0f, rect.rect.yMax - localMax.y));
                mask.enabled = true;
            }
        }
    }
}

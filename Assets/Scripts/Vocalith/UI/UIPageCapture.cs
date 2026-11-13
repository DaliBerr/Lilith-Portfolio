using System;
using UnityEngine;
using UnityEngine.UI;

namespace Vocalith.UI
{
    /// <summary>Explicit camera/canvas rig, outside the screen canvas. Never creates UI at runtime.</summary>
    [DisallowMultipleComponent]
    public sealed class UIPageCapture : MonoBehaviour
    {
        [SerializeField] private Camera captureCamera;
        [SerializeField] private Canvas captureCanvas;
        [SerializeField, Range(512, 4096)] private int maximumWidth = 2048;
        private const int CaptureLayer = 5; // The isolated capture rig renders the built-in UI layer only.

        public RenderTexture Capture(RectTransform source)
        {
            if (captureCamera == null || captureCanvas == null || source == null)
                throw new InvalidOperationException("Page capture requires the authored camera, canvas and content references.");
            Canvas.ForceUpdateCanvases();
            Vector2 size = source.rect.size;
            if (size.x < 1f || size.y < 1f) throw new InvalidOperationException("Page capture has no layout area.");
            int width = Mathf.Clamp(Mathf.RoundToInt(size.x), 1, maximumWidth);
            int height = Mathf.Max(1, Mathf.RoundToInt(width * size.y / size.x));
            var texture = RenderTexture.GetTemporary(width, height, 24, RenderTextureFormat.ARGB32);
            texture.name = "UI page snapshot";
            texture.filterMode = FilterMode.Bilinear;
            Transform parent = source.parent;
            int sibling = source.GetSiblingIndex();
            Vector2 anchorMin = source.anchorMin, anchorMax = source.anchorMax, pivot = source.pivot, sizeDelta = source.sizeDelta;
            Vector3 position = source.anchoredPosition3D, scale = source.localScale;
            Quaternion rotation = source.localRotation;
            Transform[] children = source.GetComponentsInChildren<Transform>(true);
            int[] layers = new int[children.Length];
            for (int i = 0; i < children.Length; i++) layers[i] = children[i].gameObject.layer;
            RenderTexture previousTarget = captureCamera.targetTexture;
            RenderTexture previousActive = RenderTexture.active;
            try
            {
                Canvas sourceCanvas = source.GetComponentInParent<Canvas>();
                if (sourceCanvas != null) captureCanvas.additionalShaderChannels = sourceCanvas.rootCanvas.additionalShaderChannels;
                ((RectTransform)captureCanvas.transform).sizeDelta = size;
                captureCamera.orthographicSize = size.y * .5f;
                captureCamera.aspect = size.x / size.y;
                captureCamera.targetTexture = texture;
                source.SetParent(captureCanvas.transform, false);
                if (source.parent != captureCanvas.transform)
                    throw new InvalidOperationException("Page capture needs a runtime instance or an unpacked preview copy.");
                source.anchorMin = source.anchorMax = source.pivot = new Vector2(.5f, .5f);
                source.sizeDelta = size;
                source.anchoredPosition3D = Vector3.zero;
                source.localRotation = Quaternion.identity;
                source.localScale = Vector3.one;
                for (int i = 0; i < children.Length; i++) children[i].gameObject.layer = CaptureLayer;
                Canvas.ForceUpdateCanvases();
                captureCamera.Render();
                return texture;
            }
            catch
            {
                RenderTexture.ReleaseTemporary(texture);
                throw;
            }
            finally
            {
                captureCamera.targetTexture = previousTarget;
                RenderTexture.active = previousActive;
                source.SetParent(parent, false);
                source.SetSiblingIndex(sibling);
                source.anchorMin = anchorMin; source.anchorMax = anchorMax; source.pivot = pivot;
                source.sizeDelta = sizeDelta; source.anchoredPosition3D = position;
                source.localScale = scale; source.localRotation = rotation;
                for (int i = 0; i < children.Length; i++)
                    if (children[i] != null) children[i].gameObject.layer = layers[i];
                Canvas.ForceUpdateCanvases();
            }
        }
    }
}

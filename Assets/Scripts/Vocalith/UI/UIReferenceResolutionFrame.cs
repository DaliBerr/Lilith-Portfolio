using UnityEngine;

namespace Vocalith.UI
{
    /// <summary>Keeps an authored reference canvas proportional inside its parent.</summary>
    [ExecuteAlways, DisallowMultipleComponent, RequireComponent(typeof(RectTransform))]
    public sealed class UIReferenceResolutionFrame : MonoBehaviour
    {
        [SerializeField] private Vector2 referenceSize = new(1920, 1080);
        private bool applying;
        private void OnEnable() => ApplyNow();
        private void OnRectTransformDimensionsChange() => ApplyNow();

        public void ApplyNow()
        {
            if (applying || transform is not RectTransform rect || rect.parent is not RectTransform parent ||
                referenceSize.x <= 0 || referenceSize.y <= 0 || parent.rect.width <= 0 || parent.rect.height <= 0) return;
            applying = true;
            try
            {
                float scale = Mathf.Min(parent.rect.width / referenceSize.x, parent.rect.height / referenceSize.y);
                rect.anchorMin = rect.anchorMax = rect.pivot = new Vector2(.5f, .5f);
                rect.anchoredPosition = Vector2.zero;
                rect.sizeDelta = referenceSize;
                rect.localScale = Vector3.one * scale;
            }
            finally { applying = false; }
        }
    }
}

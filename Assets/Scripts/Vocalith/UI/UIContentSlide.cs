using UnityEngine;

namespace Vocalith.UI
{
    /// <summary>Short, explicit local content transition; never changes page ownership.</summary>
    [DisallowMultipleComponent]
    public sealed class UIContentSlide : MonoBehaviour
    {
        [SerializeField] private RectTransform target;
        [SerializeField, Min(.01f)] private float duration = .18f;
        [SerializeField] private float distance = 36f;
        private Vector2 rest;
        private float elapsed, direction;
        private bool running;

        public void Play(bool backwards)
        {
            Cancel();
            if (target == null || !isActiveAndEnabled) return;
            rest = target.anchoredPosition;
            direction = backwards ? -1f : 1f;
            elapsed = 0f; running = true;
            target.anchoredPosition = rest + Vector2.right * (direction * distance);
        }

        private void Update()
        {
            if (!running) return;
            elapsed += UITransitionTime.Delta;
            float t = Mathf.Clamp01(elapsed / duration);
            target.anchoredPosition = rest + Vector2.right * (direction * distance * Mathf.Pow(1f - t, 3f));
            if (t >= 1f) Cancel();
        }

        public void Cancel()
        {
            if (running && target != null) target.anchoredPosition = rest;
            running = false;
        }
        private void OnDisable() => Cancel();
    }
}

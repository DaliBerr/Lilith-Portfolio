using System;
using UnityEngine;
using Vocalith.Logging;

namespace Vocalith.UI
{
    /// <summary>Snapshot presentation only: the owner commits its tab synchronously.</summary>
    [DisallowMultipleComponent]
    public sealed class UIPageTurnPresenter : MonoBehaviour
    {
        [SerializeField] private RectTransform content;
        [SerializeField] private CanvasGroup contentInput;
        [SerializeField] private GameObject foldOverlay;
        [SerializeField] private UIPageCurlGraphic front;
        [SerializeField] private UIPageCurlGraphic back;
        [SerializeField] private UIPageCurlGraphic shadow;
        [SerializeField, Min(.01f)] private float duration = .4f;
        private UIPageCapture capture;
        private RenderTexture snapshot;
        private float elapsed;
        private bool reverse, running, wasInteractable, wasBlocking;
        public bool IsTurning => running;

        public void Bind(UIPageCapture service) => capture = service;

        public bool Begin(bool backwards)
        {
            Cancel();
            if (capture == null || content == null || contentInput == null || foldOverlay == null || front == null || back == null || shadow == null || !isActiveAndEnabled) return false;
            try { snapshot = capture.Capture(content); }
            catch (Exception exception)
            {
                GameDebug.LogWarning($"[UIPageTurn] Snapshot unavailable: {exception.Message}");
                return false;
            }
            wasInteractable = contentInput.interactable;
            wasBlocking = contentInput.blocksRaycasts;
            contentInput.interactable = false;
            contentInput.blocksRaycasts = true; // Keep clicks inside the page from leaking to gameplay.
            reverse = backwards; elapsed = 0f; running = true;
            foldOverlay.SetActive(true);
            Sample(0f);
            return true;
        }

        private void Update()
        {
            if (!running) return;
            elapsed += UITransitionTime.Delta;
            Sample(elapsed / duration);
            if (elapsed >= duration) Cancel();
        }

        public void Sample(float progress)
        {
            if (front != null) front.Sample(snapshot, progress, reverse);
            if (back != null) back.Sample(null, progress, reverse);
            if (shadow != null) shadow.Sample(null, progress, reverse);
        }

        public void Cancel()
        {
            if (running && contentInput != null)
            {
                contentInput.interactable = wasInteractable;
                contentInput.blocksRaycasts = wasBlocking;
            }
            running = false;
            if (foldOverlay != null) foldOverlay.SetActive(false);
            if (front != null) front.Sample(null, 1f, false);
            if (snapshot != null) { RenderTexture.ReleaseTemporary(snapshot); snapshot = null; }
        }

        private void OnDisable() => Cancel();
        private void OnDestroy() => Cancel();
    }
}

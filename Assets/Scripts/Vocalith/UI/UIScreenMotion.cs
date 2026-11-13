using System;
using UnityEngine;

namespace Vocalith.UI
{
    public enum UIScreenMotionStyle { LayeredSlide, Popup, ContentSlide, Ink }

    /// <summary>Authored presentation tracks. Navigation still owns timing, input and lifetime.</summary>
    [DisallowMultipleComponent]
    public sealed class UIScreenMotion : MonoBehaviour
    {
        [Serializable]
        public struct Track
        {
            public RectTransform target;
            public Vector2 offset;
            [Range(.5f, 1f)] public float hiddenScale;
            [Range(0f, .4f)] public float delay;
        }

        [SerializeField] private UIScreenMotionStyle style;
        [SerializeField, Min(0f)] private float showDuration = .3f;
        [SerializeField, Min(0f)] private float hideDuration = .2f;
        [SerializeField] private Track[] tracks = Array.Empty<Track>();
        private Vector2[] positions;
        private Vector3[] scales;
        private bool hasPose;

        public UIScreenMotionStyle Style => style;
        public float Duration(bool showing) => showing ? showDuration : hideDuration;

        public void Begin()
        {
            Restore();
            positions = new Vector2[tracks.Length];
            scales = new Vector3[tracks.Length];
            for (int i = 0; i < tracks.Length; i++)
            {
                if (tracks[i].target == null) continue;
                positions[i] = tracks[i].target.anchoredPosition;
                scales[i] = tracks[i].target.localScale;
            }
            hasPose = true;
        }

        public void Sample(float progress, bool showing)
        {
            if (!hasPose || style == UIScreenMotionStyle.Ink) return;
            for (int i = 0; i < tracks.Length; i++)
            {
                Track track = tracks[i];
                if (track.target == null) continue;
                float t = Mathf.Clamp01((progress - (showing ? track.delay : 0f)) / (1f - (showing ? track.delay : 0f)));
                float visible = showing ? 1f - Mathf.Pow(1f - t, 3f) : 1f - t * t;
                float scale = Mathf.Lerp(track.hiddenScale > 0f ? track.hiddenScale : 1f, 1f, visible);
                if (style == UIScreenMotionStyle.Popup && showing)
                    scale += Mathf.Sin(t * Mathf.PI) * .018f;
                track.target.anchoredPosition = positions[i] + track.offset * (1f - visible);
                track.target.localScale = scales[i] * scale;
            }
        }

        public void Restore()
        {
            if (!hasPose) return;
            for (int i = 0; i < tracks.Length; i++)
            {
                if (tracks[i].target == null) continue;
                tracks[i].target.anchoredPosition = positions[i];
                tracks[i].target.localScale = scales[i];
            }
            hasPose = false;
        }

        private void OnDisable() => Restore();
    }
}

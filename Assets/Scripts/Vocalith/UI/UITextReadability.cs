using System.Collections.Generic;
using TMPro;
using UnityEngine;

namespace Vocalith.UI
{
    /// <summary>Preserves authored typography while enforcing a screen-pixel floor on overlay UI.</summary>
    internal sealed class UITextReadability
    {
        private sealed class State
        {
            public float size, min, max, appliedSize, appliedMin, appliedMax;
        }

        private readonly Dictionary<TMP_Text, State> states = new();
        private readonly List<TextMeshProUGUI> labels = new();
        private readonly List<TMP_Text> destroyed = new();

        internal void Apply(Canvas root, float minimumScreenFontSize)
        {
            if (root == null || root.renderMode != RenderMode.ScreenSpaceOverlay) return;
            root.GetComponentsInChildren(false, labels);
            foreach (TMP_Text label in labels)
            {
                if (!label.isActiveAndEnabled || label.canvas == null || label.canvas.rootCanvas != root) continue;
                if (!states.TryGetValue(label, out State state))
                {
                    state = new State
                    {
                        size = label.fontSize, min = label.fontSizeMin, max = label.fontSizeMax,
                        appliedSize = label.fontSize, appliedMin = label.fontSizeMin, appliedMax = label.fontSizeMax
                    };
                    states.Add(label, state);
                }

                // Keep runtime/localization changes as the new source, rather than restoring stale values.
                if (!label.enableAutoSizing && !Mathf.Approximately(label.fontSize, state.appliedSize))
                    state.size = label.fontSize;
                if (!Mathf.Approximately(label.fontSizeMin, state.appliedMin)) state.min = label.fontSizeMin;
                if (!Mathf.Approximately(label.fontSizeMax, state.appliedMax)) state.max = label.fontSizeMax;

                float scale = label.rectTransform.localToWorldMatrix.MultiplyVector(Vector3.up).magnitude;
                if (scale <= 0.0001f) continue;
                float floor = minimumScreenFontSize / scale;
                if (label.enableAutoSizing)
                {
                    state.appliedMin = Mathf.Max(state.min, floor);
                    state.appliedMax = Mathf.Max(state.max, state.appliedMin);
                    label.fontSizeMin = state.appliedMin;
                    label.fontSizeMax = state.appliedMax;
                }
                else
                {
                    state.appliedSize = Mathf.Max(state.size, floor);
                    label.fontSize = state.appliedSize;
                }
            }

            destroyed.Clear();
            foreach (TMP_Text label in states.Keys)
                if (label == null) destroyed.Add(label);
            foreach (TMP_Text label in destroyed) states.Remove(label);
        }

        internal void Restore()
        {
            foreach (var entry in states)
            {
                TMP_Text label = entry.Key;
                State state = entry.Value;
                if (label == null) continue;
                if (!label.enableAutoSizing && Mathf.Approximately(label.fontSize, state.appliedSize))
                    label.fontSize = state.size;
                if (Mathf.Approximately(label.fontSizeMin, state.appliedMin)) label.fontSizeMin = state.min;
                if (Mathf.Approximately(label.fontSizeMax, state.appliedMax)) label.fontSizeMax = state.max;
            }
            states.Clear();
            labels.Clear();
        }
    }
}

using UnityEngine;

namespace Vocalith.UI
{
    internal static class UITransitionTime
    {
        // EditMode navigation tests advance enumerators without a running player clock.
        internal static float Delta => Application.isPlaying
            ? ValidDelta(Time.unscaledDeltaTime)
            : 1f / 60f;

        internal static float ValidDelta(float value) =>
            value > 0f && !float.IsNaN(value) && !float.IsInfinity(value) ? value : 1f / 60f;
    }
}

using HarmonyLib;

namespace ADOFAI.EditorTweaks.ChartRendering.Features.ChartRendering
{
    internal static class ChartRenderCustomFrameRate
    {
        private static bool active;
        private static int refreshCount;
        private static readonly WorldFrameGate gate = new WorldFrameGate();

        public static void Begin()
        {
            active = true;
            refreshCount = 0;
            gate.Reset();
        }

        public static void End()
        {
            active = false;
            gate.Reset();
        }

        public static void RecordScreenRefresh()
        {
            if (!active || !ChartRenderSession.IsRendering)
            {
                return;
            }

            refreshCount++;
        }

        public static bool ShouldRefreshWorld()
        {
            scrCamera? camera = scrCamera.instance;
            float rate = active && ChartRenderSession.IsRendering && camera != null && camera.enableCustomFPS
                ? camera.frameRate : 0f;
            if (!(rate > 0.001f)) rate = 0f;
            if (rate != gate.Rate)
            {
                ChartRenderDiagnostics.Log(rate == 0f ? "Custom frame rate disabled."
                    : "Custom frame rate enabled. frameRate=" + rate + ".");
            }

            return gate.Advance(rate, refreshCount);
        }

        public static bool IsLimited => gate.Rate > 0f;
    }

    // Use the game's snapshot notifications, not a second timer that can drift out of phase.
    internal sealed class WorldFrameGate
    {
        private int consumed;
        public float Rate { get; private set; }

        public void Reset()
        {
            Rate = 0f;
            consumed = 0;
        }

        public bool Advance(float rate, int refreshCount)
        {
            bool refresh = rate == 0f || Rate != rate || consumed != refreshCount;
            Rate = rate;
            consumed = refreshCount;
            return refresh;
        }
    }

    [HarmonyPatch(typeof(scrCamera), "UpdateCustomFrameRateScreen")]
    internal static class ChartRenderCustomFrameRateScreenPatch
    {
        private static void Prefix()
        {
            ChartRenderCustomFrameRate.RecordScreenRefresh();
        }
    }
}

using System;
using System.Threading;
using ADOFAI.EditorTweaks.Api.Rendering;
using ADOFAI.EditorTweaks.ChartRendering.Features.ChartRendering;
using ADOFAI.EditorTweaks.ChartRendering.Features.WebUi;
using ADOFAI.EditorTweaks.ChartRendering.Patching;
using UnityModManagerNet;

namespace ADOFAI.EditorTweaks.ChartRendering
{
    public static class Main
    {
        public static UnityModManager.ModEntry? Mod { get; private set; }

        public static Settings Settings { get; private set; } = null!;

        internal static int UnityThreadId { get; private set; }

        public static bool Load(UnityModManager.ModEntry modEntry)
        {
            UnityThreadId = Thread.CurrentThread.ManagedThreadId;
            Mod = modEntry;
            Localization.Load(modEntry);
            Settings = Settings.Load(modEntry);
            Settings.EnsureDefaults(modEntry);
            ChartRenderHardwareFallback.Initialize();
            // Nothing can be rendering yet, so any temp folder in the workspace is a leftover from a
            // crash or a killed game; they are as large as finished videos.
            ChartRenderWorkspace.CleanupAtStartup(Settings);

            modEntry.OnToggle = OnToggle;
            modEntry.OnUpdate = OnUpdate;
            modEntry.OnGUI = Settings.OnGUI;
            modEntry.OnSaveGUI = Settings.OnSaveGUI;

            modEntry.Logger.Log("ADOFAI.EditorTweaks.ChartRendering loaded.");
            return true;
        }

        private static void OnUpdate(UnityModManager.ModEntry modEntry, float deltaTime)
        {
            ChartModStatus.Update(modEntry);
        }

        private static bool OnToggle(UnityModManager.ModEntry modEntry, bool value)
        {            if (value)
            {
                modEntry.Logger.Log("ADOFAI.EditorTweaks.ChartRendering enabled.");
                PatchManager.ApplyAll(modEntry.Info.Id);
                if (PatchManager.IsAvailable(PatchFeature.ChartRendering))
                {
                    ChartRenderService.Ensure();
                }
                else
                {
                    ChartRenderService.Destroy();
                    ChartRenderAvailability availability = ChartRenderService.GetAvailability();
                    modEntry.Logger.Error(
                        "Chart rendering service was not started because patches are unavailable: "
                        + availability.Message);
                }

                WebUiHost.Ensure();
                ChartRenderQuitGuard.Install();
                // Background probe when nothing is saved yet or the GPU / FFmpeg changed.
                ChartEncoderCapabilities.EnsureCurrent();
                // Give missing FFmpeg five seconds before starting the download on its own.
                ChartFfmpegInstaller.RequestCountdown();
            }
            else
            {
                modEntry.Logger.Log("ADOFAI.EditorTweaks.ChartRendering disabled.");
                ChartRenderQuitGuard.Uninstall();
                WebUiHost.Destroy();
                ChartRenderService.Destroy();
                ChartRenderCompatibility.Shutdown();
                PatchManager.UnpatchAll();
                ChartModStatus.Reset(modEntry);
            }

            return true;
        }

        public static void Log(string message)
        {
            Mod?.Logger.Log(message);
        }

    }
}

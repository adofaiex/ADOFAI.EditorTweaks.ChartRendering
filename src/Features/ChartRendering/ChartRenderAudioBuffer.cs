using System;
using System.Collections.Generic;
using UnityEngine;

namespace ADOFAI.EditorTweaks.ChartRendering.Features.ChartRendering
{
    // Ported from CheryTools AET Recorder (sui), with the reload wait limited to external songs.
    //
    // Unity's AudioRenderer returns no samples at all when the DSP buffer is larger than
    // RenderDspBufferSize (a 1024 buffer gave zero samples for a whole render), so renders switch the
    // buffer temporarily and switch it back afterwards.
    //
    // Changing the buffer needs AudioSettings.Reset, which restarts the audio system and drops the data
    // of every AudioClip loaded at runtime: a custom level's song, and its custom sounds. Hit sounds are
    // game assets and survive. The original code called Reset at the end of every render even when the
    // buffer had not changed, so every render after the first had hit sounds but no music until the
    // level was reloaded. Reset now only runs when the buffer really changes, and the level song and
    // custom sounds are reloaded through scnGame after each reset; the render waits for the song
    // (IsReloadingSong) before starting playback. Clips owned by other mods (e.g. CReplay key sounds)
    // cannot be reloaded from here. Players whose buffer is already at most RenderDspBufferSize never
    // trigger a reset.
    internal sealed class ChartRenderAudioBuffer
    {
        private const int RenderDspBufferSize = 256;

        // Lowest value of the game's "Audio Buffer Size" setting.
        private const int SmallestGameBufferSize = 64;

        private AudioConfiguration savedConfiguration;
        private bool waitForSongReload;
        private bool active;
        private bool changed;

        public bool IsActive => active;

        public static int RequiredDspBufferSize => RenderDspBufferSize;

        // A device switch can invalidate the entire snapshot. Never combine values from
        // separate Unity calls, and never keep an invalid configuration for Restore().
        private static bool TryReadConfiguration(out AudioConfiguration configuration)
        {
            try
            {
                configuration = AudioSettings.GetConfiguration();
                if (configuration.dspBufferSize > 0 && configuration.sampleRate >= configuration.dspBufferSize)
                {
                    return true;
                }
            }
            catch (Exception)
            {
                // The page can show unknown values; capture must have a usable snapshot.
            }

            configuration = default;
            return false;
        }

        private static AudioConfiguration RequireConfiguration()
        {
            if (TryReadConfiguration(out AudioConfiguration configuration) || TryReadConfiguration(out configuration))
            {
                return configuration;
            }

            throw new InvalidOperationException("Cannot read the audio configuration. Check the output device and retry."
                + " / 无法读取音频配置，请检查音频输出设备后重试。");
        }

        // After a reset, check the actual buffer Unity selected, not the requested size.
        public static AudioConfiguration RequireCaptureConfiguration(int simulationFps)
        {
            AudioConfiguration configuration = RequireConfiguration();
            int maxFps = configuration.sampleRate / configuration.dspBufferSize;
            if (simulationFps > maxFps)
            {
                int buffer = GetBufferSizeFor(simulationFps, configuration.sampleRate);
                string hint = buffer <= 0 ? "请降低帧率。"
                    : "可以降低帧率，或者在游戏设置里把“音频缓存长度”调到 " + buffer + " 或更小。";
                throw new InvalidOperationException("Simulation frame rate " + simulationFps
                    + " FPS is too high for audio capture (maximum " + maxFps + " FPS at " + configuration.sampleRate
                    + " Hz with a " + configuration.dspBufferSize + "-sample audio buffer). / 内部帧率 "
                    + simulationFps + " 过高，音频无法捕获，最高 " + maxFps + " 帧/秒。" + hint);
            }

            return configuration;
        }

        // Largest buffer the game offers (64, 128, 256...) that still allows this frame rate, or 0.
        private static int GetBufferSizeFor(int framesPerSecond, int sampleRate)
        {
            for (int buffer = RenderDspBufferSize; buffer >= SmallestGameBufferSize; buffer /= 2)
            {
                if (sampleRate / buffer >= framesPerSecond)
                {
                    return buffer;
                }
            }

            return 0;
        }

        // Read by the settings page.
        public static Dictionary<string, object> BuildState()
        {
            // Only the preview anticipates the temporary reduction performed by Begin().
            int maxFps = TryReadConfiguration(out AudioConfiguration configuration)
                ? configuration.sampleRate / Math.Min(configuration.dspBufferSize, RenderDspBufferSize)
                : 0;
            return new Dictionary<string, object>
            {
                ["sampleRate"] = configuration.sampleRate,
                ["bufferSize"] = configuration.dspBufferSize,
                ["maxFps"] = maxFps
            };
        }

        // True while an external song still has no clip or is still loading after the reset. This
        // also covers a clip that is cleared and then reused, where comparing object references
        // would either return too early (null) or wait forever (same reference).
        public bool IsReloadingSong
        {
            get
            {
                if (!waitForSongReload)
                {
                    return false;
                }

                AudioSource? song = ADOBase.conductor?.song;
                if (song == null || song.clip == null)
                {
                    return true;
                }

                return song.clip.loadState != AudioDataLoadState.Loaded;
            }
        }

        public void Begin()
        {
            if (active)
            {
                return;
            }

            savedConfiguration = RequireConfiguration();
            active = true;
            int originalSize = savedConfiguration.dspBufferSize;
            if (originalSize <= RenderDspBufferSize)
            {
                ChartRenderDiagnostics.Log("Render audio DSP buffer unchanged. dspBufferSize=" + originalSize
                    + " sampleRate=" + savedConfiguration.sampleRate + ".");
                return;
            }

            AudioConfiguration renderConfiguration = savedConfiguration;
            renderConfiguration.dspBufferSize = RenderDspBufferSize;
            // Mark the change before resetting: if ReloadSong/ReloadCustomSounds throws, Restore
            // must still put the original DSP buffer back instead of leaving it at 256.
            changed = true;
            ResetAndReloadLevelAudio(renderConfiguration);
            ChartRenderDiagnostics.Log("Render audio DSP buffer set temporarily. original=" + originalSize
                + " render=" + RenderDspBufferSize + "; reloading level song and custom sounds.");
        }

        public void Restore()
        {
            if (!active)
            {
                return;
            }

            active = false;
            if (!changed)
            {
                return;
            }

            changed = false;
            try
            {
                ResetAndReloadLevelAudio(savedConfiguration);
                ChartRenderDiagnostics.Log("Render audio DSP buffer restored. dspBufferSize="
                    + savedConfiguration.dspBufferSize + "; reloading level song and custom sounds.");
            }
            catch (Exception exception)
            {
                ChartRenderDiagnostics.Log("Failed to restore render audio DSP buffer: " + exception.Message);
            }
        }

        private void ResetAndReloadLevelAudio(AudioConfiguration configuration)
        {
            // External songs are loaded at runtime and lose their data in AudioSettings.Reset;
            // official and bundled levels use game assets, which survive the reset and may come
            // back as the same clip. Wait on the clip's load state instead of object identity so a
            // cleared clip and a reused clip are both handled.
            waitForSongReload = !ADOBase.isInternalLevel && !ADOBase.isBundleLevel;
            AudioSettings.Reset(configuration);
            scnGame? game = scnGame.instance;
            if (game == null)
            {
                waitForSongReload = false;
                return;
            }

            game.ReloadSong(force: true);
            game.ReloadCustomSounds(force: true);
        }
    }
}

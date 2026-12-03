using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using UnityEngine;

namespace ADOFAI.EditorTweaks.ChartRendering.Features.ChartRendering
{
    // AMD (AMF) and Intel (QSV) quality-targeted rate control: QVBR when there is a bitrate cap, ICQ
    // without one. Neither is verified on real AMD/Intel hardware, and Intel's QVBR only exists from
    // 6th-gen graphics (Skylake) on. A 4th-gen HD 4400 accepted it at start-up, then died after a few
    // hundred to a few thousand frames with "[h264_qsv] Invalid FrameType:0" (1.1.2 diagnostics).
    //
    // So for AMF/QSV:
    // - The player picks "auto", "quality" (QVBR/ICQ) or "vbr" (plain average bitrate + cap).
    // - "auto" uses VBR on Intel graphics older than 6th gen (by name; unknown Intel names count as
    //   old; a non-Intel render GPU on a hybrid laptop tells nothing and keeps the quality mode)
    //   and after the quality mode has failed on this graphics card; otherwise the quality mode.
    // - When the hardware encoder dies mid-render, the failure is remembered for this graphics card:
    //   quality mode -> the next render uses VBR; VBR -> the encoder is skipped and the CPU is used.
    //   The player sees why in the error and on the settings page. "Re-detect encoders" clears it
    //   (for example after a driver update; Unity does not expose the driver version).
    // NVENC is verified and keeps its own modes.
    internal static class ChartRenderHardwareFallback
    {
        public const string ModeAuto = "auto";
        public const string ModeQuality = "quality";
        public const string ModeVbr = "vbr";
        // Not a setting: the render used CBR or a manual bitrate, where the rate mode does not apply.
        public const string ModeBitrate = "bitrate";

        private const int MaxEntries = 32;
        private static readonly object Sync = new object();
        private static string gpuKey = string.Empty;
        private static string gpuName = string.Empty;
        private static bool gpuIsIntel;

        public static string NormalizeMode(string? value)
        {
            string v = (value ?? string.Empty).Trim().ToLowerInvariant();
            return v == ModeQuality || v == ModeVbr ? v : ModeAuto;
        }

        // Main thread (SystemInfo). Call once at load.
        public static void Initialize()
        {
            lock (Sync)
            {
                gpuName = SystemInfo.graphicsDeviceName ?? string.Empty;
                string vendor = SystemInfo.graphicsDeviceVendor ?? string.Empty;
                gpuKey = vendor + "/" + gpuName;
                gpuIsIntel = vendor.IndexOf("intel", StringComparison.OrdinalIgnoreCase) >= 0
                    || gpuName.IndexOf("intel", StringComparison.OrdinalIgnoreCase) >= 0;
            }
        }

        public static bool AppliesTo(string encoder)
        {
            return encoder.EndsWith("_qsv", StringComparison.Ordinal) || encoder.EndsWith("_amf", StringComparison.Ordinal);
        }

        // Intel graphics generations with QVBR: 6th gen and later. Names from Skylake on are
        // "HD Graphics 5xx/6xx" (three digits), "UHD", "Iris Plus/Pro 5xx/6xx", "Iris Xe" and "Arc".
        // Older ones are four digits (HD 4400, HD 5500, Iris Pro 5200), HD 2000-4000, or a generic
        // "HD Graphics" / "HD Graphics Family". Anything not recognised counts as older.
        public static bool IsIntelBeforeQvbr(string name)
        {
            string n = (name ?? string.Empty).ToLowerInvariant().Replace("(r)", string.Empty).Replace("(tm)", string.Empty);
            // "Iris Plus" only exists from 7th gen on.
            if (n.Contains("uhd") || n.Contains("iris xe") || n.Contains("iris plus") || n.Contains("arc") || n.Contains("xe graphics"))
            {
                return false;
            }

            Match m = Regex.Match(n, @"(?:hd|iris(?: plus| pro)?)\s*(?:graphics\s*)?(\d{3,4})\b");
            if (m.Success)
            {
                string digits = m.Groups[1].Value;
                return !(digits.Length == 3 && (digits[0] == '5' || digits[0] == '6'));
            }

            return true;
        }

        // Unity only reports the graphics card it renders on. On a laptop with an NVIDIA/AMD card
        // plus an Intel iGPU that is the discrete card, which says nothing about the iGPU QSV uses;
        // then the quality mode is kept and a mid-render failure still steps down via RecordFailure.
        public static bool IsOldIntelGpu()
        {
            lock (Sync)
            {
                return gpuIsIntel && IsIntelBeforeQvbr(gpuName);
            }
        }

        // Which mode an AMF/QSV encoder should use for this render.
        public static string ResolveMode(string encoder, string requested)
        {
            string mode = NormalizeMode(requested);
            if (mode != ModeAuto)
            {
                return mode;
            }

            if (HasFailed(encoder, ModeQuality))
            {
                return ModeVbr;
            }

            if (encoder.EndsWith("_qsv", StringComparison.Ordinal) && IsOldIntelGpu())
            {
                return ModeVbr;
            }

            return ModeQuality;
        }

        // The encoder failed even with plain VBR on this graphics card: skip it (CPU is used).
        public static bool IsEncoderBlocked(string encoder)
        {
            return AppliesTo(encoder) && HasFailed(encoder, ModeVbr);
        }

        public static bool HasFailed(string encoder, string mode)
        {
            string entry = Entry(encoder, mode);
            lock (Sync)
            {
                return Entries().Contains(entry);
            }
        }

        // Any thread. Returns the explanation for the player.
        public static string RecordFailure(string encoder, string mode)
        {
            if (mode == ModeBitrate)
            {
                // CBR (QSV adds -low_delay_brc, which old Intel runtimes lack) or a manual bitrate is
                // a choice the player made for this render. Blocking the encoder would also take it
                // away from the tier's plain-VBR path, which may work fine, so only explain.
                ChartRenderDiagnostics.Log("HW_ENCODER_FAILED encoder=" + encoder + " mode=bitrate gpu=" + GpuName + " next=unchanged.");
                return "显卡编码（" + encoder + "）在恒定比特率或手动码率下中途出错。可以在「详细编码设置」关掉恒定比特率、把码率改回自动，或把编码器改为 CPU 后重新渲染。";
            }

            lock (Sync)
            {
                List<string> entries = Entries();
                string entry = Entry(encoder, mode);
                if (!entries.Contains(entry))
                {
                    entries.Add(entry);
                    while (entries.Count > MaxEntries)
                    {
                        entries.RemoveAt(0);
                    }

                    Save(entries);
                }
            }

            ChartRenderDiagnostics.Log("HW_ENCODER_FAILED encoder=" + encoder + " mode=" + mode + " gpu=" + GpuName
                + (mode == ModeQuality ? " next=vbr." : " next=cpu."));
            return mode == ModeQuality
                ? "显卡编码（" + encoder + "）的“按画质”模式在这台电脑上中途出错，下次渲染会自动改用“普通码率”模式，请重新渲染。"
                : "显卡编码（" + encoder + "）在这台电脑上中途出错，下次渲染会改用 CPU 编码，请重新渲染。CPU 编码会比较慢，风扇也会更响。";
        }

        public static void Clear()
        {
            lock (Sync)
            {
                Save(new List<string>());
            }
        }

        public static string GpuName
        {
            get
            {
                lock (Sync)
                {
                    return gpuName;
                }
            }
        }

        public static Dictionary<string, object> BuildState()
        {
            List<object> qualityFailed = new List<object>();
            List<object> blocked = new List<object>();
            string prefix;
            List<string> entries;
            lock (Sync)
            {
                prefix = gpuKey + "|";
                entries = Entries();
            }

            foreach (string entry in entries)
            {
                if (!entry.StartsWith(prefix, StringComparison.Ordinal))
                {
                    continue;
                }

                string[] parts = entry.Substring(prefix.Length).Split('|');
                if (parts.Length != 2)
                {
                    continue;
                }

                (parts[1] == ModeQuality ? qualityFailed : blocked).Add(parts[0]);
            }

            return new Dictionary<string, object>
            {
                ["intelBeforeQvbr"] = IsOldIntelGpu(),
                ["qualityFailed"] = qualityFailed,
                ["blocked"] = blocked,
            };
        }

        private static string Entry(string encoder, string mode)
        {
            lock (Sync)
            {
                return gpuKey + "|" + encoder + "|" + mode;
            }
        }

        // Caller holds Sync.
        private static List<string> Entries()
        {
            List<string> list = new List<string>();
            string raw = Main.Settings?.ChartRenderHardwareFailures ?? string.Empty;
            foreach (string line in raw.Split('\n'))
            {
                string t = line.Trim();
                if (t.Length > 0 && !list.Contains(t))
                {
                    list.Add(t);
                }
            }

            return list;
        }

        // Caller holds Sync. Failures are recorded from the render session on the main thread and
        // saved right away; Clear runs on a Web UI thread, whose caller saves the settings itself.
        private static void Save(List<string> entries)
        {
            if (Main.Settings == null)
            {
                return;
            }

            Main.Settings.ChartRenderHardwareFailures = string.Join("\n", entries.ToArray());
            if (Main.Mod != null && System.Threading.Thread.CurrentThread.ManagedThreadId == Main.UnityThreadId)
            {
                try
                {
                    Main.Settings.Save(Main.Mod);
                }
                catch (Exception ex)
                {
                    Main.Log("Failed to save hardware encoder failures: " + ex.Message);
                }
            }
        }
    }
}

using System;

namespace ADOFAI.EditorTweaks.ChartRendering.Features.ChartRendering
{
    // Song time for each simulation step of a render.
    //
    // Offline audio arrives in whole DSP buffers, so the captured audio length moves in uneven steps
    // (48 kHz, 256 samples, 60 FPS: 16 ms, 16 ms, ... 21.3 ms). Up to 1.1.4 the song position was
    // read from that length. The planets follow the song position while the camera follows
    // Time.deltaTime, so the planets sped up and slowed down against the picture several times a
    // second. The song now advances by exactly 1 / fps per frame.
    //
    // The captured audio is still the reference for sync: in a healthy render it stays within one
    // buffer of the frame time. When it is further away, samples were lost or came late, and the
    // clock is moved back onto the audio. It never runs backwards; it waits for the audio instead.
    //
    // Free of Unity calls so scripts/Test-FrameClock.ps1 can run it outside the game.
    internal sealed class ChartRenderFrameClock
    {
        // A fixed integer stride avoids alternating short and long capture intervals.
        public static int AlignSimulationFps(int outputFps, int requested)
        {
            int output = Math.Max(1, Math.Min(240, outputFps));
            int steps = Math.Max(2, Math.Min(960 / output, Math.Max(0, requested) / output));
            return steps * output;
        }

        private const double ToleranceBuffers = 1.5;

        private readonly double framesPerSecond;
        private readonly double toleranceSeconds;
        private double offsetSeconds;
        private double lastSeconds;

        public ChartRenderFrameClock(int framesPerSecond, double bufferSeconds)
        {
            this.framesPerSecond = Math.Max(1, framesPerSecond);
            toleranceSeconds = Math.Max(0.001, bufferSeconds * ToleranceBuffers);
        }

        // Frames on which the clock had to be moved onto the captured audio.
        public int ResyncCount { get; private set; }

        public double GetSeconds(int frameIndex, double capturedAudioSeconds)
        {
            double frameSeconds = frameIndex / framesPerSecond;
            double seconds = frameSeconds + offsetSeconds;
            if (Math.Abs(capturedAudioSeconds - seconds) > toleranceSeconds)
            {
                offsetSeconds = capturedAudioSeconds - frameSeconds;
                seconds = capturedAudioSeconds;
                ResyncCount++;
            }

            lastSeconds = Math.Max(lastSeconds, seconds);
            return lastSeconds;
        }
    }
}

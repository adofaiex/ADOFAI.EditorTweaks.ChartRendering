using System;
using System.Collections.Generic;
using System.Threading;

namespace ADOFAI.EditorTweaks.ChartRendering.Features.ChartRendering
{
    internal sealed class ChartRenderFramePipeline
    {
        private readonly Queue<QueuedFrameOutput> pendingFrames = new Queue<QueuedFrameOutput>();
        private readonly Queue<byte[]> frameBufferPool = new Queue<byte[]>();
        private readonly object frameBufferPoolLock = new object();
        private readonly int frameByteLength;
        private readonly int maxPendingGpuFrames;
        private byte[]? lastFrameBytes;
        private bool lastFrameWritten;
        private int pendingGpuFrames;

        public ChartRenderFramePipeline(ChartRenderMemoryBudget budget)
        {
            frameByteLength = (int)Math.Max(1L, Math.Min(int.MaxValue, budget.FrameBytes));
            maxPendingGpuFrames = Math.Max(1, budget.MaxPendingGpuFrames);
        }

        public int PendingCount => pendingFrames.Count;

        public int WrittenFrames { get; private set; }

        public int DuplicateFrames { get; private set; }

        public void Reset()
        {
            pendingFrames.Clear();
            pendingGpuFrames = 0;
            lock (frameBufferPoolLock)
            {
                lastFrameBytes = null;
                lastFrameWritten = false;
            }

            WrittenFrames = 0;
            DuplicateFrames = 0;
        }

        public void RequestFrame(IChartFrameCapture frameCapture, int index)
        {
            ChartPendingFrame? frame = frameCapture.RequestFrame(index);
            if (frame == null)
            {
                // The capture has no camera to read (scene transition). Reuse the previous frame so
                // the video stays in sync instead of writing a stale readback silently.
                pendingFrames.Enqueue(QueuedFrameOutput.Repeat(index));
                return;
            }

            pendingFrames.Enqueue(QueuedFrameOutput.Capture(frame));
            pendingGpuFrames++;
        }

        public void RepeatLastFrame(int index)
        {
            pendingFrames.Enqueue(QueuedFrameOutput.Repeat(index));
        }

        public void DrainReadyFrames(FfmpegEncoder encoder, Func<bool> isCancelRequested)
        {
            while (pendingFrames.Count > 0)
            {
                QueuedFrameOutput output = pendingFrames.Peek();
                if (!output.Done)
                {
                    return;
                }

                pendingFrames.Dequeue();
                if (output.PendingFrame != null)
                {
                    pendingGpuFrames = Math.Max(0, pendingGpuFrames - 1);
                    WriteCapturedFrame(output.PendingFrame, encoder, isCancelRequested);
                }
                else
                {
                    WriteRepeatedFrame(output.Index, encoder, isCancelRequested);
                }
            }
        }

        public void WaitForPendingSlot(FfmpegEncoder encoder, Func<bool> isCancelRequested)
        {
            while (pendingGpuFrames >= maxPendingGpuFrames && !isCancelRequested())
            {
                int before = pendingGpuFrames;
                DrainReadyFrames(encoder, isCancelRequested);
                if (pendingGpuFrames < maxPendingGpuFrames)
                {
                    return;
                }

                if (pendingGpuFrames == before)
                {
                    Thread.Sleep(1);
                }
            }
        }

        public void Clear()
        {
            pendingFrames.Clear();
            pendingGpuFrames = 0;
        }

        // Finishes already issued AsyncGPUReadback requests before the capture texture is released.
        // Runs on the main thread, where request.done does not advance without a new Unity frame, so
        // this uses WaitForCompletion instead of polling. Returns false when it took longer than
        // timeoutMilliseconds (only used for logging) or a request could not be completed.
        public bool WaitForPendingGpuFrames(int timeoutMilliseconds)
        {
            System.Diagnostics.Stopwatch watch = System.Diagnostics.Stopwatch.StartNew();
            bool ok = true;
            foreach (QueuedFrameOutput output in pendingFrames)
            {
                if (output.PendingFrame == null || output.PendingFrame.Done)
                {
                    continue;
                }

                try
                {
                    output.PendingFrame.WaitForCompletion();
                }
                catch (Exception exception)
                {
                    ok = false;
                    ChartRenderDiagnostics.Log("WaitForCompletion failed for frame " + output.PendingFrame.Index + ": " + exception.Message);
                }
            }

            return ok && watch.ElapsedMilliseconds <= timeoutMilliseconds;
        }

        private void WriteCapturedFrame(ChartPendingFrame pending, FfmpegEncoder encoder, Func<bool> isCancelRequested)
        {
            byte[] buffer = RentFrameBuffer();
            try
            {
                pending.Complete(buffer);
                KeepAsLastFrame(buffer);
                encoder.WriteFrame(buffer, pending.ByteLength, pending.RepeatCount, ReturnFrameBuffer, isCancelRequested);
                buffer = null!;
            }
            finally
            {
                if (buffer != null)
                {
                    ReturnFrameBuffer(buffer);
                }
            }

            WrittenFrames += pending.RepeatCount;
            DuplicateFrames += Math.Max(0, pending.RepeatCount - 1);
        }

        private void WriteRepeatedFrame(int index, FfmpegEncoder encoder, Func<bool> isCancelRequested)
        {
            if (lastFrameBytes == null)
            {
                throw new InvalidOperationException("Cannot repeat chart render frame " + index + " before a frame has been captured.");
            }

            byte[] buffer = RentFrameBuffer();
            try
            {
                Buffer.BlockCopy(lastFrameBytes, 0, buffer, 0, frameByteLength);
                encoder.WriteFrame(buffer, frameByteLength, 1, ReturnFrameBuffer, isCancelRequested);
                buffer = null!;
            }
            finally
            {
                if (buffer != null)
                {
                    ReturnFrameBuffer(buffer);
                }
            }

            WrittenFrames++;
        }

        // The newest captured buffer doubles as the source for repeated frames, instead of copying
        // every frame (about 32 MB per 4K frame on the main thread) for repeats that charts rarely
        // need. It only goes back to the pool once the writer is done and a newer frame replaced it.
        private void KeepAsLastFrame(byte[] buffer)
        {
            lock (frameBufferPoolLock)
            {
                if (lastFrameBytes != null && lastFrameWritten)
                {
                    frameBufferPool.Enqueue(lastFrameBytes);
                }

                lastFrameBytes = buffer;
                lastFrameWritten = false;
            }
        }

        private byte[] RentFrameBuffer()
        {
            lock (frameBufferPoolLock)
            {
                if (frameBufferPool.Count > 0)
                {
                    return frameBufferPool.Dequeue();
                }
            }

            return new byte[frameByteLength];
        }

        private void ReturnFrameBuffer(byte[] buffer)
        {
            if (buffer.Length < frameByteLength)
            {
                return;
            }

            lock (frameBufferPoolLock)
            {
                // The writer finished with the buffer kept for repeats: mark it, but keep it out of
                // the pool until KeepAsLastFrame replaces it.
                if (ReferenceEquals(buffer, lastFrameBytes))
                {
                    lastFrameWritten = true;
                    return;
                }

                frameBufferPool.Enqueue(buffer);
            }
        }

        private sealed class QueuedFrameOutput
        {
            private QueuedFrameOutput(ChartPendingFrame? pendingFrame, int index)
            {
                PendingFrame = pendingFrame;
                Index = index;
            }

            public ChartPendingFrame? PendingFrame { get; }

            public int Index { get; }

            public bool Done => PendingFrame == null || PendingFrame.Done;

            public static QueuedFrameOutput Capture(ChartPendingFrame pendingFrame)
            {
                return new QueuedFrameOutput(pendingFrame, pendingFrame.Index);
            }

            public static QueuedFrameOutput Repeat(int index)
            {
                return new QueuedFrameOutput(null, index);
            }
        }
    }
}

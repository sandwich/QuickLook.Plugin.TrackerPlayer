using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace QuickLook.Plugin.TrackerPlayer
{
    /// <summary>Minimal streaming waveOut player that pulls PCM from a Renderer.</summary>
    public sealed class WaveOutPlayer : IDisposable
    {
        [StructLayout(LayoutKind.Sequential)]
        struct WaveFormatEx
        {
            public ushort wFormatTag, nChannels;
            public uint nSamplesPerSec, nAvgBytesPerSec;
            public ushort nBlockAlign, wBitsPerSample, cbSize;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct WaveHdr
        {
            public IntPtr lpData;
            public uint dwBufferLength, dwBytesRecorded;
            public IntPtr dwUser;
            public uint dwFlags, dwLoops;
            public IntPtr lpNext, reserved;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct MmTime
        {
            public uint wType;
            public uint u;
            public uint pad;
        }

        [DllImport("winmm.dll")] static extern int waveOutOpen(out IntPtr h, int dev, ref WaveFormatEx fmt, IntPtr cb, IntPtr inst, int flags);
        [DllImport("winmm.dll")] static extern int waveOutPrepareHeader(IntPtr h, IntPtr hdr, int size);
        [DllImport("winmm.dll")] static extern int waveOutUnprepareHeader(IntPtr h, IntPtr hdr, int size);
        [DllImport("winmm.dll")] static extern int waveOutWrite(IntPtr h, IntPtr hdr, int size);
        [DllImport("winmm.dll")] static extern int waveOutReset(IntPtr h);
        [DllImport("winmm.dll")] static extern int waveOutPause(IntPtr h);
        [DllImport("winmm.dll")] static extern int waveOutRestart(IntPtr h);
        [DllImport("winmm.dll")] static extern int waveOutClose(IntPtr h);
        [DllImport("winmm.dll")] static extern int waveOutGetPosition(IntPtr h, ref MmTime t, int size);

        const int WAVE_MAPPER = -1, CALLBACK_EVENT = 0x50000, WHDR_DONE = 1, TIME_SAMPLES = 2;
        const int BufferCount = 4, BufferFrames = 4096;

        readonly Renderer src;
        readonly IntPtr hwo;
        readonly IntPtr[] hdrs = new IntPtr[BufferCount];
        readonly IntPtr[] bufs = new IntPtr[BufferCount];
        readonly bool[] queued = new bool[BufferCount];
        readonly AutoResetEvent evt = new AutoResetEvent(false);
        readonly short[] scratch = new short[BufferFrames * 2];
        readonly object sync = new object();
        readonly Thread thread;
        readonly int hdrSize = Marshal.SizeOf(typeof(WaveHdr));
        readonly int flagsOffset = (int)Marshal.OffsetOf(typeof(WaveHdr), "dwFlags");

        volatile bool quit, paused;
        int feedFrame;     // next frame to queue
        int baseFrame;     // frame at which waveOut position counter was last reset

        public bool Loop { get; set; }
        public bool Paused => paused;
        public bool Finished { get; private set; }

        public WaveOutPlayer(Renderer renderer)
        {
            src = renderer;
            var fmt = new WaveFormatEx
            {
                wFormatTag = 1, nChannels = 2, nSamplesPerSec = Renderer.Rate, wBitsPerSample = 16,
                nBlockAlign = 4, nAvgBytesPerSec = Renderer.Rate * 4,
            };
            int r = waveOutOpen(out hwo, WAVE_MAPPER, ref fmt, evt.SafeWaitHandle.DangerousGetHandle(), IntPtr.Zero, CALLBACK_EVENT);
            if (r != 0) { evt.Dispose(); throw new InvalidOperationException("waveOutOpen failed: " + r); }
            try
            {
                for (int i = 0; i < BufferCount; i++)
                {
                    bufs[i] = Marshal.AllocHGlobal(BufferFrames * 4);
                    hdrs[i] = Marshal.AllocHGlobal(hdrSize);
                    var h = new WaveHdr { lpData = bufs[i], dwBufferLength = BufferFrames * 4 };
                    Marshal.StructureToPtr(h, hdrs[i], false);
                    waveOutPrepareHeader(hwo, hdrs[i], hdrSize);
                }
            }
            catch
            {
                Dispose();
                throw;
            }
            thread = new Thread(Pump) { IsBackground = true, Name = "TrackerPlayer audio" };
            thread.Start();
        }

        public int PlayedFrame
        {
            get
            {
                lock (sync)
                {
                    var t = new MmTime { wType = TIME_SAMPLES };
                    waveOutGetPosition(hwo, ref t, Marshal.SizeOf(typeof(MmTime)));
                    int f = baseFrame + (int)t.u;
                    int total = src.Done ? src.FramesAvailable : int.MaxValue;
                    if (Loop && src.Done && total > 0) f %= total;
                    return Math.Min(f, Math.Max(0, total));
                }
            }
        }

        public void Pause() { lock (sync) { paused = true; waveOutPause(hwo); } }

        public void Resume()
        {
            lock (sync)
            {
                if (Finished) { SeekLocked(0); Finished = false; }
                paused = false;
                waveOutRestart(hwo);
            }
            evt.Set();
        }

        public void Seek(int frame) { lock (sync) SeekLocked(frame); evt.Set(); }

        void SeekLocked(int frame)
        {
            waveOutReset(hwo);   // marks all buffers done, resets position counter
            for (int i = 0; i < BufferCount; i++) queued[i] = false;
            frame = Math.Max(0, Math.Min(frame, src.FramesAvailable));
            feedFrame = baseFrame = frame;
            Finished = false;
            if (paused) waveOutPause(hwo);
        }

        void Pump()
        {
            while (!quit)
            {
                evt.WaitOne(20);
                if (quit) break;
                lock (sync)
                {
                    for (int i = 0; i < BufferCount; i++)
                        if (queued[i] && (Marshal.ReadInt32(hdrs[i], flagsOffset) & WHDR_DONE) != 0) queued[i] = false;

                    for (int i = 0; i < BufferCount; i++)
                    {
                        if (queued[i]) continue;
                        int n = src.Read(feedFrame, scratch, BufferFrames);
                        feedFrame += n;
                        if (n < BufferFrames && src.Done && Loop && src.FramesAvailable > 0)
                        {
                            // Wrap to the start. The waveOut sample counter keeps running, and
                            // PlayedFrame takes it modulo the song length.
                            feedFrame = 0;
                            int m2 = src.Read(0, tail, BufferFrames - n);
                            Array.Copy(tail, 0, scratch, n * 2, m2 * 2);
                            feedFrame = m2;
                            n += m2;
                        }
                        if (n == 0) break;   // still rendering, or the song has ended
                        Marshal.Copy(scratch, 0, bufs[i], n * 2);
                        Marshal.WriteInt32(hdrs[i], lengthOffset, n * 4);
                        waveOutWrite(hwo, hdrs[i], hdrSize);
                        queued[i] = true;
                    }

                    bool anyQueued = false;
                    for (int i = 0; i < BufferCount; i++) anyQueued |= queued[i];
                    if (!anyQueued && src.Done && feedFrame >= src.FramesAvailable && !Finished && !paused)
                    {
                        Finished = true;
                        paused = true;
                    }
                }
            }
        }

        readonly short[] tail = new short[BufferFrames * 2];
        readonly int lengthOffset = (int)Marshal.OffsetOf(typeof(WaveHdr), "dwBufferLength");

        public void Dispose()
        {
            quit = true;
            evt.Set();
            thread?.Join();
            lock (sync)
            {
                if (hwo != IntPtr.Zero) waveOutReset(hwo);
                for (int i = 0; i < BufferCount; i++)
                {
                    if (hdrs[i] != IntPtr.Zero)
                    {
                        if (hwo != IntPtr.Zero) waveOutUnprepareHeader(hwo, hdrs[i], hdrSize);
                        Marshal.FreeHGlobal(hdrs[i]);
                        hdrs[i] = IntPtr.Zero;
                    }
                    if (bufs[i] != IntPtr.Zero)
                    {
                        Marshal.FreeHGlobal(bufs[i]);
                        bufs[i] = IntPtr.Zero;
                    }
                }
                if (hwo != IntPtr.Zero) waveOutClose(hwo);
            }
            evt.Dispose();
        }
    }
}

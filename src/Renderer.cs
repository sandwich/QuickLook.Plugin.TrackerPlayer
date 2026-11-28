using System;
using System.Collections.Generic;
using System.Threading;

namespace QuickLook.Plugin.TrackerPlayer
{
    public struct PositionMark
    {
        public int Frame, OrderIndex, Pattern, Row;
    }

    public struct SubSong
    {
        public int StartOrder, StartPattern;
    }

    /// <summary>
    /// Renders a module to 16-bit stereo PCM into fixed-size chunks so the audio thread can
    /// read while rendering continues.
    /// </summary>
    public sealed class Renderer
    {
        public const int Rate = 44100;
        public const int ChunkShift = 16, ChunkFrames = 1 << ChunkShift;
        public const int MaxSeconds = 20 * 60;
        const int MaxChunks = (MaxSeconds * Rate >> ChunkShift) + 2;
        const int MaxVoices = 128;

        readonly Module m;
        readonly int startOrder;
        readonly short[][] chunks = new short[MaxChunks][];
        volatile int framesAvailable;
        volatile bool done;
        readonly List<PositionMark> marks = new List<PositionMark>();
        readonly object markLock = new object();

        public Renderer(Module module, int startOrder = 0) { m = module; this.startOrder = startOrder; }

        public int FramesAvailable => framesAvailable;
        public bool Done => done;

        public int Read(int frame, short[] dst, int dstFrames)
        {
            int avail = framesAvailable, n = 0;
            while (n < dstFrames && frame < avail)
            {
                var ch = chunks[frame >> ChunkShift];
                int off = frame & (ChunkFrames - 1);
                int take = Math.Min(Math.Min(dstFrames - n, ChunkFrames - off), avail - frame);
                Array.Copy(ch, off * 2, dst, n * 2, take * 2);
                n += take; frame += take;
            }
            return n;
        }

        public PositionMark MarkAt(int frame)
        {
            lock (markLock)
            {
                if (marks.Count == 0) return new PositionMark();
                int lo = 0, hi = marks.Count - 1;
                while (lo < hi)
                {
                    int mid = (lo + hi + 1) / 2;
                    if (marks[mid].Frame <= frame) lo = mid; else hi = mid - 1;
                }
                return marks[lo];
            }
        }

        // ================================================================ state

        sealed class Voice
        {
            public Sample Smp;
            public Instrument Ins;
            public double Pos;
            public bool Reverse, Active, Dead, KeyOn = true, Fading;
            public int Fade = 65536;
            public int VolEnvTick, PanEnvTick, PitchEnvTick;
            public bool VolEnvOn = true, PanEnvOn = true, PitchEnvOn = true;
            public int AutoVibPos, AutoVibTicks;
            public int Nna, Note;
            // inputs from the owning channel (frozen once the voice goes to the background)
            public double Period, BaseFreq;
            public int Vol, Pan = 128, ChanVol = 64;
            // per-tick outputs
            public double Step;
            public float TL, TR, GainL, GainR;
        }

        sealed class Chan
        {
            public Voice V;
            public Sample Smp;
            public Instrument Ins;
            public double Period, Target, BaseFreq = 8363;
            public int Vol, Pan, ChanVol = 64, Finetune, Note;
            public int TonePortaSpeed, VibSpeed, VibDepth, VibPos, VibWave, TremSpeed, TremDepth, TremPos, TremWave;
            public int PbrSpeed, PbrDepth, PbrPos, PbrWave;
            public int OffsetMem, HighOffset, RetrigCount, TremorCount, LoopRow, LoopCount;
            public bool FineVib, VolColVib;
            public readonly int[] Mem = new int[20];
            public Cell Cell;
            public Fx Fx;
            public int Prm;
            public double OutPeriod;
            public int OutVol, OutPan;
        }

        int speed, tempo, globalVol;
        Chan[] ch;
        readonly List<Voice> voices = new List<Voice>();
        int tick;

        static readonly int[] S3mFinetune = { 7895, 7941, 7985, 8046, 8107, 8169, 8232, 8280, 8363, 8413, 8463, 8529, 8581, 8651, 8723, 8757 };
        static readonly int[] Sine = BuildSine();
        readonly Random rng = new Random(1234);

        static int[] BuildSine()
        {
            var t = new int[64];
            for (int i = 0; i < 64; i++) t[i] = (int)Math.Round(255 * Math.Sin(Math.PI * i / 32));
            return t;
        }

        int Wave(int wave, int pos)
        {
            pos &= 63;
            switch (wave)
            {
                case 1: return 255 - pos * 8;             // ramp down
                case 2: return pos < 32 ? 255 : -255;     // square
                case 3: return rng.Next(-255, 256);       // random
                case 4: return pos * 8 - 255;             // ramp up
                default: return Sine[pos];
            }
        }

        // ================================================================ pitch

        double NotePeriod(Chan c, int note)
        {
            if (m.LinearSlides) return (48 - note) * 64.0;
            double basePeriod = 16.0 * Module.PeriodTable[note % 12] / (1 << (note / 12));
            if (m.AmigaClock) return basePeriod * Math.Pow(2, -c.Finetune / 96.0);
            return basePeriod * 8363.0 / c.BaseFreq;
        }

        double ShiftSemis(double period, double semis)
            => m.LinearSlides ? period - semis * 64 : period * Math.Pow(2, -semis / 12);

        double Frequency(double period, double baseFreq)
        {
            if (m.LinearSlides) return baseFreq * Math.Pow(2, -period / 768.0);
            if (period <= 0) return 0;
            return (m.AmigaClock ? 14187580.0 : 14317056.0) / period;
        }

        double ClampPeriod(double p) => m.LinearSlides ? Math.Max(-6000, Math.Min(p, 8000)) : Math.Max(56, Math.Min(p, 1 << 18));

        // ================================================================ main loop

        public static List<SubSong> FindSubSongs(Module m)
        {
            var result = new List<SubSong>();
            var visited = new HashSet<long>();
            int nch = m.Channels;
            var loopRow = new int[nch];
            var loopCount = new int[nch];

            for (int start = 0; start < m.Orders.Count; start++)
            {
                int startPat = m.Orders[start];
                if (startPat < 0 || startPat >= m.Patterns.Count) continue;
                if (visited.Contains(((long)start << 16) | 0)) continue;

                Array.Clear(loopRow, 0, nch);
                Array.Clear(loopCount, 0, nch);
                int order = start, row = 0;
                bool hasNote = false;
                int steps = 0;

                while (order < m.Orders.Count && steps++ < 100000)
                {
                    int patIndex = m.Orders[order];
                    if (patIndex == -2) break;
                    if (patIndex < 0 || patIndex >= m.Patterns.Count) { order++; row = 0; continue; }
                    var pat = m.Patterns[patIndex];
                    if (row >= pat.Rows) row = 0;

                    long key = ((long)order << 16) | (uint)row;
                    if (!visited.Add(key)) break;

                    int jumpOrder = -1, breakRow = -1, loopTarget = 0;
                    bool loopJump = false;

                    for (int c = 0; c < nch; c++)
                    {
                        var cell = pat.Cells[row * nch + c];
                        if (cell.Note >= 1 && cell.Note <= 120) hasNote = true;
                        switch (cell.Effect)
                        {
                            case Fx.Jump: jumpOrder = cell.Param; break;
                            case Fx.Break: breakRow = cell.Param; break;
                            case Fx.PatternLoop:
                                int p = cell.Param;
                                if (p == 0) loopRow[c] = row;
                                else if (loopCount[c] == 0) { loopCount[c] = p; loopJump = true; loopTarget = loopRow[c]; }
                                else if (--loopCount[c] > 0) { loopJump = true; loopTarget = loopRow[c]; }
                                break;
                        }
                    }

                    if (jumpOrder >= 0 || breakRow >= 0)
                    {
                        order = jumpOrder >= 0 ? jumpOrder : order + 1;
                        row = breakRow >= 0 ? breakRow : 0;
                        Array.Clear(loopRow, 0, nch);
                        Array.Clear(loopCount, 0, nch);
                    }
                    else if (loopJump)
                    {
                        for (int r = loopTarget; r <= row; r++) visited.Remove(((long)order << 16) | (uint)r);
                        row = loopTarget;
                    }
                    else if (++row >= pat.Rows)
                    {
                        row = 0; order++;
                        Array.Clear(loopRow, 0, nch);
                        Array.Clear(loopCount, 0, nch);
                    }

                    while (order < m.Orders.Count && m.Orders[order] == -1) order++;
                    if (order < m.Orders.Count && m.Orders[order] == -2) break;
                }

                if (hasNote || result.Count == 0)
                    result.Add(new SubSong { StartOrder = start, StartPattern = startPat });
            }

            return result;
        }

        public void Run(CancellationToken token)
        {
            try { RunCore(token); }
            catch (Exception) { /* keep what was rendered */ }
            finally { done = true; }
        }

        void RunCore(CancellationToken token)
        {
            speed = m.InitialSpeed; tempo = m.InitialTempo; globalVol = m.GlobalVolume;
            int nch = m.Channels;
            ch = new Chan[nch];
            for (int i = 0; i < nch; i++) ch[i] = new Chan { Pan = m.Pan[i], ChanVol = m.ChannelVolume[i] };

            var visited = new HashSet<long>();
            int order = Math.Max(0, startOrder), row = 0;
            while (order < m.Orders.Count && m.Orders[order] == -1) order++;
            int frame = 0, maxFrames = MaxSeconds * Rate;
            double tickRemainder = 0;
            float masterGain = (float)(1.2 / Math.Sqrt(Math.Max(4, nch)) * m.MixGain);
            var mixL = new float[8192];
            var mixR = new float[8192];

            while (order < m.Orders.Count && m.Orders[order] != -2 && frame < maxFrames && !token.IsCancellationRequested)
            {
                int patIndex = m.Orders[order];
                if (patIndex >= m.Patterns.Count) { order++; row = 0; continue; }
                var pat = m.Patterns[patIndex];
                if (row >= pat.Rows) row = 0;
                if (row == 0 && pat.InitialSpeed > 0) speed = pat.InitialSpeed;

                visited.Add(((long)order << 16) | (uint)row);
                lock (markLock) marks.Add(new PositionMark { Frame = frame, OrderIndex = order, Pattern = patIndex, Row = row });

                var flow = new Flow { JumpOrder = -1, BreakRow = -1 };

                for (int c = 0; c < nch; c++)
                {
                    var cc = ch[c];
                    cc.Cell = pat.Cells[row * nch + c];
                    cc.Fx = cc.Cell.Effect;
                    cc.Prm = cc.Cell.Param;
                    int g = MemGroup(cc.Fx);
                    if (g >= 0) { if (cc.Prm == 0) cc.Prm = cc.Mem[g]; else cc.Mem[g] = cc.Prm; }
                    cc.VolColVib = false;
                    if (!(cc.Fx == Fx.NoteDelay && cc.Prm > 0))
                    {
                        TriggerNote(c, cc);
                        VolColTick0(cc);
                    }
                    TickZero(cc, ref flow, row, c);
                }

                int rowTicks = speed * (flow.PatDelay + 1) + flow.FineDelay;
                for (tick = 0; tick < rowTicks; tick++)
                {
                    if (tick > 0)
                        for (int c = 0; c < nch; c++) TickN(c, ch[c]);
                    for (int c = 0; c < nch; c++) ComputeOutput(ch[c]);

                    double spt = Rate * 2.5 / Math.Max(32, tempo) + tickRemainder;
                    int n = (int)spt;
                    tickRemainder = spt - n;
                    if (n > mixL.Length) { mixL = new float[n]; mixR = new float[n]; }
                    Array.Clear(mixL, 0, n); Array.Clear(mixR, 0, n);
                    for (int vi = 0; vi < voices.Count; vi++)
                    {
                        var v = voices[vi];
                        UpdateVoice(v);
                        MixVoice(v, mixL, mixR, n);
                    }
                    voices.RemoveAll(v => v.Dead);
                    Emit(ref frame, mixL, mixR, n, masterGain * globalVol / 128f);
                    if (frame >= maxFrames) break;
                }

                // ---- advance
                if (flow.JumpOrder >= 0 || flow.BreakRow >= 0)
                {
                    order = flow.JumpOrder >= 0 ? flow.JumpOrder : order + 1;
                    row = flow.BreakRow >= 0 ? flow.BreakRow : 0;
                    foreach (var cc in ch) { cc.LoopRow = 0; cc.LoopCount = 0; }
                }
                else if (flow.LoopJump)
                {
                    for (int r = flow.LoopTarget; r <= row; r++) visited.Remove(((long)order << 16) | (uint)r);
                    row = flow.LoopTarget;
                }
                else if (++row >= pat.Rows)
                {
                    row = 0; order++;
                    foreach (var cc in ch) { cc.LoopRow = 0; cc.LoopCount = 0; }
                }

                while (order < m.Orders.Count && m.Orders[order] == -1) order++;
                if (order < m.Orders.Count && (m.Orders[order] == -2 || visited.Contains(((long)order << 16) | (uint)row))) break;  // song ends or loops
            }
        }

        struct Flow
        {
            public int JumpOrder, BreakRow, PatDelay, FineDelay, LoopTarget;
            public bool LoopJump, PatDelaySet;
        }

        int MemGroup(Fx fx)
        {
            switch (m.Format)
            {
                case ModuleFormat.S3m:
                case ModuleFormat.Stm:
                    switch (fx)
                    {
                        case Fx.VolSlide: case Fx.PortaUp: case Fx.PortaDown: case Fx.Tremor: case Fx.Arpeggio:
                        case Fx.VibratoVol: case Fx.TonePortaVol: case Fx.RetrigVolSlide: return 0;
                    }
                    return -1;
                case ModuleFormat.It:
                    switch (fx)
                    {
                        case Fx.VolSlide: case Fx.VibratoVol: case Fx.TonePortaVol: return 3;
                        case Fx.PortaUp: case Fx.PortaDown: return 1;
                        case Fx.Tremor: return 13;
                        case Fx.Arpeggio: return 14;
                        case Fx.ChannelVolSlide: return 15;
                        case Fx.PanSlide: return 9;
                        case Fx.RetrigVolSlide: return 10;
                        case Fx.GlobalVolSlide: return 8;
                        case Fx.TempoSlide: return 16;
                    }
                    return -1;
                case ModuleFormat.Xm:
                    switch (fx)
                    {
                        case Fx.PortaUp: return 1;
                        case Fx.PortaDown: return 2;
                        case Fx.VolSlide: case Fx.VibratoVol: case Fx.TonePortaVol: return 3;
                        case Fx.FinePortaUp: return 4;
                        case Fx.FinePortaDown: return 5;
                        case Fx.FineVolUp: return 6;
                        case Fx.FineVolDown: return 7;
                        case Fx.GlobalVolSlide: return 8;
                        case Fx.PanSlide: return 9;
                        case Fx.RetrigVolSlide: return 10;
                        case Fx.ExtraFinePortaUp: return 11;
                        case Fx.ExtraFinePortaDown: return 12;
                        case Fx.Tremor: return 13;
                    }
                    return -1;
            }
            return -1;
        }

        // ================================================================ notes and voices

        void TriggerNote(int chIndex, Chan c)
        {
            var cell = c.Cell;
            bool porta = c.Fx == Fx.TonePorta || c.Fx == Fx.TonePortaVol || cell.VolCmd == VolCmd.TonePorta;
            int note = cell.Note;
            Sample smp = null;
            int realNote = -1;

            // Resolve instrument / sample.
            if (m.Instruments != null)
            {
                if (cell.Instrument > 0)
                    c.Ins = cell.Instrument <= m.Instruments.Count ? m.Instruments[cell.Instrument - 1] : null;
                if (note >= 1 && note <= 120 && c.Ins != null)
                {
                    int si = c.Ins.SampleMap[note - 1];
                    smp = si >= 0 && si < m.Samples.Count ? m.Samples[si] : null;
                    realNote = m.IsIt ? c.Ins.NoteMap[note - 1] : note - 1;
                }
            }
            else
            {
                if (cell.Instrument > 0 && cell.Instrument <= m.Samples.Count) c.Smp = m.Samples[cell.Instrument - 1];
                if (note >= 1 && note <= 120) { smp = c.Smp; realNote = note - 1; }
            }

            // Instrument number: reset volume (and panning) to the sample's defaults.
            if (cell.Instrument > 0)
            {
                var s = smp ?? (m.Instruments == null ? c.Smp : c.V?.Smp);
                if (s != null)
                {
                    c.Vol = s.Volume;
                    if (m.Instruments == null || !(porta && c.V != null && c.V.Active))
                        c.Finetune = s.Finetune;
                    if (c.Ins != null && c.Ins.DefaultPan >= 0) c.Pan = c.Ins.DefaultPan;
                    if (s.Pan >= 0) c.Pan = s.Pan;
                }
                if (m.IsXm && (note == 0 || porta) && c.V != null && c.V.Active)
                {
                    // FT2: an instrument number retriggers envelopes and cancels a key-off.
                    var v = c.V;
                    v.KeyOn = true; v.Fading = false; v.Fade = 65536;
                    v.VolEnvTick = v.PanEnvTick = 0;
                }
            }

            if (note == Cell.NoteCut)
            {
                if (c.V != null) c.V.Active = false;
                c.Vol = 0;
                return;
            }
            if (note == Cell.NoteOff) { KeyOff(c); return; }
            if (note == Cell.NoteFade) { if (c.V != null) c.V.Fading = true; return; }
            if (realNote < 0 || smp == null || smp.Data.Length == 0) return;

            if (porta && c.V != null && c.V.Active)
            {
                c.Target = NotePeriod(c, realNote);
                return;
            }

            // New voice.
            c.Finetune = smp.Finetune;
            c.BaseFreq = smp.BaseFreq;
            c.Smp = smp;
            c.Note = realNote;
            c.Period = c.Target = NotePeriod(c, realNote);

            var old = c.V;
            var nv = new Voice
            {
                Smp = smp, Ins = c.Ins, Active = true, Note = realNote,
                Nna = c.Ins?.Nna ?? 0,
            };
            if (old != null)
            {
                if (m.IsIt && c.Ins != null) DuplicateCheck(chIndex, c.Ins, realNote, smp);
                if (old.Active)
                {
                    if (m.IsIt && old.Ins != null)
                    {
                        switch (old.Nna)
                        {
                            case 0: old.Active = false; break;
                            case 2: VoiceKeyOff(old); break;
                            case 3: old.Fading = true; break;
                        }
                    }
                    else old.Active = false;   // ramps out over a few samples instead of clicking
                }
                if (m.IsXm && cell.Instrument == 0)
                {
                    // FT2: a note without an instrument number keeps the envelope / key-off state.
                    nv.KeyOn = old.KeyOn; nv.Fading = old.Fading; nv.Fade = old.Fade;
                    nv.VolEnvTick = old.VolEnvTick; nv.PanEnvTick = old.PanEnvTick;
                }
            }
            backgroundOwner[nv] = chIndex;
            c.V = nv;
            voices.Add(nv);
            LimitVoices();

            if ((c.VibWave & 4) == 0) c.VibPos = 0;
            if ((c.TremWave & 4) == 0) c.TremPos = 0;
            c.TremorCount = 0;

            if (c.Fx == Fx.Offset)
            {
                if (c.Prm > 0) c.OffsetMem = c.Prm;
                long off = ((long)c.HighOffset << 16) | ((long)c.OffsetMem << 8);
                if (off >= smp.Data.Length)
                {
                    if (m.IsIt && !m.ItOldEffects) off = 0;
                    else if (smp.Loop) off = smp.LoopStart;
                    else { nv.Active = false; off = 0; }
                }
                nv.Pos = off;
            }
        }

        readonly Dictionary<Voice, int> backgroundOwner = new Dictionary<Voice, int>();

        void DuplicateCheck(int chIndex, Instrument ins, int note, Sample smp)
        {
            if (ins.Dct == 0) return;
            foreach (var v in voices)
            {
                if (!v.Active || v.Ins != ins || ch[chIndex].V == v) continue;
                int owner;
                if (!backgroundOwner.TryGetValue(v, out owner) || owner != chIndex) continue;
                bool dup = ins.Dct == 1 ? v.Note == note : ins.Dct == 2 ? v.Smp == smp : true;
                if (!dup) continue;
                switch (ins.Dca)
                {
                    case 0: v.Active = false; break;
                    case 1: VoiceKeyOff(v); break;
                    case 2: v.Fading = true; break;
                }
            }
        }

        void LimitVoices()
        {
            if (voices.Count <= MaxVoices) return;
            var fg = new HashSet<Voice>();
            foreach (var c in ch) if (c.V != null) fg.Add(c.V);
            for (int i = 0; i < voices.Count && voices.Count > MaxVoices; i++)
                if (!fg.Contains(voices[i])) { backgroundOwner.Remove(voices[i]); voices.RemoveAt(i); i--; }
        }

        void KeyOff(Chan c)
        {
            var v = c.V;
            if (v == null) return;
            VoiceKeyOff(v);
            if (m.IsXm && (v.Ins == null || !v.Ins.VolEnv.Enabled)) c.Vol = 0;
        }

        void VoiceKeyOff(Voice v)
        {
            v.KeyOn = false;
            if (v.Ins == null) return;
            if (m.IsXm) { if (v.Ins.VolEnv.Enabled) v.Fading = true; }
            else if (!v.Ins.VolEnv.Enabled || v.Ins.VolEnv.Loop) v.Fading = true;
        }

        // ================================================================ effects

        void TickZero(Chan c, ref Flow f, int row, int chIndex)
        {
            int p = c.Prm, x = p >> 4, y = p & 0xF;
            switch (c.Fx)
            {
                case Fx.Speed: if (p > 0) speed = p; break;
                case Fx.Tempo: tempo = p; break;
                case Fx.SpeedTempo: if (p > 0) { if (p < 32) speed = p; else tempo = p; } break;
                case Fx.Jump: f.JumpOrder = p; break;
                case Fx.Break: f.BreakRow = p; break;
                case Fx.SetVolume: c.Vol = Math.Min(64, p); break;
                case Fx.Panning: c.Pan = p >= 255 ? 256 : p; break;
                case Fx.FinePortaUp: c.Period = ClampPeriod(c.Period - p * 4); break;
                case Fx.FinePortaDown: c.Period = ClampPeriod(c.Period + p * 4); break;
                case Fx.ExtraFinePortaUp: c.Period = ClampPeriod(c.Period - p); break;
                case Fx.ExtraFinePortaDown: c.Period = ClampPeriod(c.Period + p); break;
                case Fx.FineVolUp: c.Vol = Math.Min(64, c.Vol + p); break;
                case Fx.FineVolDown: c.Vol = Math.Max(0, c.Vol - p); break;
                case Fx.GlobalVolume: globalVol = Math.Min(128, p); break;
                case Fx.GlobalVolSlide:
                    if (m.IsIt)
                    {
                        if (y == 0xF && x != 0) globalVol = Math.Min(128, globalVol + x);
                        else if (x == 0xF && y != 0) globalVol = Math.Max(0, globalVol - y);
                    }
                    break;
                case Fx.ChannelVolume: c.ChanVol = Math.Min(64, p); break;
                case Fx.ChannelVolSlide:
                    if (y == 0xF && x != 0) c.ChanVol = Math.Min(64, c.ChanVol + x);
                    else if (x == 0xF && y != 0) c.ChanVol = Math.Max(0, c.ChanVol - y);
                    break;
                case Fx.PanSlide:
                    if (m.IsIt)
                    {
                        if (y == 0xF && x != 0) c.Pan = Math.Max(0, c.Pan - x * 4);
                        else if (x == 0xF && y != 0) c.Pan = Math.Min(256, c.Pan + y * 4);
                    }
                    break;
                case Fx.PatternDelay: if (!f.PatDelaySet) { f.PatDelay = p; f.PatDelaySet = true; } break;
                case Fx.FinePatternDelay: f.FineDelay += p; break;
                case Fx.VibratoWave: c.VibWave = p & 7; break;
                case Fx.TremoloWave: c.TremWave = p & 7; break;
                case Fx.PanbrelloWave: c.PbrWave = p & 7; break;
                case Fx.Finetune:
                    if (m.AmigaClock || m.Format == ModuleFormat.Xm) c.Finetune = ((p & 15) ^ 8) - 8;
                    else if (!m.LinearSlides) c.BaseFreq = S3mFinetune[p & 15];
                    break;
                case Fx.PatternLoop:
                    if (p == 0) c.LoopRow = row;
                    else if (c.LoopCount == 0) { c.LoopCount = p; f.LoopJump = true; f.LoopTarget = c.LoopRow; }
                    else if (--c.LoopCount > 0) { f.LoopJump = true; f.LoopTarget = c.LoopRow; }
                    break;
                case Fx.TonePorta:
                    if (p > 0) c.TonePortaSpeed = p;
                    if (m.IsIt && m.ItLinkG && p > 0) c.Mem[1] = p;
                    break;
                case Fx.TonePortaVol: VolSlideTick0(c); break;
                case Fx.Vibrato:
                case Fx.FineVibrato:
                    if (x > 0) c.VibSpeed = x;
                    if (y > 0) c.VibDepth = y;
                    c.FineVib = c.Fx == Fx.FineVibrato;
                    break;
                case Fx.VibratoVol: VolSlideTick0(c); break;
                case Fx.Tremolo:
                    if (x > 0) c.TremSpeed = x;
                    if (y > 0) c.TremDepth = y;
                    break;
                case Fx.Panbrello:
                    if (x > 0) c.PbrSpeed = x;
                    if (y > 0) c.PbrDepth = y;
                    break;
                case Fx.VolSlide: VolSlideTick0(c); break;
                case Fx.PortaUp:
                case Fx.PortaDown:
                    if (m.S3mStyle)
                    {
                        int dir = c.Fx == Fx.PortaUp ? -1 : 1;
                        if (p >= 0xF0) c.Period = ClampPeriod(c.Period + dir * (p & 0xF) * 4);
                        else if (p >= 0xE0) c.Period = ClampPeriod(c.Period + dir * (p & 0xF));
                    }
                    break;
                case Fx.NoteCut:
                    if (p == 0 && !m.S3mStyle) c.Vol = 0;
                    break;
                case Fx.KeyOff:
                    if (p == 0) KeyOff(c);
                    break;
                case Fx.SetEnvPos:
                    if (c.V != null) { c.V.VolEnvTick = p; c.V.PanEnvTick = p; }
                    break;
                case Fx.HighOffset: c.HighOffset = p; break;
                case Fx.NnaControl: NnaControl(c, p, chIndex); break;
                case Fx.Retrig:
                case Fx.RetrigVolSlide:
                    c.RetrigCount = 0;
                    break;
            }
        }

        void NnaControl(Chan c, int p, int chIndex)
        {
            if (p <= 2)
            {
                foreach (var v in voices)
                {
                    int owner;
                    if (v == c.V || !backgroundOwner.TryGetValue(v, out owner) || owner != chIndex) continue;
                    if (p == 0) v.Active = false; else if (p == 1) VoiceKeyOff(v); else v.Fading = true;
                }
                return;
            }
            if (c.V == null) return;
            switch (p)
            {
                case 3: c.V.Nna = 0; break;
                case 4: c.V.Nna = 1; break;
                case 5: c.V.Nna = 2; break;
                case 6: c.V.Nna = 3; break;
                case 7: c.V.VolEnvOn = false; break;
                case 8: c.V.VolEnvOn = true; break;
                case 9: c.V.PanEnvOn = false; break;
                case 10: c.V.PanEnvOn = true; break;
                case 11: c.V.PitchEnvOn = false; break;
                case 12: c.V.PitchEnvOn = true; break;
            }
        }

        void VolColTick0(Chan c)
        {
            int p = c.Cell.VolParam;
            switch (c.Cell.VolCmd)
            {
                case VolCmd.SetVolume: c.Vol = Math.Min(64, p); break;
                case VolCmd.FineUp: c.Vol = Math.Min(64, c.Vol + p); break;
                case VolCmd.FineDown: c.Vol = Math.Max(0, c.Vol - p); break;
                case VolCmd.SetPan: c.Pan = p >= 255 ? 256 : p; break;
                case VolCmd.VibSpeed: if (p > 0) c.VibSpeed = p; break;
                case VolCmd.VibDepth: if (p > 0) c.VibDepth = p; c.VolColVib = true; c.FineVib = false; break;
                case VolCmd.TonePorta: if (p > 0) c.TonePortaSpeed = p; break;
            }
        }

        void VolColTickN(Chan c)
        {
            int p = c.Cell.VolParam;
            switch (c.Cell.VolCmd)
            {
                case VolCmd.SlideUp: c.Vol = Math.Min(64, c.Vol + p); break;
                case VolCmd.SlideDown: c.Vol = Math.Max(0, c.Vol - p); break;
                case VolCmd.PanSlideLeft: c.Pan = Math.Max(0, c.Pan - p); break;
                case VolCmd.PanSlideRight: c.Pan = Math.Min(256, c.Pan + p); break;
                case VolCmd.VibDepth: c.VibPos += c.VibSpeed; break;
                case VolCmd.TonePorta:
                    if (c.Fx != Fx.TonePorta && c.Fx != Fx.TonePortaVol) TonePorta(c);
                    break;
                case VolCmd.PortaUp: c.Period = ClampPeriod(c.Period - p * 4); break;
                case VolCmd.PortaDown: c.Period = ClampPeriod(c.Period + p * 4); break;
            }
        }

        void VolSlideTick0(Chan c)
        {
            if (!m.S3mStyle) return;
            int p = c.Prm, x = p >> 4, y = p & 0xF;
            if (y == 0xF && x != 0) c.Vol = Math.Min(64, c.Vol + x);
            else if (x == 0xF && y != 0) c.Vol = Math.Max(0, c.Vol - y);
            else if (m.FastVolSlides) VolSlideTickN(c);
        }

        void VolSlideTickN(Chan c)
        {
            int p = c.Prm, x = p >> 4, y = p & 0xF;
            if (m.S3mStyle)
            {
                if ((y == 0xF && x != 0) || (x == 0xF && y != 0)) return;  // fine slides happen on tick 0
                if (y == 0) c.Vol = Math.Min(64, c.Vol + x);
                else if (x == 0 || !m.IsIt) c.Vol = Math.Max(0, c.Vol - y);
            }
            else
            {
                if (x > 0) c.Vol = Math.Min(64, c.Vol + x);
                else c.Vol = Math.Max(0, c.Vol - y);
            }
        }

        void TickN(int chIndex, Chan c)
        {
            if (c.Fx == Fx.NoteDelay && tick == c.Prm) { TriggerNote(chIndex, c); VolColTick0(c); }
            VolColTickN(c);

            int p = c.Prm, x = p >> 4, y = p & 0xF;
            switch (c.Fx)
            {
                case Fx.VolSlide: VolSlideTickN(c); break;
                case Fx.PortaUp: if (!m.S3mStyle || p < 0xE0) c.Period -= p * 4; break;
                case Fx.PortaDown: if (!m.S3mStyle || p < 0xE0) c.Period += p * 4; break;
                case Fx.TonePorta: TonePorta(c); break;
                case Fx.TonePortaVol: TonePorta(c); VolSlideTickN(c); break;
                case Fx.Vibrato:
                case Fx.FineVibrato: c.VibPos += c.VibSpeed; break;
                case Fx.VibratoVol: c.VibPos += c.VibSpeed; VolSlideTickN(c); break;
                case Fx.Tremolo: c.TremPos += c.TremSpeed; break;
                case Fx.Panbrello: c.PbrPos += c.PbrSpeed; break;
                case Fx.NoteCut: if (tick == p) { c.Vol = 0; if (m.IsIt && c.V != null) c.V.Active = false; } break;
                case Fx.KeyOff: if (tick == p) KeyOff(c); break;
                case Fx.Retrig: if (p > 0 && tick % p == 0) Retrigger(c); break;
                case Fx.RetrigVolSlide:
                    if (y > 0 && ++c.RetrigCount >= y)
                    {
                        c.RetrigCount = 0;
                        Retrigger(c);
                        c.Vol = RetrigVolume(c.Vol, x);
                    }
                    break;
                case Fx.GlobalVolSlide:
                    if (m.IsIt)
                    {
                        if ((y == 0xF && x != 0) || (x == 0xF && y != 0)) break;
                        if (y == 0) globalVol = Math.Min(128, globalVol + x); else if (x == 0) globalVol = Math.Max(0, globalVol - y);
                    }
                    else
                    {
                        if (x > 0) globalVol = Math.Min(128, globalVol + x * 2); else globalVol = Math.Max(0, globalVol - y * 2);
                    }
                    break;
                case Fx.ChannelVolSlide:
                    if ((y == 0xF && x != 0) || (x == 0xF && y != 0)) break;
                    if (y == 0) c.ChanVol = Math.Min(64, c.ChanVol + x); else if (x == 0) c.ChanVol = Math.Max(0, c.ChanVol - y);
                    break;
                case Fx.PanSlide:
                    if (m.IsIt)
                    {
                        if ((y == 0xF && x != 0) || (x == 0xF && y != 0)) break;
                        if (y == 0) c.Pan = Math.Max(0, c.Pan - x * 4); else if (x == 0) c.Pan = Math.Min(256, c.Pan + y * 4);
                    }
                    else
                    {
                        if (x > 0) c.Pan = Math.Min(256, c.Pan + x); else c.Pan = Math.Max(0, c.Pan - y);
                    }
                    break;
                case Fx.TempoSlide:
                    if (x == 0) tempo = Math.Max(32, tempo - y); else if (x == 1) tempo = Math.Min(255, tempo + y);
                    break;
            }
            c.Period = ClampPeriod(c.Period);
        }

        void Retrigger(Chan c)
        {
            if (c.V == null || c.V.Smp == null) return;
            c.V.Pos = 0; c.V.Reverse = false; c.V.Active = c.V.Smp.Data.Length > 0;
        }

        static int RetrigVolume(int v, int x)
        {
            switch (x)
            {
                case 1: v -= 1; break; case 2: v -= 2; break; case 3: v -= 4; break; case 4: v -= 8; break;
                case 5: v -= 16; break; case 6: v = v * 2 / 3; break; case 7: v /= 2; break;
                case 9: v += 1; break; case 0xA: v += 2; break; case 0xB: v += 4; break; case 0xC: v += 8; break;
                case 0xD: v += 16; break; case 0xE: v = v * 3 / 2; break; case 0xF: v *= 2; break;
            }
            return Math.Max(0, Math.Min(64, v));
        }

        void TonePorta(Chan c)
        {
            double step = c.TonePortaSpeed * 4;
            if (c.Period < c.Target) c.Period = Math.Min(c.Target, c.Period + step);
            else if (c.Period > c.Target) c.Period = Math.Max(c.Target, c.Period - step);
        }

        void ComputeOutput(Chan c)
        {
            c.OutPeriod = c.Period;
            c.OutVol = c.Vol;
            c.OutPan = c.Pan;
            int p = c.Prm;
            bool vib = c.VolColVib;
            switch (c.Fx)
            {
                case Fx.Arpeggio:
                    int k = tick % 3;
                    int semis = k == 1 ? p >> 4 : k == 2 ? p & 0xF : 0;
                    c.OutPeriod = ShiftSemis(c.Period, semis);
                    break;
                case Fx.Vibrato:
                case Fx.FineVibrato:
                case Fx.VibratoVol:
                    vib = true;
                    break;
                case Fx.Tremolo:
                    c.OutVol = Math.Max(0, Math.Min(64, c.Vol + c.TremDepth * Wave(c.TremWave & 3, c.TremPos) / 64));
                    break;
                case Fx.Tremor:
                    int on = (p >> 4) + 1, off = (p & 0xF) + 1;
                    if (c.TremorCount++ % (on + off) >= on) c.OutVol = 0;
                    break;
                case Fx.Panbrello:
                    c.OutPan = Math.Max(0, Math.Min(256, c.Pan + Wave(c.PbrWave & 3, c.PbrPos) * c.PbrDepth / 32));
                    break;
            }
            if (vib)
            {
                int depth = c.VibDepth * Wave(c.VibWave & 3, c.VibPos);
                double div = c.FineVib ? 128.0 : 32.0;
                if (m.IsIt && !m.ItOldEffects) div *= 2;
                c.OutPeriod = c.Period + depth / div;
            }
            var v = c.V;
            if (v != null)
            {
                v.Period = c.OutPeriod;
                v.BaseFreq = c.BaseFreq;
                v.Vol = c.OutVol;
                v.Pan = c.OutPan;
                v.ChanVol = c.ChanVol;
            }
        }

        // ================================================================ voices: envelopes, mixing

        static int EnvValue(Envelope e, int t)
        {
            int n = e.Count;
            if (n == 0) return 0;
            if (t <= e.Ticks[0]) return e.Values[0];
            for (int i = 0; i < n - 1; i++)
            {
                int t0 = e.Ticks[i], t1 = e.Ticks[i + 1];
                if (t < t1)
                {
                    if (t1 <= t0) return e.Values[i + 1];
                    return e.Values[i] + (e.Values[i + 1] - e.Values[i]) * (t - t0) / (t1 - t0);
                }
            }
            return e.Values[n - 1];
        }

        // Returns true once the envelope has run past its final point (no loop holding it).
        static bool EnvAdvance(Envelope e, ref int t, bool keyOn)
        {
            t++;
            if (e.Sustain && keyOn)
            {
                int se = e.Ticks[e.SusEnd];
                if (t > se) t = e.Ticks[e.SusStart];
            }
            else if (e.Loop)
            {
                int le = e.Ticks[e.LoopEnd];
                if (t > le) t = e.Ticks[e.LoopStart];
            }
            return t > e.Ticks[e.Count - 1];
        }

        void UpdateVoice(Voice v)
        {
            if (!v.Active) { v.TL = v.TR = 0; return; }
            var ins = v.Ins;
            var s = v.Smp;
            double vol = v.Vol / 64.0 * v.ChanVol / 64.0 * s.GlobalVolume / 64.0;
            int pan = v.Pan;
            double period = v.Period;

            if (ins != null)
            {
                vol *= ins.GlobalVolume / 128.0;
                var ve = ins.VolEnv;
                if (ve.Enabled && v.VolEnvOn)
                {
                    vol *= EnvValue(ve, v.VolEnvTick) / 64.0;
                    bool ended = EnvAdvance(ve, ref v.VolEnvTick, v.KeyOn);
                    if (ended && m.IsIt)
                    {
                        if (ve.Values[ve.Count - 1] == 0) v.Active = false;
                        else if (!v.KeyOn) v.Fading = true;
                    }
                }
                var pe = ins.PanEnv;
                if (pe.Enabled && v.PanEnvOn)
                {
                    int e = EnvValue(pe, v.PanEnvTick);
                    pan += e * (128 - Math.Abs(pan - 128)) / 32;
                    EnvAdvance(pe, ref v.PanEnvTick, v.KeyOn);
                }
                var pi = ins.PitchEnv;
                if (pi.Enabled && !pi.IsFilter && v.PitchEnvOn)
                {
                    period = ShiftSemis(period, EnvValue(pi, v.PitchEnvTick) / 2.0);
                    EnvAdvance(pi, ref v.PitchEnvTick, v.KeyOn);
                }
                if (v.Fading)
                {
                    vol *= v.Fade / 65536.0;
                    v.Fade -= ins.FadeOut;
                    if (v.Fade <= 0) { v.Fade = 0; v.Active = false; }
                }
            }

            // Auto-vibrato: XM keeps it on the instrument, IT on the sample.
            int avType = 0, avSweep = 0, avDepth = 0, avRate = 0;
            if (m.IsXm && ins != null && ins.HasAutoVib) { avType = ins.AutoVibType; avSweep = ins.AutoVibSweep; avDepth = ins.AutoVibDepth; avRate = ins.AutoVibRate; }
            else if (m.IsIt && s.VibDepth > 0 && s.VibRate > 0) { avType = s.VibType; avSweep = s.VibSweep; avDepth = s.VibDepth; avRate = s.VibRate; }
            if (avDepth > 0)
            {
                double ramp = 1.0;
                if (m.IsXm && avSweep > 0) ramp = Math.Min(1.0, (v.AutoVibTicks + 1) / (double)avSweep);
                else if (m.IsIt && avSweep > 0) ramp = Math.Min(1.0, (v.AutoVibTicks + 1) * avSweep / 256.0);
                v.AutoVibTicks++;
                double w = Wave(avType, v.AutoVibPos >> 2) / 255.0;
                period += w * avDepth * ramp * (m.IsIt ? 0.5 : 1.0);
                v.AutoVibPos += avRate;
            }

            double freq = Frequency(ClampPeriod(period), v.BaseFreq);
            v.Step = freq / Rate;
            pan = Math.Max(0, Math.Min(256, pan));
            double a = pan / 256.0 * Math.PI / 2;
            if (!v.Active) { v.TL = v.TR = 0; return; }
            v.TL = (float)(Math.Cos(a) * vol);
            v.TR = (float)(Math.Sin(a) * vol);
        }

        void MixVoice(Voice v, float[] L, float[] R, int n)
        {
            float tl = v.Active ? v.TL : 0f, tr = v.Active ? v.TR : 0f;
            var s = v.Smp;
            if ((!v.Active && v.GainL == 0 && v.GainR == 0) || s == null || s.Data.Length == 0)
            {
                v.GainL = v.GainR = 0;
                if (!v.Active) Kill(v);
                return;
            }

            int ramp = Math.Min(n, 64);
            float dl = (tl - v.GainL) / ramp, dr = (tr - v.GainR) / ramp;
            float gl = v.GainL, gr = v.GainR;
            var data = s.Data;
            int len = data.Length;
            bool sus = v.KeyOn && s.SusLoop;
            bool loop = sus || s.Loop;
            int ls = sus ? s.SusStart : s.LoopStart;
            int end = loop ? (sus ? s.SusEnd : s.LoopEnd) : len;
            bool pp = sus ? s.SusPingPong : s.PingPong;
            int loopLen = end - ls;
            double pos = v.Pos, step = v.Step;
            bool rev = v.Reverse;
            bool stopped = false;

            for (int i = 0; i < n; i++)
            {
                if (i < ramp) { gl += dl; gr += dr; }
                if (!rev)
                {
                    if (pos >= end)
                    {
                        if (!loop || loopLen <= 0) { stopped = true; break; }
                        if (pp)
                        {
                            pos = 2.0 * end - pos - 1;
                            rev = true;
                            if (pos < ls) pos = ls;
                        }
                        else pos = ls + (pos - end) % loopLen;
                    }
                }
                else if (pos < ls)
                {
                    pos = 2.0 * ls - pos;
                    rev = false;
                    if (pos >= end) pos = end - 1;
                }
                int ip = (int)pos;
                if (ip >= len) ip = len - 1;
                if (ip < 0) ip = 0;
                float frac = (float)(pos - ip);
                int ip2 = ip + 1;
                if (ip2 >= end) ip2 = loop && !pp ? ls : ip;
                if (ip2 >= len) ip2 = len - 1;
                float val = data[ip] + (data[ip2] - data[ip]) * frac;
                L[i] += val * gl;
                R[i] += val * gr;
                pos += rev ? -step : step;
            }
            v.Pos = pos;
            v.Reverse = rev;
            if (stopped) { v.Active = false; v.GainL = v.GainR = 0; Kill(v); return; }
            v.GainL = tl; v.GainR = tr;
            if (!v.Active) { v.GainL = v.GainR = 0; Kill(v); }
        }

        void Kill(Voice v)
        {
            v.Dead = true;
            backgroundOwner.Remove(v);
        }

        void Emit(ref int frame, float[] L, float[] R, int n, float g)
        {
            int i = 0;
            while (i < n)
            {
                int ci = frame >> ChunkShift;
                if (ci >= chunks.Length) return;
                if (chunks[ci] == null) chunks[ci] = new short[ChunkFrames * 2];
                var dst = chunks[ci];
                int off = frame & (ChunkFrames - 1);
                int take = Math.Min(n - i, ChunkFrames - off);
                for (int k = 0; k < take; k++)
                {
                    dst[(off + k) * 2] = Clip(L[i + k] * g);
                    dst[(off + k) * 2 + 1] = Clip(R[i + k] * g);
                }
                i += take; frame += take;
                framesAvailable = frame;
            }
        }

        static short Clip(float v)
        {
            // gentle soft knee above 0.8 full scale, hard limit at 1.0
            float a = Math.Abs(v);
            if (a > 0.8f) a = 0.8f + 0.2f * (float)Math.Tanh((a - 0.8f) / 0.2f);
            v = v < 0 ? -a : a;
            return (short)(v * 32767f);
        }
    }
}

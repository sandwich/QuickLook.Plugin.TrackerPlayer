using System;
using System.Collections.Generic;
using static QuickLook.Plugin.TrackerPlayer.Module;

namespace QuickLook.Plugin.TrackerPlayer
{
    // ===================================================================== XM (FastTracker 2)
    static class XmLoader
    {
        public static Module Load(byte[] d)
        {
            var m = new Module { Format = ModuleFormat.Xm, Instruments = new List<Instrument>() };
            m.Title = Str(d, 17, 20);
            m.Tracker = Str(d, 38, 20);
            int ver = U16LE(d, 58);
            m.FormatName = $"FastTracker 2 (XM v{ver >> 8}.{ver & 0xFF:X2})";
            int hdrSize = U32LE(d, 60);
            int songLen = U16LE(d, 64), nch = U16LE(d, 68), numPat = U16LE(d, 70), numIns = U16LE(d, 72);
            int flags = U16LE(d, 74);
            m.LinearSlides = (flags & 1) != 0;
            m.InitialSpeed = Math.Max(1, U16LE(d, 76));
            m.InitialTempo = Math.Max(32, U16LE(d, 78));
            m.GlobalVolume = 128;
            nch = Math.Max(1, Math.Min(64, nch));
            m.Channels = nch;
            for (int i = 0; i < Math.Min(256, songLen); i++)
            {
                int ord = U8(d, 80 + i);
                m.Orders.Add(ord < numPat ? ord : -1);
            }

            int o = 60 + hdrSize;
            for (int p = 0; p < numPat; p++)
            {
                int phLen = U32LE(d, o);
                int rows = U16LE(d, o + 5);
                int packed = U16LE(d, o + 7);
                if (rows == 0 || rows > 256) rows = 64;
                o += phLen;
                var pat = EmptyPattern(rows, nch);
                int q = o, end = Math.Min(d.Length, o + packed);
                for (int r = 0; r < rows && q < end; r++)
                    for (int c = 0; c < nch && q < end; c++)
                    {
                        int b = d[q++];
                        int note = 0, ins = 0, vol = 0, fx = 0, prm = 0;
                        if ((b & 0x80) != 0)
                        {
                            if ((b & 1) != 0) note = U8(d, q++);
                            if ((b & 2) != 0) ins = U8(d, q++);
                            if ((b & 4) != 0) vol = U8(d, q++);
                            if ((b & 8) != 0) fx = U8(d, q++);
                            if ((b & 16) != 0) prm = U8(d, q++);
                        }
                        else
                        {
                            note = b; ins = U8(d, q++); vol = U8(d, q++); fx = U8(d, q++); prm = U8(d, q++);
                        }
                        var cell = new Cell { Instrument = (byte)ins };
                        if (note == 97) cell.Note = Cell.NoteOff;
                        else if (note >= 1 && note <= 96) cell.Note = (byte)note;   // XM C-0 = 1 -> our note 0
                        VolumeColumn(vol, ref cell);
                        Effect(fx, prm, ref cell);
                        pat.Cells[r * nch + c] = cell;
                    }
                o += packed;
                m.Patterns.Add(pat);
            }

            for (int i = 0; i < numIns; i++)
            {
                var ins = new Instrument();
                m.Instruments.Add(ins);
                int insSize = U32LE(d, o);
                if (insSize <= 0 || o >= d.Length) break;
                ins.Name = Str(d, o + 4, 22);
                int ns = U16LE(d, o + 27);
                if (ns == 0) { o += insSize; continue; }
                int shSize = U32LE(d, o + 29);
                var map = new int[96];
                for (int k = 0; k < 96; k++) map[k] = U8(d, o + 33 + k);
                ins.VolEnv = Env(d, o + 129, U8(d, o + 225), U8(d, o + 227), U8(d, o + 228), U8(d, o + 229), U8(d, o + 233), false);
                ins.PanEnv = Env(d, o + 177, U8(d, o + 226), U8(d, o + 230), U8(d, o + 231), U8(d, o + 232), U8(d, o + 234), true);
                ins.AutoVibType = VibType(U8(d, o + 235));
                ins.AutoVibSweep = U8(d, o + 236);
                ins.AutoVibDepth = U8(d, o + 237);
                ins.AutoVibRate = U8(d, o + 238);
                ins.HasAutoVib = ins.AutoVibDepth > 0 && ins.AutoVibRate > 0;
                ins.FadeOut = U16LE(d, o + 239) * 2;
                o += insSize;

                int firstSample = m.Samples.Count;
                var lens = new int[ns];
                var types = new int[ns];
                for (int k = 0; k < ns; k++)
                {
                    int so = o + k * shSize;
                    var s = new Sample();
                    lens[k] = U32LE(d, so);
                    s.LoopStart = U32LE(d, so + 4);
                    int loopLen = U32LE(d, so + 8);
                    s.Volume = Math.Min(64, U8(d, so + 12));
                    int ft = (sbyte)U8(d, so + 13);
                    types[k] = U8(d, so + 14);
                    s.Pan = U8(d, so + 15);
                    int rel = (sbyte)U8(d, so + 16);
                    s.Name = Str(d, so + 18, 22);
                    s.BaseFreq = 8363.0 * Math.Pow(2, (rel * 128 + ft) / 1536.0);
                    int lt = types[k] & 3;
                    s.Loop = lt != 0 && loopLen > 0;
                    s.PingPong = lt == 2;
                    s.LoopEnd = s.LoopStart + loopLen;
                    if ((types[k] & 16) != 0) { s.LoopStart /= 2; s.LoopEnd /= 2; }
                    m.Samples.Add(s);
                }
                o += ns * shSize;
                for (int k = 0; k < ns; k++)
                {
                    var s = m.Samples[firstSample + k];
                    bool is16 = (types[k] & 16) != 0;
                    s.Data = is16 ? Pcm16(d, o, lens[k] / 2, true, true) : Pcm8(d, o, lens[k], true, true);
                    if (lens[k] >= 0 && o <= d.Length - lens[k]) o += lens[k];
                    else o = d.Length;
                    if (s.Loop) s.Loop = FixLoop(s.Data.Length, ref s.LoopStart, ref s.LoopEnd);
                }
                for (int n = 0; n < 120; n++)
                {
                    int k = n < 96 ? map[n] : map[95];
                    ins.SampleMap[n] = k < ns ? firstSample + k : -1;
                }
            }
            return m;
        }

        static int VibType(int t) => t == 1 ? 2 : t == 2 ? 1 : t == 3 ? 4 : 0;  // XM: sine, square, ramp down, ramp up

        static Envelope Env(byte[] d, int o, int count, int sus, int ls, int le, int type, bool pan)
        {
            var e = new Envelope();
            count = Math.Min(12, count);
            e.Ticks = new int[count]; e.Values = new int[count];
            for (int i = 0; i < count; i++)
            {
                e.Ticks[i] = U16LE(d, o + i * 4);
                int v = U16LE(d, o + i * 4 + 2);
                e.Values[i] = pan ? Math.Min(64, v) - 32 : Math.Min(64, v);
            }
            e.Enabled = (type & 1) != 0 && count > 0;
            e.Sustain = (type & 2) != 0 && sus < count;
            e.SusStart = e.SusEnd = sus;
            e.Loop = (type & 4) != 0 && ls < count && le < count && ls <= le;
            e.LoopStart = ls; e.LoopEnd = le;
            return e;
        }

        static void VolumeColumn(int v, ref Cell c)
        {
            int x = v & 0xF;
            if (v >= 0x10 && v <= 0x50) { c.VolCmd = VolCmd.SetVolume; c.VolParam = (byte)(v - 0x10); return; }
            switch (v >> 4)
            {
                case 0x6: c.VolCmd = VolCmd.SlideDown; break;
                case 0x7: c.VolCmd = VolCmd.SlideUp; break;
                case 0x8: c.VolCmd = VolCmd.FineDown; break;
                case 0x9: c.VolCmd = VolCmd.FineUp; break;
                case 0xA: c.VolCmd = VolCmd.VibSpeed; break;
                case 0xB: c.VolCmd = VolCmd.VibDepth; break;
                case 0xC: c.VolCmd = VolCmd.SetPan; x *= 17; break;
                case 0xD: c.VolCmd = VolCmd.PanSlideLeft; break;
                case 0xE: c.VolCmd = VolCmd.PanSlideRight; break;
                case 0xF: c.VolCmd = VolCmd.TonePorta; x <<= 4; break;
                default: return;
            }
            c.VolParam = (byte)x;
        }

        static void Effect(int fx, int p, ref Cell c)
        {
            if (fx <= 0xF)
            {
                if (fx == 0 && p == 0) return;
                ModEffect(fx, p, ref c);
                if (fx == 0xE && (p >> 4) == 0x8) c.Param = (byte)((p & 0xF) * 17);
                return;
            }
            c.Param = (byte)p;
            switch (fx)
            {
                case 16: c.Effect = Fx.GlobalVolume; c.Param = (byte)Math.Min(128, p * 2); break;   // G
                case 17: c.Effect = Fx.GlobalVolSlide; break;                                       // H
                case 20: c.Effect = Fx.KeyOff; break;                                               // K
                case 21: c.Effect = Fx.SetEnvPos; break;                                            // L
                case 25: c.Effect = Fx.PanSlide; break;                                             // P
                case 27: c.Effect = Fx.RetrigVolSlide; break;                                       // R
                case 29: c.Effect = Fx.Tremor; break;                                               // T
                case 33:                                                                            // X
                    if ((p >> 4) == 1) { c.Effect = Fx.ExtraFinePortaUp; c.Param = (byte)(p & 0xF); }
                    else if ((p >> 4) == 2) { c.Effect = Fx.ExtraFinePortaDown; c.Param = (byte)(p & 0xF); }
                    break;
            }
        }
    }

    // ===================================================================== IT (Impulse Tracker)
    static class ItLoader
    {
        public static Module Load(byte[] d)
        {
            var m = new Module { Format = ModuleFormat.It };
            m.Title = Str(d, 4, 26);
            int ordNum = U16LE(d, 32), insNum = U16LE(d, 34), smpNum = U16LE(d, 36), patNum = U16LE(d, 38);
            int cwt = U16LE(d, 40), cmwt = U16LE(d, 42), flags = U16LE(d, 44), special = U16LE(d, 46);
            m.GlobalVolume = Math.Min(128, U8(d, 48));
            int mixVol = U8(d, 49);
            m.MixGain = Math.Max(0.25, Math.Min(2.5, (mixVol == 0 ? 48 : mixVol) / 48.0));
            m.InitialSpeed = Math.Max(1, U8(d, 50));
            m.InitialTempo = Math.Max(32, U8(d, 51));
            bool stereo = (flags & 1) != 0;
            bool insMode = (flags & 4) != 0;
            m.LinearSlides = (flags & 8) != 0;
            m.ItOldEffects = (flags & 16) != 0;
            m.ItLinkG = (flags & 32) != 0;
            m.FormatName = "Impulse Tracker (IT)";
            int trk = cwt >> 12;
            m.Tracker = trk == 0 ? $"Impulse Tracker {(cwt >> 8) & 0xF}.{cwt & 0xFF:X2}"
                      : trk == 1 ? "Schism Tracker" : trk == 5 ? "OpenMPT" : $"Tracker 0x{cwt:X4}";

            if ((special & 1) != 0)
            {
                int msgLen = U16LE(d, 54), msgOff = U32LE(d, 56);
                if (msgOff > 0 && msgOff < d.Length)
                {
                    var sb = new System.Text.StringBuilder();
                    for (int i = 0; i < msgLen && msgOff + i < d.Length; i++)
                    {
                        byte b = d[msgOff + i];
                        if (b == 0) break;
                        sb.Append(b == 13 ? '\n' : b < 32 ? ' ' : (char)b);
                    }
                    m.Message = sb.ToString().TrimEnd().Replace("\n", Environment.NewLine);
                }
            }

            var chPan = new int[64]; var chVol = new int[64]; var chOff = new bool[64];
            for (int c = 0; c < 64; c++)
            {
                int pv = U8(d, 64 + c);
                chOff[c] = pv >= 128;
                pv &= 127;
                chPan[c] = !stereo || pv == 100 ? 128 : Math.Min(64, pv) * 4;
                chVol[c] = Math.Min(64, U8(d, 128 + c));
            }

            int o = 192;
            for (int i = 0; i < ordNum; i++)
            {
                int ord = U8(d, o + i);
                if (ord == 255) break;
                m.Orders.Add(ord == 254 || ord >= patNum ? -1 : ord);
            }
            o += ordNum;
            var insPtr = new int[insNum]; var smpPtr = new int[smpNum]; var patPtr = new int[patNum];
            for (int i = 0; i < insNum; i++) insPtr[i] = U32LE(d, o + i * 4);
            o += insNum * 4;
            for (int i = 0; i < smpNum; i++) smpPtr[i] = U32LE(d, o + i * 4);
            o += smpNum * 4;
            for (int i = 0; i < patNum; i++) patPtr[i] = U32LE(d, o + i * 4);

            for (int i = 0; i < smpNum; i++) m.Samples.Add(LoadSample(d, smpPtr[i], cmwt));

            if (insMode)
            {
                m.Instruments = new List<Instrument>();
                for (int i = 0; i < insNum; i++) m.Instruments.Add(LoadInstrument(d, insPtr[i], cmwt, smpNum));
            }

            // Patterns: first pass to find how many channels are used.
            var raw = new List<Cell[,]>();
            var rowsList = new List<int>();
            int maxCh = 0;
            for (int p = 0; p < patNum; p++)
            {
                int po = patPtr[p];
                int rows = po > 0 ? U16LE(d, po + 2) : 64;
                if (rows < 1 || rows > 200) rows = 64;
                var cells = new Cell[rows, 64];
                if (po > 0 && po + 8 <= d.Length)
                {
                    int len = U16LE(d, po);
                    int q = po + 8, end = Math.Min(d.Length, q + len);
                    var lastMask = new int[64];
                    var lastNote = new int[64]; var lastIns = new int[64]; var lastVol = new int[64];
                    var lastCmd = new int[64]; var lastPrm = new int[64];
                    int row = 0;
                    while (row < rows && q < end)
                    {
                        int cv = d[q++];
                        if (cv == 0) { row++; continue; }
                        int ch = (cv - 1) & 63;
                        int mask = (cv & 128) != 0 ? (lastMask[ch] = U8(d, q++)) : lastMask[ch];
                        int note = -1, ins = 0, vol = -1, cmd = 0, prm = 0;
                        if ((mask & 1) != 0) note = lastNote[ch] = U8(d, q++);
                        if ((mask & 2) != 0) ins = lastIns[ch] = U8(d, q++);
                        if ((mask & 4) != 0) vol = lastVol[ch] = U8(d, q++);
                        if ((mask & 8) != 0) { cmd = lastCmd[ch] = U8(d, q++); prm = lastPrm[ch] = U8(d, q++); }
                        if ((mask & 16) != 0) note = lastNote[ch];
                        if ((mask & 32) != 0) ins = lastIns[ch];
                        if ((mask & 64) != 0) vol = lastVol[ch];
                        if ((mask & 128) != 0) { cmd = lastCmd[ch]; prm = lastPrm[ch]; }
                        var cell = new Cell { Instrument = (byte)ins };
                        if (note >= 0)
                        {
                            if (note <= 119) cell.Note = (byte)(note + 1);
                            else if (note == 255) cell.Note = Cell.NoteOff;
                            else if (note == 254) cell.Note = Cell.NoteCut;
                            else cell.Note = Cell.NoteFade;
                        }
                        if (vol >= 0) VolumeColumn(vol, ref cell);
                        if (cmd > 0) S3mEffect(cmd, prm, ref cell, true);
                        if (chOff[ch])
                        {
                            // Keep global effects on muted channels (speed, tempo, jump, break, global vol, pattern delay).
                            switch (cell.Effect)
                            {
                                case Fx.Speed: case Fx.Tempo: case Fx.Jump: case Fx.Break:
                                case Fx.GlobalVolume: case Fx.GlobalVolSlide:
                                case Fx.PatternDelay: case Fx.FinePatternDelay:
                                    cells[row, ch] = new Cell { Effect = cell.Effect, Param = cell.Param };
                                    maxCh = Math.Max(maxCh, ch + 1);
                                    break;
                            }
                            continue;
                        }
                        cells[row, ch] = cell;
                        maxCh = Math.Max(maxCh, ch + 1);
                    }
                }
                raw.Add(cells);
                rowsList.Add(rows);
            }

            int nch = Math.Max(1, maxCh);
            m.Channels = nch;
            m.Pan = new int[nch]; m.ChannelVolume = new int[nch];
            for (int c = 0; c < nch; c++) { m.Pan[c] = chPan[c]; m.ChannelVolume[c] = chVol[c]; }
            for (int p = 0; p < patNum; p++)
            {
                var pat = EmptyPattern(rowsList[p], nch);
                for (int r = 0; r < pat.Rows; r++)
                    for (int c = 0; c < nch; c++) pat.Cells[r * nch + c] = raw[p][r, c];
                m.Patterns.Add(pat);
            }
            return m;
        }

        static void VolumeColumn(int v, ref Cell c)
        {
            if (v <= 64) { c.VolCmd = VolCmd.SetVolume; c.VolParam = (byte)v; }
            else if (v <= 74) { c.VolCmd = VolCmd.FineUp; c.VolParam = (byte)(v - 65); }
            else if (v <= 84) { c.VolCmd = VolCmd.FineDown; c.VolParam = (byte)(v - 75); }
            else if (v <= 94) { c.VolCmd = VolCmd.SlideUp; c.VolParam = (byte)(v - 85); }
            else if (v <= 104) { c.VolCmd = VolCmd.SlideDown; c.VolParam = (byte)(v - 95); }
            else if (v <= 114) { c.VolCmd = VolCmd.PortaDown; c.VolParam = (byte)((v - 105) * 4); }
            else if (v <= 124) { c.VolCmd = VolCmd.PortaUp; c.VolParam = (byte)((v - 115) * 4); }
            else if (v >= 128 && v <= 192) { c.VolCmd = VolCmd.SetPan; c.VolParam = (byte)Math.Min(255, (v - 128) * 4); }
            else if (v >= 193 && v <= 202)
            {
                c.VolCmd = VolCmd.TonePorta;
                c.VolParam = (byte)new[] { 0, 1, 4, 8, 16, 32, 64, 96, 128, 255 }[v - 193];
            }
            else if (v >= 203 && v <= 212) { c.VolCmd = VolCmd.VibDepth; c.VolParam = (byte)(v - 203); }
        }

        static Envelope Env(byte[] d, int o, bool isPitchSlot)
        {
            var e = new Envelope();
            int fl = U8(d, o);
            int n = Math.Min(25, U8(d, o + 1));
            e.Ticks = new int[n]; e.Values = new int[n];
            for (int i = 0; i < n; i++)
            {
                e.Values[i] = (sbyte)U8(d, o + 6 + i * 3);
                e.Ticks[i] = U16LE(d, o + 7 + i * 3);
            }
            e.Enabled = (fl & 1) != 0 && n > 0;
            e.Loop = (fl & 2) != 0;
            e.Sustain = (fl & 4) != 0;
            e.IsFilter = isPitchSlot && (fl & 0x80) != 0;
            e.LoopStart = U8(d, o + 2); e.LoopEnd = U8(d, o + 3);
            e.SusStart = U8(d, o + 4); e.SusEnd = U8(d, o + 5);
            if (e.LoopStart >= n || e.LoopEnd >= n || e.LoopStart > e.LoopEnd) e.Loop = false;
            if (e.SusStart >= n || e.SusEnd >= n || e.SusStart > e.SusEnd) e.Sustain = false;
            return e;
        }

        static Instrument LoadInstrument(byte[] d, int o, int cmwt, int smpNum)
        {
            var ins = new Instrument();
            if (o <= 0 || o + 0x130 > d.Length || Ascii(d, o, 4) != "IMPI") return ins;
            ins.Name = Str(d, o + 32, 26);
            for (int n = 0; n < 120; n++)
            {
                int note = U8(d, o + 0x40 + n * 2), smp = U8(d, o + 0x41 + n * 2);
                ins.NoteMap[n] = note < 120 ? note : n;
                ins.SampleMap[n] = smp >= 1 && smp <= smpNum ? smp - 1 : -1;
            }
            if (cmwt >= 0x200)
            {
                ins.Nna = U8(d, o + 17); ins.Dct = U8(d, o + 18); ins.Dca = U8(d, o + 19);
                ins.FadeOut = U16LE(d, o + 20) << 6;
                ins.GlobalVolume = Math.Min(128, U8(d, o + 24));
                int dfp = U8(d, o + 25);
                if ((dfp & 128) == 0) ins.DefaultPan = Math.Min(64, dfp) * 4;
                ins.VolEnv = Env(d, o + 0x130, false);
                ins.PanEnv = Env(d, o + 0x182, false);
                ins.PitchEnv = Env(d, o + 0x1D4, true);
                // IT pan envelope values are -32..32 already; volume envelope 0..64.
            }
            else
            {
                // Old (IT 1.x) instrument: keyboard map, NNA, fadeout; envelopes not supported.
                ins.FadeOut = U16LE(d, o + 0x14) << 7;
                ins.Nna = U8(d, o + 0x1A);
            }
            return ins;
        }

        static Sample LoadSample(byte[] d, int o, int cmwt)
        {
            var s = new Sample();
            if (o <= 0 || o + 0x50 > d.Length || Ascii(d, o, 4) != "IMPS") return s;
            s.Name = Str(d, o + 20, 26);
            s.GlobalVolume = Math.Min(64, U8(d, o + 17));
            int fl = U8(d, o + 18);
            s.Volume = Math.Min(64, U8(d, o + 19));
            int cvt = U8(d, o + 46);
            int dfp = U8(d, o + 47);
            if ((dfp & 128) != 0) s.Pan = Math.Min(64, dfp & 127) * 4;
            int len = U32LE(d, o + 48);
            s.LoopStart = U32LE(d, o + 52); s.LoopEnd = U32LE(d, o + 56);
            int c5 = U32LE(d, o + 60);
            s.BaseFreq = (c5 <= 0 ? 8363 : c5) / 2.0;
            s.SusStart = U32LE(d, o + 64); s.SusEnd = U32LE(d, o + 68);
            int ptr = U32LE(d, o + 72);
            s.VibRate = U8(d, o + 76); s.VibDepth = U8(d, o + 77); s.VibSweep = U8(d, o + 78);
            int vt = U8(d, o + 79);
            s.VibType = vt == 1 ? 1 : vt == 2 ? 2 : vt == 3 ? 3 : 0;   // IT: sine, ramp down, square, random

            if ((fl & 1) == 0 || len <= 0 || ptr <= 0 || ptr >= d.Length) return s;
            bool is16 = (fl & 2) != 0, compressed = (fl & 8) != 0, signed = (cvt & 1) != 0;
            if (compressed)
                s.Data = is16 ? Decompress16(d, ptr, len, (cvt & 4) != 0) : Decompress8(d, ptr, len, (cvt & 4) != 0);
            else
                s.Data = is16 ? Pcm16(d, ptr, len, signed, (cvt & 4) != 0) : Pcm8(d, ptr, len, signed, (cvt & 4) != 0);

            s.Loop = (fl & 16) != 0 && FixLoop(s.Data.Length, ref s.LoopStart, ref s.LoopEnd);
            s.PingPong = (fl & 64) != 0;
            s.SusLoop = (fl & 32) != 0 && FixLoop(s.Data.Length, ref s.SusStart, ref s.SusEnd);
            s.SusPingPong = (fl & 128) != 0;
            return s;
        }

        // ---------------------------------------------------------------- IT214/IT215 decompression

        sealed class BitReader
        {
            readonly byte[] d; int pos, end, bitBuf, bitCount;
            public BitReader(byte[] data, int start, int length) { d = data; pos = start; end = Math.Min(data.Length, start + length); }
            public int Read(int n)
            {
                int v = 0;
                for (int i = 0; i < n; i++)
                {
                    if (bitCount == 0)
                    {
                        bitBuf = pos < end ? d[pos] : 0;
                        pos++; bitCount = 8;
                    }
                    v |= (bitBuf & 1) << i;
                    bitBuf >>= 1; bitCount--;
                }
                return v;
            }
        }

        static float[] Decompress8(byte[] d, int ptr, int len, bool it215)
        {
            var r = new float[len];
            int o = ptr, done = 0;
            while (done < len && o + 2 <= d.Length)
            {
                int blkBytes = U16LE(d, o); o += 2;
                var br = new BitReader(d, o, blkBytes);
                o += blkBytes;
                int blkLen = Math.Min(0x8000, len - done);
                int width = 9;
                sbyte d1 = 0, d2 = 0;
                int i = 0;
                while (i < blkLen)
                {
                    if (width < 1 || width > 9) break;
                    int value = br.Read(width);
                    if (width < 7)
                    {
                        if (value == 1 << (width - 1))
                        {
                            value = br.Read(3) + 1;
                            width = value < width ? value : value + 1;
                            continue;
                        }
                    }
                    else if (width < 9)
                    {
                        int border = (0xFF >> (9 - width)) - 4;
                        if (value > border && value <= border + 8)
                        {
                            value -= border;
                            width = value < width ? value : value + 1;
                            continue;
                        }
                    }
                    else
                    {
                        if ((value & 0x100) != 0)
                        {
                            width = (value + 1) & 0xFF;
                            continue;
                        }
                    }
                    sbyte v;
                    if (width < 8) { int sh = 8 - width; v = (sbyte)((sbyte)(value << sh) >> sh); }
                    else v = (sbyte)value;
                    d1 += v; d2 += d1;
                    r[done + i] = (it215 ? d2 : d1) / 128f;
                    i++;
                }
                done += blkLen;
            }
            return r;
        }

        static float[] Decompress16(byte[] d, int ptr, int len, bool it215)
        {
            var r = new float[len];
            int o = ptr, done = 0;
            while (done < len && o + 2 <= d.Length)
            {
                int blkBytes = U16LE(d, o); o += 2;
                var br = new BitReader(d, o, blkBytes);
                o += blkBytes;
                int blkLen = Math.Min(0x4000, len - done);
                int width = 17;
                short d1 = 0, d2 = 0;
                int i = 0;
                while (i < blkLen)
                {
                    if (width < 1 || width > 17) break;
                    int value = br.Read(width);
                    if (width < 7)
                    {
                        if (value == 1 << (width - 1))
                        {
                            value = br.Read(4) + 1;
                            width = value < width ? value : value + 1;
                            continue;
                        }
                    }
                    else if (width < 17)
                    {
                        int border = (0xFFFF >> (17 - width)) - 8;
                        if (value > border && value <= border + 16)
                        {
                            value -= border;
                            width = value < width ? value : value + 1;
                            continue;
                        }
                    }
                    else
                    {
                        if ((value & 0x10000) != 0)
                        {
                            width = (value + 1) & 0xFF;
                            continue;
                        }
                    }
                    short v;
                    if (width < 16) { int sh = 16 - width; v = (short)((short)(value << sh) >> sh); }
                    else v = (short)value;
                    d1 += v; d2 += d1;
                    r[done + i] = (it215 ? d2 : d1) / 32768f;
                    i++;
                }
                done += blkLen;
            }
            return r;
        }
    }
}

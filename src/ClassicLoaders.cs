using System;
using System.Collections.Generic;
using static QuickLook.Plugin.TrackerPlayer.Module;

namespace QuickLook.Plugin.TrackerPlayer
{
    // ===================================================================== MOD
    static class ModLoader
    {
        internal static int ChannelsFromTag(string tag)
        {
            switch (tag)
            {
                case "M.K.": case "M!K!": case "M&K!": case "FLT4": case "4CHN": case "N.T.": return 4;
                case "6CHN": return 6;
                case "8CHN": case "CD81": case "OKTA": case "OCTA": case "FLT8": return 8;
            }
            if (tag.Length != 4) return 0;
            if (char.IsDigit(tag[0]) && tag.Substring(1) == "CHN") return tag[0] - '0';
            if (char.IsDigit(tag[0]) && char.IsDigit(tag[1]) && (tag.EndsWith("CH") || tag.EndsWith("CN")))
                return (tag[0] - '0') * 10 + (tag[1] - '0');
            if (tag.StartsWith("TDZ") && char.IsDigit(tag[3])) return tag[3] - '0';
            return 0;
        }

        // 15-sample Soundtracker modules have no signature; validate the header heuristically.
        internal static bool LooksLikeSoundtracker(byte[] h, int n, long fileLen)
        {
            if (n < 600) return false;
            for (int i = 0; i < 20; i++) if (h[i] != 0 && (h[i] < 32 || h[i] > 126)) return false;
            int songLen = h[470];
            if (songLen == 0 || songLen > 128) return false;
            int maxPat = 0;
            for (int i = 0; i < 128; i++) { if (h[472 + i] > 63) return false; maxPat = Math.Max(maxPat, h[472 + i]); }
            long total = 600 + (maxPat + 1) * 1024L;
            for (int s = 0; s < 15; s++)
            {
                int o = 20 + s * 30;
                if (h[o + 25] > 64) return false;
                total += U16BE(h, o + 22) * 2L;
            }
            return total <= fileLen + 4096 && total > 600;
        }

        // ProTracker C-1 (period 856) == note 36 in our numbering (48 = C-4 = 8363 Hz in S3M terms).
        internal static int PeriodToNote(int period)
        {
            int best = 0;
            double bestDiff = double.MaxValue;
            for (int n = 0; n < 12 * 9; n++)
            {
                double amiga = ((16 * PeriodTable[n % 12]) >> (n / 12)) / 4.0;
                double diff = Math.Abs(amiga - period);
                if (diff < bestDiff) { bestDiff = diff; best = n; }
            }
            return best;
        }

        public static Module Load(byte[] d)
        {
            var m = new Module { Format = ModuleFormat.Mod, AmigaClock = true, GlobalVolume = 128 };
            string tag = Ascii(d, 1080, 4);
            int nch = ChannelsFromTag(tag);
            int nsamp = 31, ordOff = 952, songLenOff = 950, patOff = 1084;
            bool st = false;
            if (nch == 0)
            {
                nch = 4; nsamp = 15; ordOff = 472; songLenOff = 470; patOff = 600; st = true;
                m.FormatName = "Soundtracker MOD (15 samples)";
            }
            else m.FormatName = $"ProTracker MOD ({tag.Trim()})";
            m.Channels = nch;
            m.Title = Str(d, 0, 20);

            var lens = new int[nsamp];
            for (int i = 0; i < nsamp; i++)
            {
                int o = 20 + i * 30;
                var s = new Sample
                {
                    Name = Str(d, o, 22),
                    Finetune = ((U8(d, o + 24) & 0x0F) ^ 8) - 8,
                    Volume = Math.Min(64, U8(d, o + 25)),
                };
                lens[i] = U16BE(d, o + 22) * 2;
                int ls = U16BE(d, o + 26) * 2, ll = U16BE(d, o + 28) * 2;
                if (st) ls /= 2;  // Soundtracker loop start is in bytes
                if (ll > 2) { s.Loop = true; s.LoopStart = ls; s.LoopEnd = ls + ll; }
                m.Samples.Add(s);
            }

            int songLen = Math.Max(1, Math.Min(128, U8(d, songLenOff)));
            int maxPat = 0;
            for (int i = 0; i < 128; i++) maxPat = Math.Max(maxPat, U8(d, ordOff + i) & 0x7F);
            for (int i = 0; i < songLen; i++) m.Orders.Add(U8(d, ordOff + i) & 0x7F);

            int pos = patOff;
            bool flt8 = tag == "FLT8";
            for (int p = 0; p <= maxPat; p++)
            {
                var pat = EmptyPattern(64, nch);
                if (flt8)
                {
                    for (int half = 0; half < 2; half++)
                    {
                        for (int r = 0; r < 64; r++)
                            for (int c = 0; c < 4; c++)
                            {
                                int o = pos + (r * 4 + c) * 4;
                                if (o + 3 >= d.Length) continue;
                                int ins = (d[o] & 0xF0) | (d[o + 2] >> 4);
                                int period = ((d[o] & 0x0F) << 8) | d[o + 1];
                                var cell = new Cell { Instrument = (byte)ins };
                                if (period > 0) cell.Note = (byte)(PeriodToNote(period) + 1);
                                ModEffect(d[o + 2] & 0x0F, d[o + 3], ref cell, st);
                                pat.Cells[r * 8 + half * 4 + c] = cell;
                            }
                        pos += 64 * 4 * 4;
                    }
                }
                else
                {
                    for (int r = 0; r < 64; r++)
                        for (int c = 0; c < nch; c++)
                        {
                            int o = pos + (r * nch + c) * 4;
                            if (o + 3 >= d.Length) continue;
                            int ins = (d[o] & 0xF0) | (d[o + 2] >> 4);
                            int period = ((d[o] & 0x0F) << 8) | d[o + 1];
                            var cell = new Cell { Instrument = (byte)ins };
                            if (period > 0) cell.Note = (byte)(PeriodToNote(period) + 1);
                            ModEffect(d[o + 2] & 0x0F, d[o + 3], ref cell, st);
                            pat.Cells[r * nch + c] = cell;
                        }
                    pos += 64 * nch * 4;
                }
                m.Patterns.Add(pat);
            }

            for (int i = 0; i < nsamp; i++)
            {
                var s = m.Samples[i];
                s.Data = Pcm8(d, pos, lens[i], true);
                pos += lens[i];
                if (s.Loop) s.Loop = FixLoop(s.Data.Length, ref s.LoopStart, ref s.LoopEnd);
            }

            m.Pan = new int[nch];
            for (int c = 0; c < nch; c++)
                m.Pan[c] = ((c & 3) == 0 || (c & 3) == 3) ? 64 : 192;  // LRRL, softened for headphones
            return m;
        }
    }

    // ===================================================================== S3M
    static class S3mLoader
    {
        public static Module Load(byte[] d)
        {
            var m = new Module { Format = ModuleFormat.S3m };
            m.Title = Str(d, 0, 28);
            int ordNum = U16LE(d, 0x20), insNum = U16LE(d, 0x22), patNum = U16LE(d, 0x24);
            int flags = U16LE(d, 0x26), cwt = U16LE(d, 0x28), ffi = U16LE(d, 0x2A);
            m.GlobalVolume = Math.Min(64, U8(d, 0x30)) * 2;
            m.InitialSpeed = U8(d, 0x31) == 0 ? 6 : d[0x31];
            m.InitialTempo = U8(d, 0x32) < 33 ? 125 : d[0x32];
            bool stereo = (U8(d, 0x33) & 0x80) != 0;
            bool defPan = U8(d, 0x35) == 252;
            m.FastVolSlides = (flags & 0x40) != 0 || cwt == 0x1300;
            m.FormatName = "Scream Tracker 3 (S3M)";
            int tracker = cwt >> 12;
            m.Tracker = tracker == 1 ? $"Scream Tracker {(cwt >> 8) & 0xF}.{cwt & 0xFF:X2}"
                      : tracker == 2 ? "Imago Orpheus" : tracker == 3 ? "Impulse Tracker"
                      : tracker == 4 ? "Schism Tracker" : tracker == 5 ? "OpenMPT" : $"Tracker 0x{cwt:X4}";

            var map = new int[32];
            int nch = 0;
            var pans = new List<int>();
            for (int c = 0; c < 32; c++)
            {
                int cs = U8(d, 0x40 + c);
                if (cs < 16) { map[c] = nch++; pans.Add(!stereo ? 128 : cs < 8 ? 64 : 192); }
                else map[c] = -1;
            }
            if (nch == 0) { nch = 1; pans.Add(128); }
            m.Channels = nch;

            int o = 0x60;
            for (int i = 0; i < ordNum; i++)
            {
                int ord = U8(d, o + i);
                if (ord == 255) break;
                m.Orders.Add(ord == 254 ? -1 : ord);
            }
            o += ordNum;
            var insPtr = new int[insNum];
            for (int i = 0; i < insNum; i++) insPtr[i] = U16LE(d, o + i * 2) * 16;
            o += insNum * 2;
            var patPtr = new int[patNum];
            for (int i = 0; i < patNum; i++) patPtr[i] = U16LE(d, o + i * 2) * 16;
            o += patNum * 2;
            if (defPan && stereo)
                for (int c = 0; c < 32; c++)
                {
                    if (map[c] < 0) continue;
                    int pv = U8(d, o + c);
                    if ((pv & 0x20) != 0) pans[map[c]] = (pv & 0xF) * 256 / 15;
                }
            m.Pan = pans.ToArray();

            for (int i = 0; i < insNum; i++)
            {
                int p = insPtr[i];
                var s = new Sample();
                m.Samples.Add(s);
                if (p + 0x50 > d.Length) continue;
                s.Name = Str(d, p + 0x30, 28);
                if (d[p] != 1) continue;
                long dataPtrL = (((long)d[p + 0x0D] << 16) | (uint)U16LE(d, p + 0x0E)) * 16L;
                int dataPtr = dataPtrL > d.Length ? d.Length : (int)dataPtrL;
                int len = U32LE(d, p + 0x10);
                s.LoopStart = U32LE(d, p + 0x14); s.LoopEnd = U32LE(d, p + 0x18);
                s.Volume = Math.Min(64, (int)d[p + 0x1C]);
                int sf = d[p + 0x1F];
                int c2 = U32LE(d, p + 0x20);
                s.BaseFreq = c2 == 0 ? 8363 : c2;
                bool signed = ffi == 1;
                s.Data = (sf & 4) != 0 ? Pcm16(d, dataPtr, len, signed) : Pcm8(d, dataPtr, len, signed);
                s.Loop = (sf & 1) != 0 && FixLoop(s.Data.Length, ref s.LoopStart, ref s.LoopEnd);
            }

            for (int pi = 0; pi < patNum; pi++)
            {
                var pat = EmptyPattern(64, nch);
                int p = patPtr[pi];
                if (p > 0 && p + 2 < d.Length)
                {
                    int q = p + 2, end = Math.Min(d.Length, p + 2 + U16LE(d, p));
                    int row = 0;
                    while (row < 64 && q < end)
                    {
                        int what = d[q++];
                        if (what == 0) { row++; continue; }
                        int ch = map[what & 31];
                        var cell = new Cell();
                        if ((what & 32) != 0 && q + 1 < end)
                        {
                            int note = d[q++];
                            cell.Instrument = d[q++];
                            if (note == 254) cell.Note = Cell.NoteCut;
                            else if (note < 254) cell.Note = (byte)((note >> 4) * 12 + (note & 0xF) + 1);
                        }
                        if ((what & 64) != 0 && q < end)
                        {
                            int v = d[q++];
                            if (v <= 64) { cell.VolCmd = VolCmd.SetVolume; cell.VolParam = (byte)v; }
                        }
                        if ((what & 128) != 0 && q + 1 < end)
                        {
                            int cmd = d[q++], info = d[q++];
                            S3mEffect(cmd, info, ref cell, false);
                        }
                        if (ch >= 0) pat.Cells[row * nch + ch] = cell;
                    }
                }
                m.Patterns.Add(pat);
            }
            return m;
        }
    }

    // ===================================================================== STM (Scream Tracker 2)
    static class StmLoader
    {
        public static Module Load(byte[] d)
        {
            var m = new Module { Format = ModuleFormat.Stm, Channels = 4 };
            m.Title = Str(d, 0, 20);
            m.Tracker = Str(d, 20, 8);
            m.FormatName = "Scream Tracker 2 (STM)";
            int verMaj = U8(d, 30), verMin = U8(d, 31);
            int tempo = U8(d, 32);
            if (verMaj * 100 + verMin < 210) tempo = ((tempo / 10) << 4) + tempo % 10;
            m.InitialSpeed = Math.Max(1, tempo >> 4);
            m.InitialTempo = 125;
            int patNum = U8(d, 33);
            m.GlobalVolume = Math.Min(64, U8(d, 34)) * 2;
            m.Pan = new[] { 64, 192, 64, 192 };

            var dataOff = new int[31];
            var lens = new int[31];
            for (int i = 0; i < 31; i++)
            {
                int o = 48 + i * 32;
                var s = new Sample { Name = Str(d, o, 12) };
                dataOff[i] = U16LE(d, o + 14) * 16;
                lens[i] = U16LE(d, o + 16);
                s.LoopStart = U16LE(d, o + 18);
                s.LoopEnd = U16LE(d, o + 20);
                s.Volume = Math.Min(64, U8(d, o + 22));
                int c2 = U16LE(d, o + 24);
                s.BaseFreq = c2 == 0 ? 8363 : c2;
                s.Loop = s.LoopEnd != 0xFFFF && s.LoopEnd > s.LoopStart;
                m.Samples.Add(s);
            }

            for (int i = 0; i < 128; i++)
            {
                int ord = U8(d, 1040 + i);
                if (ord >= 99 || ord >= patNum) break;
                m.Orders.Add(ord);
            }

            int pos = 1168;
            for (int p = 0; p < patNum; p++)
            {
                var pat = EmptyPattern(64, 4);
                for (int r = 0; r < 64; r++)
                    for (int c = 0; c < 4; c++, pos += 4)
                    {
                        if (pos + 3 >= d.Length) continue;
                        int b0 = d[pos], b1 = d[pos + 1], b2 = d[pos + 2], b3 = d[pos + 3];
                        var cell = new Cell();
                        if (b0 == 254) cell.Note = Cell.NoteCut;
                        else if (b0 < 251) cell.Note = (byte)((b0 >> 4) * 12 + (b0 & 0xF) + 24 + 1);
                        if (b0 < 251 || b0 == 254)
                        {
                            cell.Instrument = (byte)(b1 >> 3);
                            int vol = (b1 & 7) | ((b2 & 0xF0) >> 1);
                            if (vol <= 64) { cell.VolCmd = VolCmd.SetVolume; cell.VolParam = (byte)vol; }
                            int cmd = b2 & 0xF;
                            S3mEffect(cmd, b3, ref cell, false);
                            if (cmd == 1) { cell.Effect = (b3 >> 4) > 0 ? Fx.Speed : Fx.None; cell.Param = (byte)(b3 >> 4); }
                        }
                        else if (b0 == 251 || b0 == 252 || b0 == 253) { /* empty */ }
                        pat.Cells[r * 4 + c] = cell;
                    }
                m.Patterns.Add(pat);
            }

            for (int i = 0; i < 31; i++)
            {
                var s = m.Samples[i];
                if (lens[i] < 2 || dataOff[i] <= 0) continue;
                s.Data = Pcm8(d, dataOff[i], lens[i], true);
                if (s.Loop) s.Loop = FixLoop(s.Data.Length, ref s.LoopStart, ref s.LoopEnd);
            }
            return m;
        }
    }

    // ===================================================================== MTM (MultiTracker)
    static class MtmLoader
    {
        public static Module Load(byte[] d)
        {
            var m = new Module { Format = ModuleFormat.Mtm, AmigaClock = true };
            m.FormatName = $"MultiTracker (MTM v{U8(d, 3) >> 4}.{U8(d, 3) & 0xF})";
            m.Title = Str(d, 4, 20);
            int numTracks = U16LE(d, 24), lastPat = U8(d, 26), lastOrd = U8(d, 27);
            int commentLen = U16LE(d, 28), numSamples = U8(d, 30);
            int rows = U8(d, 32); if (rows == 0 || rows > 64) rows = 64;
            int nch = Math.Max(1, Math.Min(32, U8(d, 33)));
            m.Channels = nch;
            m.Pan = new int[nch];
            for (int c = 0; c < nch; c++) m.Pan[c] = (U8(d, 34 + c) & 0xF) * 256 / 15;

            int o = 66;
            var lens = new int[numSamples];
            var is16 = new bool[numSamples];
            for (int i = 0; i < numSamples; i++, o += 37)
            {
                var s = new Sample { Name = Str(d, o, 22) };
                lens[i] = U32LE(d, o + 22);
                s.LoopStart = U32LE(d, o + 26);
                s.LoopEnd = U32LE(d, o + 30);
                s.Finetune = (((sbyte)U8(d, o + 34)) & 0xF ^ 8) - 8;
                s.Volume = Math.Min(64, U8(d, o + 35));
                is16[i] = (U8(d, o + 36) & 1) != 0;
                if (is16[i]) { s.LoopStart /= 2; s.LoopEnd /= 2; }
                s.Loop = s.LoopEnd > s.LoopStart + 2;
                m.Samples.Add(s);
            }
            for (int i = 0; i <= lastOrd; i++) m.Orders.Add(U8(d, o + i));
            o += 128;

            int trackBase = o;
            int trackSize = rows * 3;
            o += numTracks * trackSize;
            for (int p = 0; p <= lastPat; p++)
            {
                var pat = EmptyPattern(rows, nch);
                for (int c = 0; c < 32; c++)
                {
                    int t = U16LE(d, o + (p * 32 + c) * 2);
                    if (c >= nch || t == 0 || t > numTracks) continue;
                    int tb = trackBase + (t - 1) * trackSize;
                    for (int r = 0; r < rows; r++)
                    {
                        int q = tb + r * 3;
                        if (q + 2 >= d.Length) break;
                        int b0 = d[q], b1 = d[q + 1], b2 = d[q + 2];
                        var cell = new Cell();
                        int note = b0 >> 2;
                        if (note > 0) cell.Note = (byte)(note + 12 + 1);
                        cell.Instrument = (byte)(((b0 & 3) << 4) | (b1 >> 4));
                        ModEffect(b1 & 0xF, b2, ref cell);
                        pat.Cells[r * nch + c] = cell;
                    }
                }
                m.Patterns.Add(pat);
            }
            o += (lastPat + 1) * 64;
            if (commentLen > 0)
            {
                var sb = new System.Text.StringBuilder();
                for (int i = 0; i < commentLen; i += 40) sb.AppendLine(Str(d, o + i, Math.Min(40, commentLen - i)));
                m.Message = sb.ToString().TrimEnd();
            }
            o += commentLen;
            for (int i = 0; i < numSamples; i++)
            {
                var s = m.Samples[i];
                s.Data = is16[i] ? Pcm16(d, o, lens[i] / 2, true) : Pcm8(d, o, lens[i], false);
                if (lens[i] >= 0 && o <= d.Length - lens[i]) o += lens[i];
                else o = d.Length;
                if (s.Loop) s.Loop = FixLoop(s.Data.Length, ref s.LoopStart, ref s.LoopEnd);
            }
            return m;
        }
    }

    // ===================================================================== 669 (Composer 669 / UNIS 669)
    static class Loader669
    {
        public static Module Load(byte[] d)
        {
            bool unis = Ascii(d, 0, 2) == "JN";
            var m = new Module { Format = ModuleFormat.Six69, Channels = 8 };
            m.FormatName = unis ? "UNIS 669 (Extended 669)" : "Composer 669";
            var msg = new[] { Str(d, 2, 36), Str(d, 38, 36), Str(d, 74, 36) };
            m.Title = msg[0].Trim();
            m.Message = string.Join(Environment.NewLine, msg).Trim();
            int numSamples = U8(d, 110), numPatterns = U8(d, 111);
            m.InitialSpeed = 4;
            m.InitialTempo = 78;   // Composer 669 runs at a fixed ~32 Hz tick rate
            m.Pan = new int[8];
            for (int c = 0; c < 8; c++) m.Pan[c] = (c & 1) == 0 ? 64 : 192;

            for (int i = 0; i < 128; i++)
            {
                int ord = U8(d, 113 + i);
                if (ord == 0xFF) break;
                if (ord < numPatterns) m.Orders.Add(ord);
            }

            int o = 497;
            var lens = new int[numSamples];
            for (int i = 0; i < numSamples; i++, o += 25)
            {
                var s = new Sample { Name = Str(d, o, 13), BaseFreq = 8363 };
                lens[i] = U32LE(d, o + 13);
                s.LoopStart = U32LE(d, o + 17);
                s.LoopEnd = U32LE(d, o + 21);
                s.Loop = s.LoopEnd <= lens[i] && s.LoopEnd > s.LoopStart + 2;
                m.Samples.Add(s);
            }

            for (int p = 0; p < numPatterns; p++)
            {
                int breakRow = Math.Min(63, U8(d, 369 + p));
                var pat = EmptyPattern(breakRow + 1, 8);
                pat.InitialSpeed = Math.Max(1, U8(d, 241 + p));
                for (int r = 0; r <= breakRow; r++)
                    for (int c = 0; c < 8; c++)
                    {
                        int q = o + (r * 8 + c) * 3;
                        if (q + 2 >= d.Length) continue;
                        int b0 = d[q], b1 = d[q + 1], b2 = d[q + 2];
                        var cell = new Cell();
                        if (b0 < 0xFE)
                        {
                            cell.Note = (byte)((b0 >> 2) + 24 + 1);
                            cell.Instrument = (byte)((((b0 & 3) << 4) | (b1 >> 4)) + 1);
                        }
                        if (b0 <= 0xFE)
                        {
                            cell.VolCmd = VolCmd.SetVolume;
                            cell.VolParam = (byte)(((b1 & 0xF) * 64 + 8) / 15);
                        }
                        if (b2 != 0xFF)
                        {
                            int cmd = b2 >> 4, val = b2 & 0xF;
                            switch (cmd)
                            {
                                case 0: cell.Effect = Fx.PortaUp; cell.Param = (byte)val; break;
                                case 1: cell.Effect = Fx.PortaDown; cell.Param = (byte)val; break;
                                case 2: cell.Effect = Fx.TonePorta; cell.Param = (byte)val; break;
                                case 3: cell.Effect = Fx.FinePortaUp; cell.Param = 1; break;   // "frequency adjust"
                                case 4: cell.Effect = Fx.Vibrato; cell.Param = (byte)(0x10 | val); break;
                                case 5: if (val > 0) { cell.Effect = Fx.Speed; cell.Param = (byte)val; } break;
                                case 6: if (unis) { cell.Effect = Fx.Panning; cell.Param = (byte)(val * 17); } break;
                                case 7: if (unis) { cell.Effect = Fx.Retrig; cell.Param = (byte)val; } break;
                            }
                        }
                        pat.Cells[r * 8 + c] = cell;
                    }
                m.Patterns.Add(pat);
                o += 64 * 8 * 3;
            }

            for (int i = 0; i < numSamples; i++)
            {
                var s = m.Samples[i];
                s.Data = Pcm8(d, o, lens[i], false);
                if (lens[i] >= 0 && o <= d.Length - lens[i]) o += lens[i];
                else o = d.Length;
                if (s.Loop) s.Loop = FixLoop(s.Data.Length, ref s.LoopStart, ref s.LoopEnd);
            }
            return m;
        }
    }
}

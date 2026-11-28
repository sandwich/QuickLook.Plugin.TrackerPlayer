using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace QuickLook.Plugin.TrackerPlayer
{
    public enum ModuleFormat { Mod, S3m, Xm, It, Six69, Stm, Mtm }

    // Unified effect set. Every loader translates its native commands into these.
    public enum Fx : byte
    {
        None, Arpeggio, PortaUp, PortaDown, TonePorta, Vibrato, TonePortaVol, VibratoVol,
        Tremolo, Panning, Offset, VolSlide, Jump, SetVolume, Break, Speed, Tempo,
        FinePortaUp, FinePortaDown, ExtraFinePortaUp, ExtraFinePortaDown, PatternLoop,
        Retrig, FineVolUp, FineVolDown, NoteCut, NoteDelay, PatternDelay, GlobalVolume,
        Tremor, FineVibrato, VibratoWave, TremoloWave, Finetune, RetrigVolSlide, SpeedTempo,
        KeyOff, SetEnvPos, PanSlide, GlobalVolSlide, ChannelVolume, ChannelVolSlide,
        Panbrello, PanbrelloWave, TempoSlide, FinePatternDelay, NnaControl, HighOffset
    }

    public enum VolCmd : byte
    {
        None, SetVolume, SlideUp, SlideDown, FineUp, FineDown, VibSpeed, VibDepth,
        SetPan, PanSlideLeft, PanSlideRight, TonePorta, PortaUp, PortaDown
    }

    public sealed class Envelope
    {
        public bool Enabled, Loop, Sustain;
        public int LoopStart, LoopEnd, SusStart, SusEnd;  // point indices
        public int[] Ticks = new int[0];
        public int[] Values = new int[0];                 // vol: 0..64; pan/pitch: -32..32
        public bool IsFilter;
        public int Count => Ticks.Length;
    }

    public sealed class Instrument
    {
        public string Name = "";
        public int[] SampleMap = new int[120];  // note -> global sample index, -1 = none
        public int[] NoteMap = new int[120];    // note -> played note
        public Envelope VolEnv = new Envelope(), PanEnv = new Envelope(), PitchEnv = new Envelope();
        public int FadeOut;                     // subtracted from 65536-scale fade value per tick
        public int GlobalVolume = 128;          // 0..128
        public int DefaultPan = -1;             // 0..256, -1 = none
        public int Nna, Dct, Dca;
        public int AutoVibType, AutoVibSweep, AutoVibDepth, AutoVibRate;   // XM keeps these per instrument
        public bool HasAutoVib;

        public Instrument()
        {
            for (int i = 0; i < 120; i++) { SampleMap[i] = -1; NoteMap[i] = i; }
        }
    }

    public sealed class Sample
    {
        public string Name = "";
        public float[] Data = new float[0];
        public int LoopStart, LoopEnd;     // frames; LoopEnd exclusive
        public bool Loop, PingPong;
        public bool SusLoop, SusPingPong;
        public int SusStart, SusEnd;
        public int Volume = 64;            // 0..64
        public int GlobalVolume = 64;      // 0..64
        public int Pan = -1;               // 0..256, -1 = none
        public int Finetune;               // MOD-style -8..7 (Amiga MOD path only)
        public double BaseFreq = 8363;     // playback rate at note 48 (C-4)
        public int VibType, VibSweep, VibDepth, VibRate;
    }

    public struct Cell
    {
        public const byte NoteOff = 255, NoteCut = 254, NoteFade = 253;
        public byte Note;        // 0 = none, 1..120 = note+1 (48 = C-4 middle), or one of the constants above
        public byte Instrument;  // 0 = none, else 1-based
        public VolCmd VolCmd;
        public byte VolParam;
        public Fx Effect;
        public byte Param;
    }

    public sealed class Pattern
    {
        public int Rows;
        public Cell[] Cells;           // Rows * Channels
        public int InitialSpeed = -1;  // 669: per-pattern speed
    }

    public sealed class Module
    {
        public ModuleFormat Format;
        public string FormatName = "", Title = "", Tracker = "", Message = "";
        public int Channels;
        public List<Sample> Samples = new List<Sample>();
        public List<Instrument> Instruments;   // null = sample mode
        public List<Pattern> Patterns = new List<Pattern>();
        public List<int> Orders = new List<int>();  // -1 = skip marker
        public int InitialSpeed = 6, InitialTempo = 125;
        public int GlobalVolume = 128;  // 0..128
        public double MixGain = 1.0;
        public int[] Pan;               // per channel, 0..256
        public int[] ChannelVolume;     // per channel, 0..64
        public bool LinearSlides, FastVolSlides, AmigaClock, ItOldEffects, ItLinkG;

        public bool IsXm => Format == ModuleFormat.Xm;
        public bool IsIt => Format == ModuleFormat.It;
        public bool S3mStyle => Format == ModuleFormat.S3m || Format == ModuleFormat.Stm || Format == ModuleFormat.It;

        public static readonly string[] Extensions = { ".mod", ".s3m", ".xm", ".it", ".669", ".stm", ".mtm" };

        public static bool Sniff(string path)
        {
            try
            {
                using (var fs = File.OpenRead(path))
                {
                    var h = new byte[1084];
                    int n = fs.Read(h, 0, h.Length);
                    string ext = Path.GetExtension(path).ToLowerInvariant();
                    switch (ext)
                    {
                        case ".s3m": return n >= 0x30 && Ascii(h, 0x2C, 4) == "SCRM";
                        case ".xm": return n >= 60 && Ascii(h, 0, 17) == "Extended Module: ";
                        case ".it": return n >= 0xC0 && Ascii(h, 0, 4) == "IMPM";
                        case ".669": return n >= 497 && (Ascii(h, 0, 2) == "if" || Ascii(h, 0, 2) == "JN") && h[110] <= 64 && h[111] <= 128;
                        case ".stm": return n >= 48 && h[28] == 0x1A && h[29] == 2;
                        case ".mtm": return n >= 66 && Ascii(h, 0, 3) == "MTM";
                        case ".mod":
                            if (n >= 1084 && ModLoader.ChannelsFromTag(Ascii(h, 1080, 4)) > 0) return true;
                            return ModLoader.LooksLikeSoundtracker(h, n, fs.Length);
                    }
                    return false;
                }
            }
            catch { return false; }
        }

        public static Module Load(string path)
        {
            var d = File.ReadAllBytes(path);
            Module m;
            if (d.Length >= 0x30 && Ascii(d, 0x2C, 4) == "SCRM") m = S3mLoader.Load(d);
            else if (d.Length >= 60 && Ascii(d, 0, 17) == "Extended Module: ") m = XmLoader.Load(d);
            else if (d.Length >= 0xC0 && Ascii(d, 0, 4) == "IMPM") m = ItLoader.Load(d);
            else if (d.Length >= 66 && Ascii(d, 0, 3) == "MTM") m = MtmLoader.Load(d);
            else if (d.Length >= 497 && (Ascii(d, 0, 2) == "if" || Ascii(d, 0, 2) == "JN")
                     && Path.GetExtension(path).Equals(".669", StringComparison.OrdinalIgnoreCase)) m = Loader669.Load(d);
            else if (d.Length >= 48 && d[28] == 0x1A && d[29] == 2
                     && Path.GetExtension(path).Equals(".stm", StringComparison.OrdinalIgnoreCase)) m = StmLoader.Load(d);
            else if ((d.Length >= 1084 && ModLoader.ChannelsFromTag(Ascii(d, 1080, 4)) > 0)
                     || ModLoader.LooksLikeSoundtracker(d, d.Length, d.Length)) m = ModLoader.Load(d);
            else throw new InvalidDataException("Unsupported or unrecognized tracker module format.");

            if (m.Pan == null) { m.Pan = new int[m.Channels]; for (int i = 0; i < m.Channels; i++) m.Pan[i] = 128; }
            if (m.ChannelVolume == null) { m.ChannelVolume = new int[m.Channels]; for (int i = 0; i < m.Channels; i++) m.ChannelVolume[i] = 64; }
            return m;
        }

        // ------------------------------------------------------------ helpers for loaders

        internal static readonly int[] PeriodTable = { 1712, 1616, 1524, 1440, 1356, 1280, 1208, 1140, 1076, 1016, 960, 907 };

        internal static string Ascii(byte[] d, int off, int len)
        {
            if (off + len > d.Length) return "";
            return Encoding.ASCII.GetString(d, off, len);
        }

        internal static string Str(byte[] d, int off, int len)
        {
            if (off >= d.Length || off < 0) return "";
            len = Math.Min(len, d.Length - off);
            var sb = new StringBuilder();
            for (int i = 0; i < len; i++)
            {
                byte b = d[off + i];
                if (b == 0) break;
                sb.Append(b < 32 ? ' ' : (char)b);
            }
            return sb.ToString().TrimEnd();
        }

        internal static int U16BE(byte[] d, int o) => o >= 0 && o + 1 < d.Length ? (d[o] << 8) | d[o + 1] : 0;
        internal static int U16LE(byte[] d, int o) => o >= 0 && o + 1 < d.Length ? d[o] | (d[o + 1] << 8) : 0;
        internal static int U32LE(byte[] d, int o) => o >= 0 && o + 3 < d.Length ? d[o] | (d[o + 1] << 8) | (d[o + 2] << 16) | (d[o + 3] << 24) : 0;
        internal static int U8(byte[] d, int o) => o >= 0 && o < d.Length ? d[o] : 0;

        internal static Pattern EmptyPattern(int rows, int channels)
        {
            return new Pattern { Rows = rows, Cells = new Cell[rows * channels] };
        }

        /// <summary>8-bit PCM to float. signed: two's complement; else offset-binary.</summary>
        internal static float[] Pcm8(byte[] d, int off, int len, bool signed, bool delta = false)
        {
            if (off < 0 || off >= d.Length || len <= 0) return new float[0];
            len = Math.Min(len, d.Length - off);
            var r = new float[len];
            int acc = 0;
            for (int i = 0; i < len; i++)
            {
                int v = d[off + i];
                if (delta) { acc = (sbyte)(acc + v); r[i] = acc / 128f; }
                else r[i] = (signed ? (sbyte)v : v - 128) / 128f;
            }
            return r;
        }

        internal static float[] Pcm16(byte[] d, int off, int frames, bool signed, bool delta = false)
        {
            if (off < 0 || off >= d.Length || frames <= 0) return new float[0];
            frames = Math.Min(frames, (d.Length - off) / 2);
            var r = new float[frames];
            int acc = 0;
            for (int i = 0; i < frames; i++)
            {
                int v = U16LE(d, off + i * 2);
                if (delta) { acc = (short)(acc + v); r[i] = acc / 32768f; }
                else r[i] = (signed ? (short)v : v - 32768) / 32768f;
            }
            return r;
        }

        /// <summary>Clamp a loop to the sample data; returns false if the loop is unusable.</summary>
        internal static bool FixLoop(int len, ref int start, ref int end)
        {
            if (start < 0) start = 0;
            if (end > len) end = len;
            return end - start >= 2;
        }

        // Shared MOD-family effect translation (MOD, MTM, and XM's 0-F effects).
        internal static void ModEffect(int fx, int p, ref Cell c, bool soundtracker = false)
        {
            c.Param = (byte)p;
            switch (fx)
            {
                case 0x0: c.Effect = p != 0 ? Fx.Arpeggio : Fx.None; break;
                case 0x1: c.Effect = Fx.PortaUp; break;
                case 0x2: c.Effect = Fx.PortaDown; break;
                case 0x3: c.Effect = Fx.TonePorta; break;
                case 0x4: c.Effect = Fx.Vibrato; break;
                case 0x5: c.Effect = Fx.TonePortaVol; break;
                case 0x6: c.Effect = Fx.VibratoVol; break;
                case 0x7: c.Effect = Fx.Tremolo; break;
                case 0x8: c.Effect = Fx.Panning; break;
                case 0x9: c.Effect = Fx.Offset; break;
                case 0xA: c.Effect = Fx.VolSlide; break;
                case 0xB: c.Effect = Fx.Jump; break;
                case 0xC: c.Effect = Fx.SetVolume; break;
                case 0xD: c.Effect = Fx.Break; c.Param = (byte)((p >> 4) * 10 + (p & 0xF)); break;
                case 0xF: c.Effect = soundtracker ? Fx.Speed : Fx.SpeedTempo; break;
                case 0xE:
                    int x = p >> 4, y = p & 0xF;
                    c.Param = (byte)y;
                    switch (x)
                    {
                        case 0x1: c.Effect = Fx.FinePortaUp; break;
                        case 0x2: c.Effect = Fx.FinePortaDown; break;
                        case 0x4: c.Effect = Fx.VibratoWave; break;
                        case 0x5: c.Effect = Fx.Finetune; break;
                        case 0x6: c.Effect = Fx.PatternLoop; break;
                        case 0x7: c.Effect = Fx.TremoloWave; break;
                        case 0x8: c.Effect = Fx.Panning; c.Param = (byte)(y * 17); break;
                        case 0x9: c.Effect = Fx.Retrig; break;
                        case 0xA: c.Effect = Fx.FineVolUp; break;
                        case 0xB: c.Effect = Fx.FineVolDown; break;
                        case 0xC: c.Effect = Fx.NoteCut; break;
                        case 0xD: c.Effect = Fx.NoteDelay; break;
                        case 0xE: c.Effect = Fx.PatternDelay; break;
                        default: c.Effect = Fx.None; break;
                    }
                    break;
                default: c.Effect = Fx.None; break;
            }
        }

        // Shared S3M/IT/STM letter-command translation. 'it' enables IT-only commands and semantics.
        internal static void S3mEffect(int cmd, int p, ref Cell c, bool it)
        {
            c.Param = (byte)p;
            c.Effect = Fx.None;
            if (cmd < 1 || cmd > 26) return;
            int x = p >> 4, y = p & 0xF;
            switch ((char)('A' + cmd - 1))
            {
                case 'A': if (p > 0) c.Effect = Fx.Speed; break;
                case 'B': c.Effect = Fx.Jump; break;
                case 'C': c.Effect = Fx.Break; if (!it) c.Param = (byte)(x * 10 + y); break;
                case 'D': c.Effect = Fx.VolSlide; break;
                case 'E': c.Effect = Fx.PortaDown; break;   // fine/extra-fine decoded at play time
                case 'F': c.Effect = Fx.PortaUp; break;
                case 'G': c.Effect = Fx.TonePorta; break;
                case 'H': c.Effect = Fx.Vibrato; break;
                case 'I': c.Effect = Fx.Tremor; break;
                case 'J': c.Effect = Fx.Arpeggio; break;
                case 'K': c.Effect = Fx.VibratoVol; break;
                case 'L': c.Effect = Fx.TonePortaVol; break;
                case 'M': if (it) c.Effect = Fx.ChannelVolume; break;
                case 'N': if (it) c.Effect = Fx.ChannelVolSlide; break;
                case 'O': c.Effect = Fx.Offset; break;
                case 'P': if (it) c.Effect = Fx.PanSlide; break;
                case 'Q': c.Effect = Fx.RetrigVolSlide; break;
                case 'R': c.Effect = Fx.Tremolo; break;
                case 'T':
                    if (p >= 0x20) c.Effect = Fx.Tempo;
                    else if (it) c.Effect = Fx.TempoSlide;
                    break;
                case 'U': c.Effect = Fx.FineVibrato; break;
                case 'V': c.Effect = Fx.GlobalVolume; c.Param = (byte)(it ? Math.Min(128, p) : Math.Min(128, p * 2)); break;
                case 'W': if (it) c.Effect = Fx.GlobalVolSlide; break;
                case 'X':
                    if (it) { c.Effect = Fx.Panning; }
                    else if (p <= 0x80) { c.Effect = Fx.Panning; c.Param = (byte)Math.Min(255, p * 2); }
                    break;
                case 'Y': if (it) c.Effect = Fx.Panbrello; break;
                case 'S':
                    c.Param = (byte)y;
                    switch (x)
                    {
                        case 0x2: c.Effect = Fx.Finetune; break;
                        case 0x3: c.Effect = Fx.VibratoWave; break;
                        case 0x4: c.Effect = Fx.TremoloWave; break;
                        case 0x5: if (it) c.Effect = Fx.PanbrelloWave; break;
                        case 0x6: if (it) c.Effect = Fx.FinePatternDelay; break;
                        case 0x7: if (it) c.Effect = Fx.NnaControl; break;
                        case 0x8: c.Effect = Fx.Panning; c.Param = (byte)(y * 17); break;
                        case 0xA: if (it) c.Effect = Fx.HighOffset; break;
                        case 0xB: c.Effect = Fx.PatternLoop; break;
                        case 0xC: c.Effect = Fx.NoteCut; break;
                        case 0xD: c.Effect = Fx.NoteDelay; break;
                        case 0xE: c.Effect = Fx.PatternDelay; break;
                    }
                    break;
            }
        }
    }
}

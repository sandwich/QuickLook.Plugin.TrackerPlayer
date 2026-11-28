using System;
using System.IO;
using System.Threading;
using QuickLook.Plugin.TrackerPlayer;

static class RenderTest
{
    static int Main(string[] args)
    {
        if (args.Length < 1) { Console.WriteLine("RenderTest <module> [out.wav]"); return 1; }
        Console.WriteLine("Sniff: " + Module.Sniff(args[0]));
        var m = Module.Load(args[0]);
        var subs = Renderer.FindSubSongs(m);
        int subIdx = 0;
        int.TryParse(Environment.GetEnvironmentVariable("SUBSONG"), out subIdx);
        int startOrd = subIdx >= 0 && subIdx < subs.Count ? subs[subIdx].StartOrder : 0;
        Console.WriteLine($"{m.FormatName} | '{m.Title}' | ch={m.Channels} orders={m.Orders.Count} pats={m.Patterns.Count} speed={m.InitialSpeed} tempo={m.InitialTempo}"
                          + (subs.Count > 1 ? $" | subsongs={subs.Count}" : ""));
        var r = new Renderer(m, startOrd);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        r.Run(CancellationToken.None);
        int frames = r.FramesAvailable;
        Console.WriteLine($"Rendered {frames / (double)Renderer.Rate:F2}s in {sw.ElapsedMilliseconds} ms");
        if (Environment.GetEnvironmentVariable("TRACE") == "1")
        {
            int last = -1;
            for (int f = 0; f < frames; f += Renderer.Rate / 50)
            {
                var mk = r.MarkAt(f);
                if (mk.OrderIndex != last) { Console.Write($"[{f / Renderer.Rate}s o{mk.OrderIndex}/p{mk.Pattern}@r{mk.Row}] "); last = mk.OrderIndex; }
            }
            Console.WriteLine();
        }
        var pcm = new short[frames * 2];
        r.Read(0, pcm, frames);
        long sumSq = 0; int peak = 0;
        foreach (var s in pcm) { sumSq += s * s; peak = Math.Max(peak, Math.Abs((int)s)); }
        Console.WriteLine($"RMS={Math.Sqrt(sumSq / (double)Math.Max(1, pcm.Length)):F0} peak={peak}");
        if (args.Length > 1)
        {
            using (var w = new BinaryWriter(File.Create(args[1])))
            {
                w.Write("RIFF".ToCharArray()); w.Write(36 + frames * 4); w.Write("WAVEfmt ".ToCharArray());
                w.Write(16); w.Write((short)1); w.Write((short)2); w.Write(Renderer.Rate); w.Write(Renderer.Rate * 4);
                w.Write((short)4); w.Write((short)16); w.Write("data".ToCharArray()); w.Write(frames * 4);
                foreach (var s in pcm) w.Write(s);
            }
        }
        return 0;
    }
}

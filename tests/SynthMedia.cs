// Clip SINTETICHE per il convertitore (nessun film reale, nessuna sorgente cifrata): una clip base H.264 + AAC
// codificata da Windows Media Foundation con immagini e toni generati, poi ricavate in MKV, MOV ruotato, TS/M2TS,
// AVI non compresso, WebM e varianti difettose. Il codice di scrittura e' separato dai lettori dell'app.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Brs;

namespace BrsTest
{
    public class BaseClip
    {
        public string Path;
        public int Width, Height, Fps, Frames, Rate, Channels;
        public MTrack V, A;
        public List<byte[]> VideoFrames = new List<byte[]>(), AudioFrames = new List<byte[]>();
    }

    public static class SynthMedia
    {
        // ---------------------------------------------------------------- clip base con Media Foundation
        public static BaseClip Base(string path, int w, int h, int fps, int frames, int rate = 48000, int channels = 2)
        {
            Mta.Run(() => { Encode(path, w, h, fps, frames, rate, channels); return 0; });
            BaseClip b = new BaseClip { Path = path, Width = w, Height = h, Fps = fps, Frames = frames, Rate = rate, Channels = channels };
            MediaInfo mi = IsoReader.Read(path);
            b.V = mi.Tracks.First(t => t.Kind == "video"); b.A = mi.Tracks.FirstOrDefault(t => t.Kind == "audio");
            using (FileStream fs = File.OpenRead(path))
            {
                foreach (MSample s in b.V.Samples) b.VideoFrames.Add(Conv.ReadAt(fs, s.Pos, s.Size));
                if (b.A != null) foreach (MSample s in b.A.Samples) b.AudioFrames.Add(Conv.ReadAt(fs, s.Pos, s.Size));
            }
            return b;
        }

        static void Encode(string outp, int W, int H, int fps, int frames, int rate, int ch)
        {
            Mf.Startup();
            try
            {
                IMFSinkWriter w = Mf.OpenMp4Writer(outp);
                IMFAttributes vo = Mf.NewType();
                Mf.SetGd(vo, Mf.MT_MAJOR_TYPE, Mf.Video); Mf.SetGd(vo, Mf.MT_SUBTYPE, Mf.H264);
                Mf.SetU32(vo, Mf.MT_AVG_BITRATE, Math.Max(300000, W * H * fps / 8)); Mf.SetU32(vo, Mf.MT_INTERLACE_MODE, 2);
                Mf.SetPair(vo, Mf.MT_FRAME_SIZE, W, H); Mf.SetPair(vo, Mf.MT_FRAME_RATE, fps, 1); Mf.SetPair(vo, Mf.MT_PIXEL_ASPECT_RATIO, 1, 1);
                Mf.SetU32(vo, Mf.MT_MPEG2_PROFILE, 100);
                int vs; Mf.Check(w.AddStream(vo, out vs), "AddStream video");
                IMFAttributes vi = Mf.NewType();
                Mf.SetGd(vi, Mf.MT_MAJOR_TYPE, Mf.Video); Mf.SetGd(vi, Mf.MT_SUBTYPE, Mf.NV12);
                Mf.SetU32(vi, Mf.MT_INTERLACE_MODE, 2); Mf.SetPair(vi, Mf.MT_FRAME_SIZE, W, H); Mf.SetPair(vi, Mf.MT_FRAME_RATE, fps, 1); Mf.SetPair(vi, Mf.MT_PIXEL_ASPECT_RATIO, 1, 1);
                Mf.Check(w.SetInputMediaType(vs, vi, null), "ingresso video");
                int aus = -1;
                if (ch > 0)
                {
                    IMFAttributes ao = Mf.NewType();
                    Mf.SetGd(ao, Mf.MT_MAJOR_TYPE, Mf.Audio); Mf.SetGd(ao, Mf.MT_SUBTYPE, Mf.AAC);
                    Mf.SetU32(ao, Mf.MT_AUDIO_BITS_PER_SAMPLE, 16); Mf.SetU32(ao, Mf.MT_AUDIO_SAMPLES_PER_SECOND, rate); Mf.SetU32(ao, Mf.MT_AUDIO_NUM_CHANNELS, ch);
                    Mf.SetU32(ao, Mf.MT_AUDIO_AVG_BYTES_PER_SECOND, ch > 2 ? 24000 : 16000);
                    Mf.Check(w.AddStream(ao, out aus), "AddStream audio");
                    IMFAttributes ai = Mf.NewType();
                    Mf.SetGd(ai, Mf.MT_MAJOR_TYPE, Mf.Audio); Mf.SetGd(ai, Mf.MT_SUBTYPE, Mf.PCM);
                    Mf.SetU32(ai, Mf.MT_AUDIO_BITS_PER_SAMPLE, 16); Mf.SetU32(ai, Mf.MT_AUDIO_SAMPLES_PER_SECOND, rate); Mf.SetU32(ai, Mf.MT_AUDIO_NUM_CHANNELS, ch);
                    Mf.SetU32(ai, Mf.MT_AUDIO_BLOCK_ALIGNMENT, 2 * ch); Mf.SetU32(ai, Mf.MT_AUDIO_AVG_BYTES_PER_SECOND, rate * 2 * ch);
                    Mf.Check(w.SetInputMediaType(aus, ai, null), "ingresso audio");
                }
                Mf.Check(w.BeginWriting(), "BeginWriting");
                byte[] f = new byte[W * H * 3 / 2];
                long fd = 10000000L / fps; int apf = rate / fps;
                byte[] pcm = new byte[apf * 2 * Math.Max(1, ch)]; long sn = 0;
                for (int i = 0; i < frames; i++)
                {
                    for (int y = 0; y < H; y++) for (int x = 0; x < W; x++) f[y * W + x] = (byte)(((x + i * 3) ^ (y + i)) & 0xFF);
                    int bx = (i * 7) % Math.Max(1, W - 32);
                    for (int y = 8; y < Math.Min(H, 40); y++) for (int x = bx; x < bx + 32; x++) f[y * W + x] = 235;
                    for (int j = W * H; j < f.Length; j += 2) { f[j] = (byte)(64 + (i * 2) % 128); f[j + 1] = (byte)(192 - (i * 2) % 128); }
                    IMFSample s = Mf.NewSample(f, f.Length, i * fd, fd); Mf.Check(w.WriteSample(vs, s), "frame"); Mf.Release(s);
                    if (ch > 0)
                    {
                        for (int k = 0; k < apf; k++, sn++)
                            for (int c = 0; c < ch; c++) { short v = (short)(6000 * Math.Sin(2 * Math.PI * (330 + 110 * c) * sn / rate)); pcm[(k * ch + c) * 2] = (byte)v; pcm[(k * ch + c) * 2 + 1] = (byte)(v >> 8); }
                        IMFSample sa = Mf.NewSample(pcm, pcm.Length, i * fd, fd); Mf.Check(w.WriteSample(aus, sa), "audio"); Mf.Release(sa);
                    }
                }
                Mf.Check(w.DoFinalize(), "Finalize");
                Mf.Release(w);
            }
            finally { Mf.Shutdown(); }
        }

        // ---------------------------------------------------------------- MKV (writer dell'app, tempi al ms)
        public class MkvSpec
        {
            public string Lang = "ita", AudioLang = "ita", Title = "";
            public List<string[]> Subs = new List<string[]>();   // {start ms, durata ms, testo}
            public string SubLang = "ita";
            public List<KeyValuePair<long, string>> Chapters = new List<KeyValuePair<long, string>>();
            public bool Pgs;                                      // traccia PGS fittizia (non copiabile in MP4)
        }

        public static void Mkv(string path, BaseClip b, MkvSpec spec)
        {
            using (MkvWriter w = new MkvWriter(path))
            {
                List<MkvTrackHeader> hs = new List<MkvTrackHeader>();
                hs.Add(new MkvTrackHeader { Number = 1, Uid = w.NewUid(), Type = 1, CodecId = MkvIds.Avc, CodecPrivate = b.V.Config, Width = b.Width, Height = b.Height, Default = true, DefaultDurationNs = (ulong)(1000000000L / b.Fps) });
                hs.Add(new MkvTrackHeader { Number = 2, Uid = w.NewUid(), Type = 2, CodecId = "A_AAC", CodecPrivate = b.A.Config, SampleRate = b.Rate, Channels = b.Channels, Lang = spec.AudioLang, Default = true });
                if (spec.Subs.Count > 0) hs.Add(new MkvTrackHeader { Number = 3, Uid = w.NewUid(), Type = 17, CodecId = "S_TEXT/UTF8", Lang = spec.SubLang, Name = "Italiano" });
                if (spec.Pgs) hs.Add(new MkvTrackHeader { Number = 4, Uid = w.NewUid(), Type = 17, CodecId = "S_HDMV/PGS", Lang = "eng" });
                w.VideoTrack = 1;
                if (spec.Chapters.Count > 0) { w.ChapterNames = spec.Chapters.Select(x => x.Value).ToList(); w.ChapterLang = "ita"; }
                w.Begin(spec.Title, hs, spec.Chapters.Select(x => x.Key / 1000.0).ToList());
                List<KeyValuePair<double, Action>> ev = new List<KeyValuePair<double, Action>>();
                for (int i = 0; i < b.VideoFrames.Count; i++) { int k = i; MSample s = b.V.Samples[k]; long ms = (long)Math.Round(s.Pts * 1000.0 / b.V.Timescale); ev.Add(new KeyValuePair<double, Action>(s.Dts / (double)b.V.Timescale, () => w.Write(1, ms, s.Key, b.VideoFrames[k], 1000 / b.Fps))); }
                long a0 = 0;
                for (int i = 0; i < b.AudioFrames.Count; i++) { int k = i; long ms = (long)Math.Round((a0 + i * 1024L) * 1000.0 / b.Rate); ev.Add(new KeyValuePair<double, Action>(i * 1024.0 / b.Rate, () => w.Write(2, ms, true, b.AudioFrames[k], 21))); }
                foreach (string[] s in spec.Subs) { string[] x = s; ev.Add(new KeyValuePair<double, Action>(long.Parse(x[0]) / 1000.0, () => w.WriteGroup(3, long.Parse(x[0]), Encoding.UTF8.GetBytes(x[2]), long.Parse(x[1])))); }
                if (spec.Pgs) ev.Add(new KeyValuePair<double, Action>(0.5, () => w.WriteGroup(4, 500, new byte[] { 0x16, 0, 0, 0, 0 }, 1000)));
                foreach (var e in ev.OrderBy(x => x.Key)) e.Value();
                w.Finish(b.Frames * 1000.0 / b.Fps);
            }
        }

        // ---------------------------------------------------------------- MKV "come i muxer reali" (scrittore EBML del test)
        class E
        {
            public MemoryStream M = new MemoryStream();
            public void Id(uint id) { if (id >= 0x1000000) M.WriteByte((byte)(id >> 24)); if (id >= 0x10000) M.WriteByte((byte)(id >> 16)); if (id >= 0x100) M.WriteByte((byte)(id >> 8)); M.WriteByte((byte)id); }
            public void Size(long v) { int n = 1; while (n < 8 && v >= (1L << (7 * n)) - 1) n++; ulong x = (ulong)v | (1UL << (7 * n)); for (int i = n - 1; i >= 0; i--) M.WriteByte((byte)(x >> (8 * i))); }
            public void Unknown() { M.WriteByte(0x01); for (int i = 0; i < 7; i++) M.WriteByte(0xFF); }
            public void Bin(uint id, byte[] d) { Id(id); Size(d.Length); M.Write(d, 0, d.Length); }
            public void UInt(uint id, ulong v) { int n = 1; while (n < 8 && (v >> (8 * n)) != 0) n++; Id(id); Size(n); for (int i = n - 1; i >= 0; i--) M.WriteByte((byte)(v >> (8 * i))); }
            public void Str(uint id, string s) { Bin(id, Encoding.UTF8.GetBytes(s)); }
            public void F(uint id, double v) { byte[] b = BitConverter.GetBytes(v); Array.Reverse(b); Bin(id, b); }
            public void Sub(uint id, E e) { Bin(id, e.M.ToArray()); }
        }

        public class TrackDef
        {
            public int Number, Type; public string Codec = "", Lang = "und"; public byte[] Private; public int W, H, Rate, Ch; public ulong DefDur;
            public byte[] Strip; public bool Laced;
            public int[] Colour;           // {matrix, transfer, primaries, range, maxcll, maxfall}
            public double[] Mastering;     // Rx Ry Gx Gy Bx By Wx Wy Lmax Lmin
            public byte[] Dovi; public uint DoviType;
        }
        public class FrameDef { public int Track; public long Ms; public bool Key; public byte[] Data; public long Dur = -1; }

        // Segment e cluster a dimensione sconosciuta, BlockGroup con ReferenceBlock per i frame non chiave,
        // lacing EBML per l'audio con DefaultDuration, header stripping opzionale.
        public static void MkvReal(string path, string docType, List<TrackDef> tracks, List<FrameDef> frames, List<KeyValuePair<long, string>> chapters, bool truncate = false)
        {
            E f = new E();
            E h = new E(); h.UInt(0x4286, 1); h.UInt(0x42F7, 1); h.UInt(0x42F2, 4); h.UInt(0x42F3, 8); h.Str(0x4282, docType); h.UInt(0x4287, 4); h.UInt(0x4285, 2);
            f.Sub(0x1A45DFA3, h);
            f.Id(0x18538067); f.Unknown();
            E info = new E(); info.UInt(0x2AD7B1, 1000000); info.Str(0x4D80, "test"); info.Str(0x5741, "test"); f.Sub(0x1549A966, info);
            E trs = new E();
            foreach (TrackDef t in tracks)
            {
                E te = new E(); te.UInt(0xD7, (ulong)t.Number); te.UInt(0x73C5, (ulong)(1000 + t.Number)); te.UInt(0x83, (ulong)t.Type); te.Str(0x86, t.Codec); te.Str(0x22B59C, t.Lang);
                if (t.Private != null) te.Bin(0x63A2, t.Private);
                if (t.DefDur > 0) te.UInt(0x23E383, t.DefDur);
                if (t.Type == 1)
                {
                    E v = new E(); v.UInt(0xB0, (ulong)t.W); v.UInt(0xBA, (ulong)t.H);
                    if (t.Colour != null)
                    {
                        E c = new E(); c.UInt(0x55B1, (ulong)t.Colour[0]); c.UInt(0x55BA, (ulong)t.Colour[1]); c.UInt(0x55BB, (ulong)t.Colour[2]); c.UInt(0x55B9, (ulong)t.Colour[3]);
                        c.UInt(0x55BC, (ulong)t.Colour[4]); c.UInt(0x55BD, (ulong)t.Colour[5]);
                        if (t.Mastering != null) { E m = new E(); for (int i = 0; i < 10; i++) m.F((uint)(0x55D1 + i), t.Mastering[i]); c.Sub(0x55D0, m); }
                        v.Sub(0x55B0, c);
                    }
                    te.Sub(0xE0, v);
                }
                if (t.Type == 2) { E a = new E(); a.F(0xB5, t.Rate); a.UInt(0x9F, (ulong)t.Ch); te.Sub(0xE1, a); }
                if (t.Strip != null) { E cc = new E(); cc.UInt(0x4254, 3); cc.Bin(0x4255, t.Strip); E ce = new E(); ce.Sub(0x5034, cc); E ces = new E(); ces.Sub(0x6240, ce); te.Sub(0x6D80, ces); }
                if (t.Dovi != null) { E bm = new E(); bm.Str(0x41A4, "Dolby Vision configuration"); bm.UInt(0x41E7, t.DoviType); bm.Bin(0x41ED, t.Dovi); te.Sub(0x41E4, bm); }
                trs.Sub(0xAE, te);
            }
            f.Sub(0x1654AE6B, trs);
            if (chapters != null && chapters.Count > 0)
            {
                E ed = new E(); ed.UInt(0x45BC, 77);
                foreach (var c in chapters) { E at = new E(); at.UInt(0x73C4, (ulong)(c.Key + 1)); at.UInt(0x91, (ulong)c.Key * 1000000UL); E d = new E(); d.Str(0x85, c.Value); d.Str(0x437C, "eng"); at.Sub(0x80, d); ed.Sub(0xB6, at); }
                E ch = new E(); ch.Sub(0x45B9, ed); f.Sub(0x1043A770, ch);
            }
            // un cluster per GOP (nuovo cluster a ogni keyframe video), dimensione sconosciuta; l'ordine dei frame resta
            // quello di decodifica indicato dal chiamante
            int videoTrack = tracks.First(t => t.Type == 1).Number;
            List<List<FrameDef>> groups = new List<List<FrameDef>>();
            foreach (FrameDef fr in frames)
            {
                if (groups.Count == 0 || (fr.Track == videoTrack && fr.Key && groups[groups.Count - 1].Count > 0)) groups.Add(new List<FrameDef>());
                groups[groups.Count - 1].Add(fr);
            }
            foreach (List<FrameDef> list in groups)
            {
                long cts = list.Min(x => x.Ms);
                f.Id(0x1F43B675); f.Unknown();
                f.UInt(0xE7, (ulong)cts);
                for (int i = 0; i < list.Count; i++)
                {
                    FrameDef fr = list[i];
                    TrackDef td = tracks.First(t => t.Number == fr.Track);
                    if (td.Laced)
                    {
                        // fino a 4 frame audio consecutivi in un blocco con lacing EBML
                        List<FrameDef> lace = new List<FrameDef> { fr };
                        while (lace.Count < 4 && i + 1 < list.Count && list[i + 1].Track == fr.Track) lace.Add(list[++i]);
                        E blk = new E(); blk.M.WriteByte((byte)(0x80 | fr.Track)); short rel = (short)(fr.Ms - cts); blk.M.WriteByte((byte)(rel >> 8)); blk.M.WriteByte((byte)rel);
                        byte[][] pl = lace.Select(x => Strip(x.Data, td.Strip)).ToArray();
                        if (pl.Length == 1) { blk.M.WriteByte(0x80); blk.M.Write(pl[0], 0, pl[0].Length); }
                        else
                        {
                            blk.M.WriteByte(0x80 | 0x06); blk.M.WriteByte((byte)(pl.Length - 1));
                            E sz = new E(); sz.Size(pl[0].Length); blk.M.Write(sz.M.ToArray(), 0, (int)sz.M.Length);
                            for (int k = 1; k < pl.Length - 1; k++) { long diff = pl[k].Length - pl[k - 1].Length; WriteSigned(blk.M, diff); }
                            foreach (byte[] p in pl) blk.M.Write(p, 0, p.Length);
                        }
                        f.Bin(0xA3, blk.M.ToArray());
                        continue;
                    }
                    byte[] data = Strip(fr.Data, td.Strip);
                    E b = new E(); b.M.WriteByte((byte)(0x80 | fr.Track)); short r = (short)(fr.Ms - cts); b.M.WriteByte((byte)(r >> 8)); b.M.WriteByte((byte)r);
                    if (fr.Key && fr.Dur < 0) { b.M.WriteByte(0x80); b.M.Write(data, 0, data.Length); f.Bin(0xA3, b.M.ToArray()); }
                    else
                    {
                        b.M.WriteByte(0x00); b.M.Write(data, 0, data.Length);
                        E grp = new E(); grp.Bin(0xA1, b.M.ToArray());
                        if (!fr.Key) grp.Bin(0xFB, new byte[] { 0xD6 });   // ReferenceBlock -42
                        if (fr.Dur >= 0) grp.UInt(0x9B, (ulong)fr.Dur);
                        f.Sub(0xA0, grp);
                    }
                }
            }
            byte[] all = f.M.ToArray();
            if (truncate) all = all.Take(all.Length - 37).ToArray();
            File.WriteAllBytes(path, all);
        }

        static void WriteSigned(Stream s, long v)
        {
            int n = 1; while (n < 8 && Math.Abs(v) >= (1L << (7 * n - 1)) - 1) n++;
            ulong x = (ulong)(v + ((1L << (7 * n - 1)) - 1)) | (1UL << (7 * n));
            for (int i = n - 1; i >= 0; i--) s.WriteByte((byte)(x >> (8 * i)));
        }

        static byte[] Strip(byte[] d, byte[] prefix)
        {
            if (prefix == null) return d;
            for (int i = 0; i < prefix.Length; i++) if (d[i] != prefix[i]) throw new InvalidOperationException("prefisso non presente nel frame");
            return d.Skip(prefix.Length).ToArray();
        }

        // ---------------------------------------------------------------- MP4/MOV (writer dell'app, poi ritocchi)
        public static void Mp4FromBase(string path, BaseClip b, bool mov, int rotation, string lang, List<MChapter> chapters = null)
        {
            List<Brs.OutTrack> outs = new List<Brs.OutTrack>();
            Brs.OutTrack v = new Brs.OutTrack { SrcPath = b.Path, Kind = "video", Codec = "avc", SampleEntry = "avc1", Timescale = b.V.Timescale, Width = b.Width, Height = b.Height, Config = b.V.Config, Lang = "und", Src = b.V };
            if (rotation != 0) v.Matrix = Rot.ToMatrix(rotation, b.Width, b.Height);
            foreach (MSample s in b.V.Samples) v.Samples.Add(new OSample { Dts = s.Dts, Cto = s.Cto, Dur = s.Dur, Key = s.Key, SrcPos = s.Pos, SrcSize = s.Size });
            v.MediaTime = b.V.Samples.Min(x => x.Pts);
            outs.Add(v);
            Brs.OutTrack a = new Brs.OutTrack { SrcPath = b.Path, Kind = "audio", Codec = "aac", SampleEntry = "mp4a", Timescale = b.A.Timescale, Channels = b.Channels, SampleRate = b.Rate, Config = b.A.Config, Lang = lang, AlternateGroup = 1, Src = b.A };
            foreach (MSample s in b.A.Samples) a.Samples.Add(new OSample { Dts = s.Dts, Cto = s.Cto, Dur = s.Dur, Key = true, SrcPos = s.Pos, SrcSize = s.Size });
            outs.Add(a);
            Mp4Out.Write(path, outs, chapters, null, null);
            if (mov)
            {
                byte[] d = File.ReadAllBytes(path);
                Encoding.ASCII.GetBytes("qt  ").CopyTo(d, 8);
                File.WriteAllBytes(path, d);
            }
        }

        // Sostituisce la prima occorrenza di un tipo di box (stessa lunghezza) per creare varianti difettose.
        public static void PatchFourcc(string path, string from, string to)
        {
            byte[] d = File.ReadAllBytes(path);
            byte[] f = Encoding.ASCII.GetBytes(from), t = Encoding.ASCII.GetBytes(to);
            int start = Encoding.ASCII.GetString(d).IndexOf("stsd"); if (start < 0) start = 0;   // dopo ftyp (che elenca anche "avc1" come brand)
            for (int i = start; i + 4 <= d.Length; i++)
                if (d[i] == f[0] && d[i + 1] == f[1] && d[i + 2] == f[2] && d[i + 3] == f[3]) { t.CopyTo(d, i); File.WriteAllBytes(path, d); return; }
            throw new InvalidOperationException("fourcc " + from + " non trovato");
        }

        // MP4 frammentato minimo: ftyp + moov con mvex + moof/mdat
        public static void Fragmented(string path, BaseClip b)
        {
            string tmp = path + ".base.mp4";
            Mp4FromBase(tmp, b, false, 0, "ita");
            byte[] d = File.ReadAllBytes(tmp); File.Delete(tmp);
            List<byte> o = new List<byte>(d);
            byte[] moof = { 0, 0, 0, 16, (byte)'m', (byte)'o', (byte)'o', (byte)'f', 0, 0, 0, 8, (byte)'m', (byte)'f', (byte)'h', (byte)'d' };
            o.AddRange(moof);
            File.WriteAllBytes(path, o.ToArray());
        }

        // ---------------------------------------------------------------- MPEG-TS / M2TS
        static uint Crc(byte[] d, int off, int len)
        {
            uint c = 0xFFFFFFFF;
            for (int i = off; i < off + len; i++) { c ^= (uint)d[i] << 24; for (int k = 0; k < 8; k++) c = (c & 0x80000000) != 0 ? (c << 1) ^ 0x04C11DB7 : c << 1; }
            return c;
        }

        class TsW
        {
            public readonly MemoryStream O = new MemoryStream(); readonly Dictionary<int, int> cc = new Dictionary<int, int>(); public bool M2ts; long ats;
            void Packet(byte[] p)
            {
                if (M2ts) { ats += 2000; uint a = (uint)(ats & 0x3FFFFFFF); O.WriteByte((byte)(a >> 24)); O.WriteByte((byte)(a >> 16)); O.WriteByte((byte)(a >> 8)); O.WriteByte((byte)a); }
                O.Write(p, 0, 188);
            }
            int Cc(int pid) { int c; cc.TryGetValue(pid, out c); cc[pid] = (c + 1) & 15; return c; }
            public void Psi(int pid, byte[] section)
            {
                byte[] p = Enumerable.Repeat((byte)0xFF, 188).ToArray();
                p[0] = 0x47; p[1] = (byte)(0x40 | (pid >> 8)); p[2] = (byte)pid; p[3] = (byte)(0x10 | Cc(pid)); p[4] = 0;
                Buffer.BlockCopy(section, 0, p, 5, section.Length);
                Packet(p);
            }
            public void Pes(int pid, byte[] pes, long pcr)
            {
                int pos = 0; bool first = true;
                while (pos < pes.Length)
                {
                    byte[] p = new byte[188]; p[0] = 0x47; p[1] = (byte)((first ? 0x40 : 0) | (pid >> 8)); p[2] = (byte)pid;
                    List<byte> af = null;   // adaptation field completo (byte di lunghezza incluso)
                    if (first && pcr >= 0)
                    {
                        long b = pcr;
                        af = new List<byte> { 7, 0x10, (byte)(b >> 25), (byte)(b >> 17), (byte)(b >> 9), (byte)(b >> 1), (byte)(((b & 1) << 7) | 0x7E), 0 };
                    }
                    int left = pes.Length - pos;
                    int room = 184 - (af == null ? 0 : af.Count);
                    if (left < room)
                    {
                        int stuff = room - left;
                        if (af == null)
                        {
                            af = new List<byte> { (byte)(stuff - 1) };
                            if (stuff > 1) { af.Add(0x00); for (int k = 2; k < stuff; k++) af.Add(0xFF); }
                        }
                        else { for (int k = 0; k < stuff; k++) af.Add(0xFF); af[0] = (byte)(af.Count - 1); }
                        room = left;
                    }
                    p[3] = (byte)((af != null ? 0x30 : 0x10) | Cc(pid));
                    int hdr = 4;
                    if (af != null) { for (int k = 0; k < af.Count; k++) p[4 + k] = af[k]; hdr += af.Count; }
                    int n = Math.Min(188 - hdr, left);
                    Buffer.BlockCopy(pes, pos, p, hdr, n);
                    pos += n; first = false;
                    Packet(p);
                }
            }
        }

        static byte[] PesHdr(int sid, byte[] payload, long pts, long dts)
        {
            bool both = dts >= 0 && dts != pts;
            int hl = both ? 10 : 5;
            List<byte> h = new List<byte> { 0, 0, 1, (byte)sid };
            int len = sid >= 0xE0 && sid <= 0xEF ? 0 : 3 + hl + payload.Length;
            h.Add((byte)(len >> 8)); h.Add((byte)len);
            h.Add(0x80); h.Add((byte)(both ? 0xC0 : 0x80)); h.Add((byte)hl);
            Action<int, long> ts = (pfx, v) => { h.Add((byte)((pfx << 4) | (int)((v >> 29) & 0x0E) | 1)); h.Add((byte)(v >> 22)); h.Add((byte)(((v >> 14) & 0xFE) | 1)); h.Add((byte)(v >> 7)); h.Add((byte)(((v << 1) & 0xFE) | 1)); };
            ts(both ? 3 : 2, pts); if (both) ts(1, dts);
            h.AddRange(payload);
            return h.ToArray();
        }

        public static byte[] AnnexB(byte[] lenPrefixed, byte[] avcC, bool key)
        {
            List<byte> o = new List<byte> { 0, 0, 0, 1, 0x09, 0xF0 };   // AUD
            if (key)
            {
                int p = 5; int nsps = avcC[p++] & 31;
                for (int i = 0; i < nsps; i++) { int l = (avcC[p] << 8) | avcC[p + 1]; p += 2; o.AddRange(new byte[] { 0, 0, 0, 1 }); o.AddRange(avcC.Skip(p).Take(l)); p += l; }
                int npps = avcC[p++];
                for (int i = 0; i < npps; i++) { int l = (avcC[p] << 8) | avcC[p + 1]; p += 2; o.AddRange(new byte[] { 0, 0, 0, 1 }); o.AddRange(avcC.Skip(p).Take(l)); p += l; }
            }
            for (int q = 0; q < lenPrefixed.Length;)
            {
                int l = (lenPrefixed[q] << 24) | (lenPrefixed[q + 1] << 16) | (lenPrefixed[q + 2] << 8) | lenPrefixed[q + 3]; q += 4;
                int ty = lenPrefixed[q] & 31;
                if (ty != 9 && !(key && (ty == 7 || ty == 8))) { o.AddRange(new byte[] { 0, 0, 0, 1 }); o.AddRange(lenPrefixed.Skip(q).Take(l)); }
                q += l;
            }
            return o.ToArray();
        }

        public static byte[] Adts(byte[] raw, byte[] asc, int channels)
        {
            int prof = (asc[0] >> 3) - 1, sfi = ((asc[0] & 7) << 1) | (asc[1] >> 7);
            int len = raw.Length + 7;
            byte[] h = { 0xFF, 0xF1, (byte)((prof << 6) | (sfi << 2) | (channels >> 2)), (byte)(((channels & 3) << 6) | (len >> 11)), (byte)(len >> 3), (byte)(((len & 7) << 5) | 0x1F), 0xFC };
            return h.Concat(raw).ToArray();
        }

        public static void Ts(string path, BaseClip b, bool m2ts, bool dvbSubPid)
        {
            TsW w = new TsW { M2ts = m2ts };
            // PAT
            List<byte> pat = new List<byte> { 0x00, 0xB0, 0, 0x00, 0x01, 0xC1, 0, 0, 0x00, 0x01, 0xE1, 0x00 };
            pat[2] = (byte)(pat.Count - 3 + 4);
            byte[] pa = pat.ToArray(); uint c1 = Crc(pa, 0, pa.Length); pat.AddRange(new[] { (byte)(c1 >> 24), (byte)(c1 >> 16), (byte)(c1 >> 8), (byte)c1 });
            // PMT: video 0x101 (H.264), audio 0x102 (AAC ADTS), opz. sottotitoli DVB 0x103
            List<byte> pmt = new List<byte> { 0x02, 0xB0, 0, 0x00, 0x01, 0xC1, 0, 0, 0xE1, 0x01, 0xF0, 0x00 };
            pmt.AddRange(new byte[] { 0x1B, 0xE1, 0x01, 0xF0, 0x00 });
            pmt.AddRange(new byte[] { 0x0F, 0xE1, 0x02, 0xF0, 0x06, 0x0A, 0x04, (byte)'i', (byte)'t', (byte)'a', 0 });
            if (dvbSubPid) pmt.AddRange(new byte[] { 0x06, 0xE1, 0x03, 0xF0, 0x0A, 0x59, 0x08, (byte)'i', (byte)'t', (byte)'a', 0x10, 0, 1, 0, 1 });
            pmt[2] = (byte)(pmt.Count - 3 + 4);
            byte[] pm = pmt.ToArray(); uint c2 = Crc(pm, 0, pm.Length); pmt.AddRange(new[] { (byte)(c2 >> 24), (byte)(c2 >> 16), (byte)(c2 >> 8), (byte)c2 });
            long off = 90000;   // 1 s
            List<KeyValuePair<long, Action>> ev = new List<KeyValuePair<long, Action>>();
            for (int i = 0; i < b.VideoFrames.Count; i++)
            {
                MSample s = b.V.Samples[i]; long pts = off + s.Pts * 90000 / b.V.Timescale, dts = off + s.Dts * 90000 / b.V.Timescale; int k = i;
                ev.Add(new KeyValuePair<long, Action>(dts, () => w.Pes(0x101, PesHdr(0xE0, AnnexB(b.VideoFrames[k], b.V.Config, s.Key), pts + 9000, dts + 9000), dts)));
            }
            for (int i = 0; i < b.AudioFrames.Count; i++)
            {
                long pts = off + (long)i * 1024 * 90000 / b.Rate; int k = i;
                ev.Add(new KeyValuePair<long, Action>(pts, () => w.Pes(0x102, PesHdr(0xC0, Adts(b.AudioFrames[k], b.A.Config, b.Channels), pts + 9000, -1), -1)));
            }
            int n = 0;
            foreach (var e in ev.OrderBy(x => x.Key))
            {
                if (n++ % 40 == 0) { w.Psi(0, pat.ToArray()); w.Psi(0x100, pmt.ToArray()); }
                e.Value();
            }
            File.WriteAllBytes(path, w.O.ToArray());
        }

        // ---------------------------------------------------------------- AVI non compresso (RGB24) + PCM
        public static void Avi(string path, int W, int H, int fps, int frames, int rate)
        {
            MemoryStream movi = new MemoryStream(); List<byte[]> idx = new List<byte[]>();
            int frameBytes = W * H * 3; int apf = rate / fps;
            Action<string, byte[], bool> chunk = (id, data, key) =>
            {
                long off = movi.Length + 4;
                movi.Write(Encoding.ASCII.GetBytes(id), 0, 4); movi.Write(BitConverter.GetBytes(data.Length), 0, 4); movi.Write(data, 0, data.Length); if ((data.Length & 1) != 0) movi.WriteByte(0);
                byte[] e = new byte[16]; Encoding.ASCII.GetBytes(id).CopyTo(e, 0); BitConverter.GetBytes(key ? 0x10 : 0).CopyTo(e, 4); BitConverter.GetBytes((int)off).CopyTo(e, 8); BitConverter.GetBytes(data.Length).CopyTo(e, 12); idx.Add(e);
            };
            long sn = 0;
            for (int i = 0; i < frames; i++)
            {
                byte[] f = new byte[frameBytes];
                for (int y = 0; y < H; y++) for (int x = 0; x < W; x++) { int p = (y * W + x) * 3; f[p] = (byte)(x * 2 + i); f[p + 1] = (byte)(y * 2); f[p + 2] = (byte)(128 + i * 4); }
                chunk("00db", f, true);
                byte[] pcm = new byte[apf * 4];
                for (int k = 0; k < apf; k++, sn++) { short v = (short)(5000 * Math.Sin(2 * Math.PI * 440 * sn / rate)); pcm[k * 4] = (byte)v; pcm[k * 4 + 1] = (byte)(v >> 8); pcm[k * 4 + 2] = (byte)v; pcm[k * 4 + 3] = (byte)(v >> 8); }
                chunk("01wb", pcm, true);
            }
            Func<string, byte[], byte[]> ck = (id, d) => Encoding.ASCII.GetBytes(id).Concat(BitConverter.GetBytes(d.Length)).Concat(d).ToArray();
            Func<string, byte[], byte[]> list = (ty, d) => ck("LIST", Encoding.ASCII.GetBytes(ty).Concat(d).ToArray());
            MemoryStream avih = new MemoryStream(); BinaryWriter bw = new BinaryWriter(avih);
            bw.Write(1000000 / fps); bw.Write(frameBytes * fps); bw.Write(0); bw.Write(0x10); bw.Write(frames); bw.Write(0); bw.Write(2); bw.Write(frameBytes); bw.Write(W); bw.Write(H); bw.Write(new byte[16]);
            MemoryStream vh = new MemoryStream(); bw = new BinaryWriter(vh);
            bw.Write(Encoding.ASCII.GetBytes("vids")); bw.Write(Encoding.ASCII.GetBytes("DIB ")); bw.Write(0); bw.Write((short)0); bw.Write((short)0); bw.Write(0); bw.Write(1); bw.Write(fps); bw.Write(0); bw.Write(frames); bw.Write(frameBytes); bw.Write(-1); bw.Write(0); bw.Write((short)0); bw.Write((short)0); bw.Write((short)W); bw.Write((short)H);
            MemoryStream vf = new MemoryStream(); bw = new BinaryWriter(vf);
            bw.Write(40); bw.Write(W); bw.Write(H); bw.Write((short)1); bw.Write((short)24); bw.Write(0); bw.Write(frameBytes); bw.Write(0); bw.Write(0); bw.Write(0); bw.Write(0);
            MemoryStream ah = new MemoryStream(); bw = new BinaryWriter(ah);
            bw.Write(Encoding.ASCII.GetBytes("auds")); bw.Write(0); bw.Write(0); bw.Write((short)0); bw.Write((short)0); bw.Write(0); bw.Write(4); bw.Write(rate * 4); bw.Write(0); bw.Write(frames * apf); bw.Write(apf * 4); bw.Write(-1); bw.Write(4); bw.Write(new byte[8]);
            MemoryStream af = new MemoryStream(); bw = new BinaryWriter(af);
            bw.Write((short)1); bw.Write((short)2); bw.Write(rate); bw.Write(rate * 4); bw.Write((short)4); bw.Write((short)16); bw.Write((short)0);
            byte[] hdrl = list("hdrl", ck("avih", avih.ToArray()).Concat(list("strl", ck("strh", vh.ToArray()).Concat(ck("strf", vf.ToArray())).ToArray())).Concat(list("strl", ck("strh", ah.ToArray()).Concat(ck("strf", af.ToArray())).ToArray())).ToArray());
            byte[] mv = list("movi", movi.ToArray());
            byte[] ix = ck("idx1", idx.SelectMany(x => x).ToArray());
            byte[] body = Encoding.ASCII.GetBytes("AVI ").Concat(hdrl).Concat(mv).Concat(ix).ToArray();
            File.WriteAllBytes(path, ck("RIFF", body));
        }
    }
}

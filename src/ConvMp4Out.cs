// Writer MP4 (ISO BMFF) del convertitore: moov PRIMA di mdat (avvio rapido su TV/telefono), chunk interlacciati,
// stco/co64 automatico oltre 4 GB, edit list per ritardo iniziale e B-frame, matrice di rotazione, colore/HDR
// (colr nclx, mdcv, clli), Dolby Vision (dvcC/dvvC), sottotitoli tx3g e capitoli come traccia testo 'chap'.
// I campioni vengono copiati byte per byte dalla sorgente (eventuale prefisso di header stripping).
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace Brs
{
    // Campione di uscita: tempi nella timescale della traccia di uscita; dati dalla sorgente o in linea.
    public struct OSample
    {
        public long Dts, Cto, Dur;
        public bool Key;
        public long SrcPos;
        public int SrcSize;
        public byte[] Inline;
        public int OutSize(byte[] prefix) { return Inline != null ? Inline.Length : SrcSize + (prefix == null ? 0 : prefix.Length); }
    }

    public class OutTrack
    {
        public MTrack Src;
        public string SrcPath = "";
        public string Kind = "", Codec = "";
        public long Timescale = 1000;
        public List<OSample> Samples = new List<OSample>();
        public byte[] Prefix;                 // header stripping Matroska da ripristinare
        public byte[] Config;                 // avcC, hvcC, ASC, dac3, dec3
        public string SampleEntry = "";       // avc1, hvc1, mp4a, ac-3, ec-3, tx3g
        public string Lang = "und", Name = "";
        public bool Default, Forced, Enabled = true, ChapterTrack;
        public int Width, Height, DisplayWidth, DisplayHeight, ParNum, ParDen, Channels, SampleRate, BitDepth;
        public int[] Matrix;
        public MColor Color = new MColor();
        public string DoviBox = ""; public byte[] DoviRecord;
        public int AlternateGroup;
        public long EmptyEditMovie;           // ritardo iniziale (timescale del filmato)
        public long MediaTime;                // primo istante presentato (timescale della traccia)
        public List<long[]> RawEdits;         // edit list copiata cosi' com'e' (MP4 -> MP4)
        public int OutId;
        public UnitHash Hash = new UnitHash();
        public long DefaultDurationNs;
        public long CodecDelayNs;
        public List<string> Notes = new List<string>();
        public long PresentationDur
        {
            get
            {
                if (Samples.Count == 0) return 0;
                long min = long.MaxValue, max = long.MinValue;
                foreach (OSample s in Samples) { long p = s.Dts + s.Cto; if (p < min) min = p; if (p + s.Dur > max) max = p + s.Dur; }
                return max - min;
            }
        }
    }

    class Bx
    {
        public readonly MemoryStream M = new MemoryStream();
        readonly Stack<long> open = new Stack<long>();
        public void U8(int v) { M.WriteByte((byte)v); }
        public void U16(int v) { U8(v >> 8); U8(v); }
        public void U24(int v) { U8(v >> 16); U8(v >> 8); U8(v); }
        public void U32(long v) { U8((int)(v >> 24)); U8((int)(v >> 16)); U8((int)(v >> 8)); U8((int)v); }
        public void U64(long v) { U32(v >> 32); U32(v & 0xFFFFFFFF); }
        public void Fcc(string s) { foreach (char c in s) U8(c); }
        public void Bytes(byte[] b) { if (b != null) M.Write(b, 0, b.Length); }
        public void Zero(int n) { for (int i = 0; i < n; i++) U8(0); }
        public void Open(string type) { open.Push(M.Position); U32(0); Fcc(type); }
        public void Full(string type, int ver, int flags) { Open(type); U8(ver); U24(flags); }
        public void Close()
        {
            long start = open.Pop(), end = M.Position;
            long size = end - start;
            if (size > uint.MaxValue) throw new InvalidOperationException("box troppo grande");
            M.Position = start; U32(size); M.Position = end;
        }
        public byte[] ToArray() { return M.ToArray(); }
        public long Length { get { return M.Length; } }
    }

    public static class Mp4Out
    {
        class Chunk { public OutTrack T; public int First, Count; public long Offset; }

        public const long MovieTimescale = 1000;

        public static string Write(string path, List<OutTrack> tracks, List<MChapter> chapters, CancelFlag cancel, Action<double> progress)
        {
            List<OutTrack> all = new List<OutTrack>(tracks);
            OutTrack chapTrack = null;
            if (chapters != null && chapters.Count > 0)
            {
                chapTrack = ChapterTrack(chapters, tracks);
                all.Add(chapTrack);
            }
            int id = 1; foreach (OutTrack t in all) t.OutId = id++;
            // chunk interlacciati per tempo di decodifica
            List<Chunk> chunks = new List<Chunk>();
            int[] next = new int[all.Count];
            while (true)
            {
                int best = -1; double bestT = double.MaxValue;
                for (int i = 0; i < all.Count; i++)
                {
                    if (next[i] >= all[i].Samples.Count) continue;
                    double tt = all[i].Samples[next[i]].Dts / (double)all[i].Timescale;
                    if (tt < bestT) { bestT = tt; best = i; }
                }
                if (best < 0) break;
                OutTrack tr = all[best];
                Chunk c = new Chunk { T = tr, First = next[best] };
                long bytes = 0; double t0 = bestT;
                while (next[best] < tr.Samples.Count)
                {
                    OSample s = tr.Samples[next[best]];
                    if (c.Count > 0 && (s.Dts / (double)tr.Timescale - t0 >= 0.5 || bytes >= (2 << 20))) break;
                    bytes += s.OutSize(tr.Prefix); c.Count++; next[best]++;
                }
                chunks.Add(c);
            }
            long payload = 0;
            foreach (Chunk c in chunks) { c.Offset = payload; for (int i = 0; i < c.Count; i++) payload += c.T.Samples[c.First + i].OutSize(c.T.Prefix); }
            bool big = payload > 0xFFFFFFFFL - (64L << 20);
            byte[] ftyp = Ftyp(all);
            int mdatHdr = big ? 16 : 8;
            byte[] moov0 = Moov(all, chunks, 0, big, chapTrack);
            long baseOff = ftyp.Length + moov0.Length + mdatHdr;
            byte[] moov = Moov(all, chunks, baseOff, big, chapTrack);
            if (moov.Length != moov0.Length) throw new InvalidOperationException("dimensione del moov instabile");
            Dictionary<string, FileStream> srcs = new Dictionary<string, FileStream>(StringComparer.OrdinalIgnoreCase);
            try
            {
                using (FileStream o = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 4 << 20))
                {
                    o.Write(ftyp, 0, ftyp.Length);
                    o.Write(moov, 0, moov.Length);
                    byte[] h = new byte[mdatHdr];
                    if (big) { h[3] = 1; Encoding.ASCII.GetBytes("mdat").CopyTo(h, 4); long sz = payload + 16; for (int i = 0; i < 8; i++) h[8 + i] = (byte)(sz >> (56 - 8 * i)); }
                    else { long sz = payload + 8; h[0] = (byte)(sz >> 24); h[1] = (byte)(sz >> 16); h[2] = (byte)(sz >> 8); h[3] = (byte)sz; Encoding.ASCII.GetBytes("mdat").CopyTo(h, 4); }
                    o.Write(h, 0, h.Length);
                    long written = 0, lastRep = 0;
                    byte[] buf = new byte[1 << 20];
                    foreach (Chunk c in chunks)
                    {
                        if (cancel != null && cancel.IsCancelled) throw new OperationCancelled();
                        OutTrack t = c.T;
                        FileStream src = null;
                        for (int i = 0; i < c.Count; i++)
                        {
                            OSample s = t.Samples[c.First + i];
                            byte[] data;
                            if (s.Inline != null) data = s.Inline;
                            else
                            {
                                if (src == null && !srcs.TryGetValue(t.SrcPath, out src)) { src = PathUtil.OpenSource(t.SrcPath, 1 << 20); srcs[t.SrcPath] = src; }
                                int pl = t.Prefix == null ? 0 : t.Prefix.Length;
                                data = new byte[pl + s.SrcSize];
                                if (pl > 0) Buffer.BlockCopy(t.Prefix, 0, data, 0, pl);
                                if (src.Position != s.SrcPos) src.Position = s.SrcPos;
                                int g = 0; while (g < s.SrcSize) { int k = src.Read(data, pl + g, s.SrcSize - g); if (k <= 0) throw new InvalidDataException("sorgente troncata durante la copia (traccia " + t.Src.Id + ")"); g += k; }
                            }
                            t.Hash.Add(data, 0, data.Length);
                            o.Write(data, 0, data.Length);
                            written += data.Length;
                        }
                        if (progress != null && written - lastRep > (8 << 20)) { lastRep = written; progress(payload > 0 ? written / (double)payload : 1); }
                    }
                    o.Flush(true);
                    if (written != payload) throw new InvalidOperationException("byte scritti diversi da quelli pianificati");
                }
            }
            finally { foreach (FileStream f in srcs.Values) f.Dispose(); }
            if (progress != null) progress(1);
            return chapTrack != null ? chapTrack.Hash.Finish() : "";
        }

        static byte[] Ftyp(List<OutTrack> all)
        {
            Bx b = new Bx();
            b.Open("ftyp"); b.Fcc("isom"); b.U32(0x200);
            List<string> compat = new List<string> { "isom", "iso2", "mp41" };
            if (all.Any(t => t.SampleEntry == "avc1")) compat.Add("avc1");
            if (all.Any(t => t.DoviBox.Length > 0)) compat.Add("dby1");
            foreach (string c in compat) b.Fcc(c);
            b.Close();
            return b.ToArray();
        }

        // Traccia testo dei capitoli (stile QuickTime/Apple), referenziata con tref 'chap' dalle tracce principali.
        static OutTrack ChapterTrack(List<MChapter> chapters, List<OutTrack> tracks)
        {
            OutTrack c = new OutTrack { Kind = "subtitle", Codec = "tx3g", SampleEntry = "tx3g", Timescale = 1000, ChapterTrack = true, Enabled = false, Name = "Capitoli", Lang = "und" };
            double endSec = 0;
            foreach (OutTrack t in tracks) if (t.Timescale > 0 && t.Samples.Count > 0) endSec = Math.Max(endSec, (t.EmptyEditMovie / (double)MovieTimescale) + t.PresentationDur / (double)t.Timescale);
            List<MChapter> ch = chapters.OrderBy(x => x.StartNs).ToList();
            long prevMs = 0;
            for (int i = 0; i < ch.Count; i++)
            {
                long st = Math.Max(0, ch[i].StartNs / 1000000);
                long en = i + 1 < ch.Count ? ch[i + 1].StartNs / 1000000 : Math.Max(st + 1, (long)Math.Round(endSec * 1000));
                if (i == 0 && st > 0) { c.Samples.Add(new OSample { Dts = 0, Dur = st, Key = true, Inline = TextSample("") }); }
                if (en <= st) en = st + 1;
                if (st < prevMs) st = prevMs;
                c.Samples.Add(new OSample { Dts = st, Dur = en - st, Key = true, Inline = TextSample(ch[i].Name.Length > 0 ? ch[i].Name : "Capitolo " + (i + 1).ToString("00")) });
                prevMs = en;
            }
            return c;
        }

        public static byte[] TextSample(string text)
        {
            byte[] u = Encoding.UTF8.GetBytes(text ?? "");
            if (u.Length > 65535) Array.Resize(ref u, 65535);
            byte[] r = new byte[u.Length + 2]; r[0] = (byte)(u.Length >> 8); r[1] = (byte)u.Length; Buffer.BlockCopy(u, 0, r, 2, u.Length);
            return r;
        }

        static long Scale(long v, long from, long to) { return (long)Math.Round(v * (double)to / from); }

        static byte[] Moov(List<OutTrack> all, List<Chunk> chunks, long baseOff, bool big, OutTrack chapTrack)
        {
            Bx b = new Bx();
            long movieDur = 0;
            foreach (OutTrack t in all) movieDur = Math.Max(movieDur, TrackMovieDur(t));
            bool v1 = movieDur > uint.MaxValue;
            b.Open("moov");
            b.Full("mvhd", v1 ? 1 : 0, 0);
            if (v1) { b.U64(0); b.U64(0); b.U32(MovieTimescale); b.U64(movieDur); } else { b.U32(0); b.U32(0); b.U32(MovieTimescale); b.U32(movieDur); }
            b.U32(0x00010000); b.U16(0x0100); b.Zero(10);
            foreach (int m in Rot.ToMatrix(0, 0, 0)) b.U32(m);
            b.Zero(24); b.U32(all.Count + 1);
            b.Close();
            foreach (OutTrack t in all) Trak(b, t, chunks, baseOff, big, chapTrack);
            b.Close();
            return b.ToArray();
        }

        static long TrackMovieDur(OutTrack t)
        {
            if (t.RawEdits != null && t.RawEdits.Count > 0) return t.RawEdits.Sum(e => e[0]);
            return t.EmptyEditMovie + Scale(t.PresentationDur, t.Timescale, MovieTimescale);
        }

        static void Trak(Bx b, OutTrack t, List<Chunk> chunks, long baseOff, bool big, OutTrack chapTrack)
        {
            long mediaDur = t.Samples.Sum(s => s.Dur);
            long tdur = TrackMovieDur(t);
            b.Open("trak");
            bool tv1 = tdur > uint.MaxValue;
            b.Full("tkhd", tv1 ? 1 : 0, t.ChapterTrack ? 2 : (t.Enabled ? 3 : 2));
            if (tv1) { b.U64(0); b.U64(0); b.U32(t.OutId); b.U32(0); b.U64(tdur); } else { b.U32(0); b.U32(0); b.U32(t.OutId); b.U32(0); b.U32(tdur); }
            b.Zero(8); b.U16(0); b.U16(t.AlternateGroup); b.U16(t.Kind == "audio" ? 0x0100 : 0); b.U16(0);
            int[] m = t.Matrix ?? Rot.ToMatrix(0, 0, 0);
            foreach (int x in m) b.U32(x);
            if (t.Kind == "video")
            {
                int dw = t.DisplayWidth > 0 ? t.DisplayWidth : t.Width, dh = t.DisplayHeight > 0 ? t.DisplayHeight : t.Height;
                b.U32((long)dw << 16); b.U32((long)dh << 16);
            }
            else { b.U32(0); b.U32(0); }
            b.Close();
            // edit list
            if (t.RawEdits != null && t.RawEdits.Count > 0)
            {
                bool ev1 = t.RawEdits.Any(e => e[0] > uint.MaxValue || e[1] > int.MaxValue);
                b.Open("edts"); b.Full("elst", ev1 ? 1 : 0, 0); b.U32(t.RawEdits.Count);
                foreach (long[] e in t.RawEdits) { if (ev1) { b.U64(e[0]); b.U64(e[1]); } else { b.U32(e[0]); b.U32(e[1]); } b.U32(e[2]); }
                b.Close(); b.Close();
            }
            else if (!t.ChapterTrack && (t.EmptyEditMovie > 0 || t.MediaTime != 0))
            {
                long segDur = Scale(t.PresentationDur, t.Timescale, MovieTimescale);
                int n = t.EmptyEditMovie > 0 ? 2 : 1;
                bool ev1 = segDur > uint.MaxValue || t.MediaTime > int.MaxValue;
                b.Open("edts"); b.Full("elst", ev1 ? 1 : 0, 0); b.U32(n);
                if (t.EmptyEditMovie > 0) { if (ev1) { b.U64(t.EmptyEditMovie); b.U64(-1); } else { b.U32(t.EmptyEditMovie); b.U32(0xFFFFFFFF); } b.U32(0x00010000); }
                if (ev1) { b.U64(segDur); b.U64(t.MediaTime); } else { b.U32(segDur); b.U32(t.MediaTime); }
                b.U32(0x00010000);
                b.Close(); b.Close();
            }
            if (chapTrack != null && !t.ChapterTrack && (t.Kind == "video" || t.Kind == "audio"))
            {
                b.Open("tref"); b.Open("chap"); b.U32(chapTrack.OutId); b.Close(); b.Close();
            }
            b.Open("mdia");
            bool mv1 = mediaDur > uint.MaxValue;
            b.Full("mdhd", mv1 ? 1 : 0, 0);
            if (mv1) { b.U64(0); b.U64(0); b.U32(t.Timescale); b.U64(mediaDur); } else { b.U32(0); b.U32(0); b.U32(t.Timescale); b.U32(mediaDur); }
            b.U16(Lang.ToMp4(t.Lang)); b.U16(0);
            b.Close();
            string handler = t.Kind == "video" ? "vide" : t.Kind == "audio" ? "soun" : t.ChapterTrack ? "text" : "sbtl";
            b.Full("hdlr", 0, 0); b.U32(0); b.Fcc(handler); b.Zero(12);
            b.Bytes(Encoding.UTF8.GetBytes(t.Name.Length > 0 ? t.Name : (t.Kind == "video" ? "Video" : t.Kind == "audio" ? "Audio" : "Testo"))); b.U8(0);
            b.Close();
            b.Open("minf");
            if (t.Kind == "video") { b.Full("vmhd", 0, 1); b.Zero(8); b.Close(); }
            else if (t.Kind == "audio") { b.Full("smhd", 0, 0); b.Zero(4); b.Close(); }
            else { b.Full("nmhd", 0, 0); b.Close(); }
            b.Open("dinf"); b.Full("dref", 0, 0); b.U32(1); b.Full("url ", 0, 1); b.Close(); b.Close(); b.Close();
            b.Open("stbl");
            Stsd(b, t);
            // stts
            List<long[]> runs = new List<long[]>();
            foreach (OSample s in t.Samples) { if (runs.Count > 0 && runs[runs.Count - 1][1] == s.Dur) runs[runs.Count - 1][0]++; else runs.Add(new[] { 1L, s.Dur }); }
            b.Full("stts", 0, 0); b.U32(runs.Count); foreach (long[] r in runs) { b.U32(r[0]); b.U32(r[1]); } b.Close();
            if (t.Samples.Any(s => s.Cto != 0))
            {
                bool neg = t.Samples.Any(s => s.Cto < 0);
                List<long[]> cr = new List<long[]>();
                foreach (OSample s in t.Samples) { if (cr.Count > 0 && cr[cr.Count - 1][1] == s.Cto) cr[cr.Count - 1][0]++; else cr.Add(new[] { 1L, s.Cto }); }
                b.Full("ctts", neg ? 1 : 0, 0); b.U32(cr.Count); foreach (long[] r in cr) { b.U32(r[0]); b.U32(r[1]); } b.Close();
            }
            if (t.Samples.Any(s => !s.Key))
            {
                List<int> keys = new List<int>(); for (int i = 0; i < t.Samples.Count; i++) if (t.Samples[i].Key) keys.Add(i + 1);
                b.Full("stss", 0, 0); b.U32(keys.Count); foreach (int k in keys) b.U32(k); b.Close();
            }
            List<Chunk> mine = chunks.Where(c => c.T == t).ToList();
            List<long[]> sc = new List<long[]>();
            for (int i = 0; i < mine.Count; i++) if (sc.Count == 0 || sc[sc.Count - 1][1] != mine[i].Count) sc.Add(new long[] { i + 1, mine[i].Count });
            b.Full("stsc", 0, 0); b.U32(sc.Count); foreach (long[] r in sc) { b.U32(r[0]); b.U32(r[1]); b.U32(1); } b.Close();
            b.Full("stsz", 0, 0); b.U32(0); b.U32(t.Samples.Count); foreach (OSample s in t.Samples) b.U32(s.OutSize(t.Prefix)); b.Close();
            if (big) { b.Full("co64", 0, 0); b.U32(mine.Count); foreach (Chunk c in mine) b.U64(baseOff + c.Offset); b.Close(); }
            else { b.Full("stco", 0, 0); b.U32(mine.Count); foreach (Chunk c in mine) b.U32(baseOff + c.Offset); b.Close(); }
            b.Close(); // stbl
            b.Close(); // minf
            b.Close(); // mdia
            b.Close(); // trak
        }

        static void Stsd(Bx b, OutTrack t)
        {
            b.Full("stsd", 0, 0); b.U32(1);
            b.Open(t.SampleEntry);
            b.Zero(6); b.U16(1);
            if (t.Kind == "video")
            {
                b.U16(0); b.U16(0); b.Zero(12); b.U16(t.Width); b.U16(t.Height); b.U32(0x00480000); b.U32(0x00480000); b.U32(0); b.U16(1);
                b.Zero(32); b.U16(0x0018); b.U16(0xFFFF);
                b.Open(t.SampleEntry == "avc1" ? "avcC" : "hvcC"); b.Bytes(t.Config); b.Close();
                if (t.ParNum > 0 && t.ParDen > 0 && t.ParNum != t.ParDen) { b.Open("pasp"); b.U32(t.ParNum); b.U32(t.ParDen); b.Close(); }
                MColor c = t.Color;
                if (c.Primaries >= 0 || c.Transfer >= 0 || c.Matrix >= 0)
                {
                    b.Open("colr"); b.Fcc("nclx"); b.U16(c.Primaries >= 0 ? c.Primaries : 2); b.U16(c.Transfer >= 0 ? c.Transfer : 2); b.U16(c.Matrix >= 0 ? c.Matrix : 2);
                    b.U8(c.Range == 2 ? 0x80 : 0); b.Close();
                }
                if (c.Mastering != null)
                {
                    double[] x = c.Mastering;
                    b.Open("mdcv");
                    int[] order = { 2, 3, 4, 5, 0, 1 };   // G, B, R
                    foreach (int i in order) b.U16((int)Math.Round(x[i] / 0.00002));
                    b.U16((int)Math.Round(x[6] / 0.00002)); b.U16((int)Math.Round(x[7] / 0.00002));
                    b.U32((long)Math.Round(x[8] / 0.0001)); b.U32((long)Math.Round(x[9] / 0.0001));
                    b.Close();
                }
                if (c.MaxCll >= 0) { b.Open("clli"); b.U16(c.MaxCll); b.U16(Math.Max(0, c.MaxFall)); b.Close(); }
                if (t.DoviBox.Length > 0 && t.DoviRecord != null) { b.Open(t.DoviBox); b.Bytes(t.DoviRecord); b.Close(); }
            }
            else if (t.Kind == "audio")
            {
                b.Zero(8); b.U16(t.Channels); b.U16(16); b.U16(0); b.U16(0); b.U32(t.SampleRate <= 65535 ? (long)t.SampleRate << 16 : 0);
                if (t.SampleEntry == "mp4a") Esds(b, t);
                else if (t.SampleEntry == "ac-3") { b.Open("dac3"); b.Bytes(t.Config); b.Close(); }
                else if (t.SampleEntry == "ec-3") { b.Open("dec3"); b.Bytes(t.Config); b.Close(); }
            }
            else
            {
                // TextSampleEntry tx3g: flag, giustificazione, sfondo, box, stile predefinito, tabella font
                b.U32(0); b.U8(1); b.U8(0xFF); b.U32(0);
                b.U16(0); b.U16(0); b.U16(0); b.U16(0);
                b.U16(0); b.U16(0); b.U16(1); b.U8(0); b.U8(18); b.U32(0xFFFFFFFF);
                b.Open("ftab"); b.U16(1); b.U16(1); byte[] fn = Encoding.ASCII.GetBytes("Sans-Serif"); b.U8(fn.Length); b.Bytes(fn); b.Close();
            }
            b.Close();
            b.Close();
        }

        static void Desc(Bx b, int tag, byte[] body) { b.U8(tag); int n = body.Length; b.U8(0x80 | ((n >> 21) & 0x7F)); b.U8(0x80 | ((n >> 14) & 0x7F)); b.U8(0x80 | ((n >> 7) & 0x7F)); b.U8(n & 0x7F); b.Bytes(body); }

        static void Esds(Bx b, OutTrack t)
        {
            long bytes = 0, maxWin = 0; double secs = t.Samples.Sum(s => (double)s.Dur) / t.Timescale;
            int maxSize = 0;
            Queue<KeyValuePair<long, long>> win = new Queue<KeyValuePair<long, long>>(); long winBytes = 0;
            foreach (OSample s in t.Samples)
            {
                int sz = s.OutSize(t.Prefix); bytes += sz; maxSize = Math.Max(maxSize, sz);
                win.Enqueue(new KeyValuePair<long, long>(s.Dts, sz)); winBytes += sz;
                while (win.Count > 0 && s.Dts - win.Peek().Key >= t.Timescale) winBytes -= win.Dequeue().Value;
                maxWin = Math.Max(maxWin, winBytes);
            }
            long avg = secs > 0 ? (long)(bytes * 8 / secs) : 0;
            Bx dc = new Bx();
            dc.U8(t.Codec == "mp3" ? 0x6B : 0x40); dc.U8(0x15); dc.U24(maxSize); dc.U32(Math.Max(avg, maxWin * 8)); dc.U32(avg);
            if (t.Config != null && t.Codec == "aac") { Bx dsi = new Bx(); Desc(dsi, 5, t.Config); dc.Bytes(dsi.ToArray()); }
            Bx es = new Bx();
            es.U16(0); es.U8(0);
            Bx dcd = new Bx(); Desc(dcd, 4, dc.ToArray()); es.Bytes(dcd.ToArray());
            Bx sl = new Bx(); Desc(sl, 6, new byte[] { 2 }); es.Bytes(sl.ToArray());
            b.Full("esds", 0, 0); Desc(b, 3, es.ToArray()); b.Close();
        }

        // ----- configurazioni Dolby Digital ricavate dal primo frame (da MKV, dove non esistono dac3/dec3)
        public static byte[] Dac3(byte[] f, out string err)
        {
            err = "";
            if (f.Length < 7 || f[0] != 0x0B || f[1] != 0x77) { err = "frame AC-3 senza sincronismo"; return null; }
            BitReader br = new BitReader(f, 4); Func<int, int> R = n => (int)br.U(n);
            int fscod = R(2), frmsizecod = R(6), bsid = R(5), bsmod = R(3), acmod = R(3);
            if (bsid > 10) { err = "frame E-AC-3 in una traccia AC-3"; return null; }
            if ((acmod & 1) != 0 && acmod != 1) R(2);
            if ((acmod & 4) != 0) R(2);
            if (acmod == 2) R(2);
            int lfe = R(1);
            int brc = frmsizecod >> 1;
            int v = (fscod << 22) | (bsid << 17) | (bsmod << 14) | (acmod << 11) | (lfe << 10) | (brc << 5);
            return new[] { (byte)(v >> 16), (byte)(v >> 8), (byte)v };
        }

        // frames: alcuni frame consecutivi dall'inizio della traccia (per contare i substream dipendenti)
        public static byte[] Dec3(List<byte[]> frames, out string err, out string note)
        {
            err = ""; note = "";
            if (frames.Count == 0) { err = "nessun frame E-AC-3"; return null; }
            int fscod = 0, bsid = 0, acmod = 0, lfe = 0, numDep = 0, chanLoc = 0, frameBytes = 0, blocks = 6;
            bool first = true;
            foreach (byte[] fr in frames)
            {
                int p = 0;
                while (p + 6 <= fr.Length)
                {
                    if (fr[p] != 0x0B || fr[p + 1] != 0x77) { err = "frame E-AC-3 senza sincronismo"; return null; }
                    BitReader br = new BitReader(fr, p + 2); Func<int, int> R = n => (int)br.U(n);
                    int strmtyp = R(2), subid = R(3), frmsiz = R(11);
                    int size = (frmsiz + 1) * 2;
                    int fs = R(2), nb;
                    if (fs == 3) { R(2); nb = 3; } else nb = R(2);
                    int am = R(3), lf = R(1), bs = R(5);
                    if (bs <= 10) { err = "frame AC-3 in una traccia E-AC-3"; return null; }
                    if (strmtyp == 0 || strmtyp == 2)
                    {
                        if (!first && subid == 0) goto done;
                        if (subid != 0) { err = "E-AC-3 con piu' substream indipendenti: non supportato"; return null; }
                        fscod = fs; bsid = bs; acmod = am; lfe = lf; frameBytes += size; blocks = nb == 3 ? 6 : nb + 1; first = false;
                    }
                    else
                    {
                        numDep++; frameBytes += size;
                        R(5); if (R(1) == 1) R(8);
                        if (am == 0) { R(5); if (R(1) == 1) R(8); }
                        if (R(1) == 1) { int map = R(16); chanLoc |= (map >> 5) & 0x1FF; }
                        note = "configurazione dec3 ricavata con " + numDep + " substream dipendente/i";
                    }
                    p += size;
                }
            }
        done:
            int rate = fscod == 0 ? 48000 : fscod == 1 ? 44100 : 32000;
            int dataRate = (int)Math.Round(frameBytes * 8.0 * rate / (blocks * 256) / 1000);
            Bx b = new Bx();
            b.U16((dataRate << 3) | 0);   // num_ind_sub - 1 = 0
            b.U8((fscod << 6) | (bsid << 1));
            b.U8((acmod << 1) | lfe);   // asvc=0 bsmod=0 (non ricavati dal flusso)
            if (numDep > 0) { b.U8((numDep << 1) | ((chanLoc >> 8) & 1)); b.U8(chanLoc & 0xFF); }
            else b.U8(0);
            return b.ToArray();
        }
    }
}

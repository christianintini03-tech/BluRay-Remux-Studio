// Lettore ISO Base Media File Format (MP4 / MOV / M4V): struttura dei box, tracce, tabelle dei campioni,
// edit list, rotazione (matrice tkhd), colore/HDR (colr, mdcv, clli), Dolby Vision (dvcC/dvvC), capitoli
// (traccia 'chap' e Nero 'chpl'). Non decodifica nulla. File frammentati o cifrati vengono rifiutati.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace Brs
{
    public class IsoBox
    {
        public string Type;
        public byte[] D;       // contenuto completo del file (moov) o del box
        public int Start, End; // corpo del box in D
        public IsoBox(string t, byte[] d, int s, int e) { Type = t; D = d; Start = s; End = e; }
        public int Len { get { return End - Start; } }

        public static List<IsoBox> Children(byte[] d, int start, int end)
        {
            List<IsoBox> r = new List<IsoBox>();
            int p = start;
            while (p + 8 <= end)
            {
                long size = BE.U32(d, p);
                string t = BE.Fcc(d, p + 4);
                int hdr = 8;
                if (size == 1) { if (p + 16 > end) throw new InvalidDataException("box " + t + " troncato"); size = BE.U64(d, p + 8); hdr = 16; }
                else if (size == 0) size = end - p;
                if (size < hdr || p + size > end) throw new InvalidDataException("box '" + t + "' con dimensione non valida (" + size + ")");
                r.Add(new IsoBox(t, d, p + hdr, (int)(p + size)));
                p += (int)size;
            }
            if (p != end && end - p >= 4 && !(end - p < 8 && AllZero(d, p, end))) throw new InvalidDataException("byte residui in un box contenitore");
            return r;
        }
        static bool AllZero(byte[] d, int a, int b) { for (int i = a; i < b; i++) if (d[i] != 0) return false; return true; }
        public List<IsoBox> Kids(int skip = 0) { return Children(D, Start + skip, End); }
        public IsoBox Kid(string t, int skip = 0) { foreach (IsoBox b in Kids(skip)) if (b.Type == t) return b; return null; }
        public byte[] Body() { byte[] b = new byte[Len]; Buffer.BlockCopy(D, Start, b, 0, Len); return b; }
    }

    public static class IsoReader
    {
        public const long MaxMoov = 512L << 20;

        public class TopBox { public string Type; public long Pos, Size, HeaderSize; }

        public static List<TopBox> TopLevel(FileStream fs)
        {
            List<TopBox> r = new List<TopBox>();
            long len = fs.Length, p = 0;
            byte[] h = new byte[16];
            while (p < len)
            {
                if (len - p < 8) { r.Add(new TopBox { Type = "(coda)", Pos = p, Size = len - p }); break; }
                fs.Position = p;
                Fill(fs, h, 8);
                long size = BE.U32(h, 0); string t = BE.Fcc(h, 4); int hs = 8;
                if (size == 1) { Fill(fs, h, 8); size = BE.U64(h, 0); hs = 16; }
                else if (size == 0) size = len - p;
                if (size < hs || p + size > len) throw new InvalidDataException("box di primo livello '" + t + "' oltre la fine del file (file troncato?)");
                r.Add(new TopBox { Type = t, Pos = p, Size = size, HeaderSize = hs });
                p += size;
            }
            return r;
        }

        static void Fill(Stream s, byte[] b, int n) { int g = 0; while (g < n) { int k = s.Read(b, g, n - g); if (k <= 0) throw new InvalidDataException("fine file inattesa"); g += k; } }

        public static MediaInfo Read(string path)
        {
            MediaInfo mi = new MediaInfo { Path = path };
            byte[] moov = null;
            using (FileStream fs = PathUtil.OpenSource(path, 1 << 16))
            {
                mi.FileBytes = fs.Length;
                List<TopBox> top = TopLevel(fs);
                foreach (TopBox b in top)
                {
                    if (b.Type == "ftyp")
                    {
                        byte[] f = new byte[Math.Min(b.Size - b.HeaderSize, 256)]; fs.Position = b.Pos + b.HeaderSize; Fill(fs, f, f.Length);
                        if (f.Length >= 4) mi.Brand = BE.Fcc(f, 0);
                    }
                    else if (b.Type == "moov")
                    {
                        if (moov != null) throw new InvalidDataException("piu' di un box moov");
                        if (b.Size > MaxMoov) throw new InvalidDataException("box moov troppo grande (" + b.Size + " byte)");
                        moov = new byte[b.Size - b.HeaderSize]; fs.Position = b.Pos + b.HeaderSize; Fill(fs, moov, moov.Length);
                    }
                    else if (b.Type == "moof" || b.Type == "sidx" || b.Type == "styp") mi.Fragmented = true;
                }
                mi.Container = mi.Brand == "qt  " ? "mov" : "mp4";
            }
            if (moov == null) throw new InvalidDataException("box moov assente: file incompleto o non MP4");
            ParseMoov(mi, moov);
            if (mi.Fragmented) mi.Blockers.Add("MP4 frammentato (moof/mvex): non supportato in questa beta.");
            if (mi.Encrypted) mi.Blockers.Add("Contenuto cifrato/protetto (encv/enca/sinf): non viene letto ne' copiato.");
            return mi;
        }

        static void ParseMoov(MediaInfo mi, byte[] moov)
        {
            IsoBox root = new IsoBox("moov", moov, 0, moov.Length);
            long movieTs = 1000;
            Dictionary<int, int> chapRefs = new Dictionary<int, int>();   // traccia -> traccia capitoli
            foreach (IsoBox b in root.Kids())
            {
                switch (b.Type)
                {
                    case "mvhd":
                        {
                            int v = b.D[b.Start];
                            movieTs = v == 1 ? BE.U32(b.D, b.Start + 20) : BE.U32(b.D, b.Start + 12);
                            long dur = v == 1 ? BE.U64(b.D, b.Start + 24) : BE.U32(b.D, b.Start + 16);
                            if (movieTs > 0) mi.DurationSec = dur / (double)movieTs;
                            break;
                        }
                    case "mvex": mi.Fragmented = true; break;
                    case "pssh": mi.Encrypted = true; break;
                    case "udta": Udta(mi, b); break;
                    case "meta": mi.HasGlobalTags = true; break;
                }
            }
            foreach (IsoBox b in root.Kids())
                if (b.Type == "trak")
                {
                    MTrack t = Trak(mi, b, movieTs, chapRefs);
                    if (t != null) mi.Tracks.Add(t);
                }
            foreach (KeyValuePair<int, int> kv in chapRefs)
            {
                MTrack ct = mi.Track(kv.Value);
                if (ct == null || (ct.Kind != "subtitle" && ct.Kind != "data")) continue;
                ct.IsChapterTrack = true; ct.ChapterTrackFor = kv.Key;
            }
            // Capitoli dalla traccia di testo referenziata (QuickTime/Apple), altrimenti da 'chpl'.
            MTrack chap = mi.Tracks.FirstOrDefault(x => x.IsChapterTrack);
            if (chap != null && mi.Chapters.Count == 0)
            {
                using (FileStream fs = PathUtil.OpenSource(mi.Path, 1 << 16))
                    foreach (MSample s in chap.Samples)
                    {
                        byte[] d = new byte[Math.Min(s.Size, 4096)];
                        fs.Position = s.Pos; Fill(fs, d, d.Length);
                        string name = d.Length >= 2 ? DecodeText(d, 2, Math.Min(BE.U16(d, 0), d.Length - 2)) : "";
                        if (name.Length == 0) continue;   // campione vuoto (pausa prima del primo capitolo)
                        mi.Chapters.Add(new MChapter { StartNs = (long)(s.Pts * 1e9 / chap.Timescale), Name = name });
                    }
            }
        }

        public static string DecodeText(byte[] d, int off, int len)
        {
            if (len >= 2 && d[off] == 0xFE && d[off + 1] == 0xFF) return Encoding.BigEndianUnicode.GetString(d, off + 2, len - 2);
            return Encoding.UTF8.GetString(d, off, len);
        }

        static void Udta(MediaInfo mi, IsoBox udta)
        {
            foreach (IsoBox b in udta.Kids())
            {
                if (b.Type == "chpl")
                {
                    // Nero: version(1) flags(3) [reserved(1) se v1] count(1) poi {start 100ns (8), len(1), titolo}
                    byte[] d = b.D; int p = b.Start; int v = d[p]; p += 4;
                    if (v == 1) p += 1;
                    int n = d[p++];
                    List<MChapter> list = new List<MChapter>();
                    for (int i = 0; i < n && p + 9 <= b.End; i++)
                    {
                        long st = BE.U64(d, p); p += 8; int l = d[p++];
                        if (p + l > b.End) break;
                        list.Add(new MChapter { StartNs = st * 100, Name = Encoding.UTF8.GetString(d, p, l) }); p += l;
                    }
                    if (mi.Chapters.Count == 0) mi.Chapters = list;
                }
                else if (b.Type == "meta" || b.Type[0] == '\u00A9') mi.HasGlobalTags = true;
            }
        }

        static MTrack Trak(MediaInfo mi, IsoBox trak, long movieTs, Dictionary<int, int> chapRefs)
        {
            MTrack t = new MTrack { MovieTimescale = movieTs };
            IsoBox tkhd = trak.Kid("tkhd"), mdia = trak.Kid("mdia");
            if (tkhd == null || mdia == null) throw new InvalidDataException("traccia senza tkhd/mdia");
            {
                byte[] d = tkhd.D; int p = tkhd.Start; int v = d[p]; int flags = BE.U24(d, p + 1);
                t.Enabled = (flags & 1) != 0;
                p += 4;
                if (v == 1) { p += 16; t.Id = BE.I32(d, p); p += 4 + 4 + 8; }
                else { p += 8; t.Id = BE.I32(d, p); p += 4 + 4 + 4; }
                p += 8; p += 2; p += 2; p += 2; p += 2;   // reserved, layer, alternate_group, volume, reserved
                t.Matrix = new int[9]; for (int i = 0; i < 9; i++) t.Matrix[i] = BE.I32(d, p + 4 * i);
                p += 36;
                t.DisplayWidth = (int)(BE.U32(d, p) >> 16); t.DisplayHeight = (int)(BE.U32(d, p + 4) >> 16);
                t.Rotation = Rot.FromMatrix(t.Matrix);
            }
            IsoBox edts = trak.Kid("edts");
            if (edts != null)
            {
                IsoBox elst = edts.Kid("elst");
                if (elst != null)
                {
                    byte[] d = elst.D; int p = elst.Start; int v = d[p]; p += 4;
                    uint n = BE.U32(d, p); p += 4;
                    for (uint i = 0; i < n; i++)
                    {
                        long sd, mt; int rate;
                        if (v == 1) { sd = BE.U64(d, p); mt = BE.U64(d, p + 8); rate = BE.I32(d, p + 16); p += 20; }
                        else { sd = BE.U32(d, p); mt = BE.I32(d, p + 4); rate = BE.I32(d, p + 8); p += 12; }
                        t.Edits.Add(new[] { sd, mt, (long)rate });
                    }
                }
            }
            IsoBox tref = trak.Kid("tref");
            if (tref != null)
                foreach (IsoBox r in tref.Kids())
                    if (r.Type == "chap" && r.Len >= 4) chapRefs[t.Id] = BE.I32(r.D, r.Start);
            IsoBox mdhd = mdia.Kid("mdhd"), hdlr = mdia.Kid("hdlr"), minf = mdia.Kid("minf");
            if (mdhd == null || hdlr == null || minf == null) throw new InvalidDataException("traccia " + t.Id + " senza mdhd/hdlr/minf");
            {
                byte[] d = mdhd.D; int p = mdhd.Start; int v = d[p];
                if (v == 1) { t.Timescale = BE.U32(d, p + 20); t.Lang = Lang.FromMp4(BE.U16(d, p + 32) & 0x7FFF); }
                else { t.Timescale = BE.U32(d, p + 12); t.Lang = Lang.FromMp4(BE.U16(d, p + 20) & 0x7FFF); }
                if (t.Timescale <= 0) throw new InvalidDataException("timescale nulla nella traccia " + t.Id);
            }
            t.Handler = BE.Fcc(hdlr.D, hdlr.Start + 8);
            if (hdlr.Len > 24) { string nm = Encoding.UTF8.GetString(hdlr.D, hdlr.Start + 24, hdlr.Len - 24).TrimEnd('\0'); if (nm.Length > 0 && nm.Length < 80 && !nm.Contains("Handler") && !nm.StartsWith("Core Media")) t.Name = nm.TrimStart('\u0013', '\u0010', '\u0011'); }
            switch (t.Handler)
            {
                case "vide": t.Kind = "video"; break;
                case "soun": t.Kind = "audio"; break;
                case "sbtl": case "subt": case "text": t.Kind = "subtitle"; break;
                default: t.Kind = "data"; break;
            }
            IsoBox stbl = minf.Kid("stbl"); IsoBox dinf = minf.Kid("dinf");
            if (stbl == null) throw new InvalidDataException("traccia " + t.Id + " senza stbl");
            if (dinf != null)
            {
                IsoBox dref = dinf.Kid("dref");
                if (dref != null)
                    foreach (IsoBox e in dref.Kids(8))
                        if ((BE.U24(e.D, e.Start + 1) & 1) == 0) t.Problems.Add("dati in un file esterno (data reference): non supportato");
            }
            Stsd(mi, t, stbl.Kid("stsd"));
            Samples(t, stbl);
            if (t.Kind == "audio" && t.Timescale != t.SampleRate && t.SampleRate > 0) t.Notes.Add("timescale " + t.Timescale + " diversa dalla frequenza " + t.SampleRate);
            return t;
        }

        static void Stsd(MediaInfo mi, MTrack t, IsoBox stsd)
        {
            if (stsd == null) throw new InvalidDataException("traccia " + t.Id + " senza stsd");
            uint count = BE.U32(stsd.D, stsd.Start + 4);
            List<IsoBox> entries = IsoBox.Children(stsd.D, stsd.Start + 8, stsd.End);
            if (count != 1 || entries.Count != 1) t.Problems.Add("piu' descrizioni di campione nella stessa traccia (" + count + "): non supportato");
            if (entries.Count == 0) { t.Problems.Add("nessuna descrizione di campione"); return; }
            IsoBox e = entries[0];
            t.CodecTag = e.Type;
            byte[] d = e.D;
            int childStart = -1;
            if (t.Kind == "video")
            {
                t.Width = BE.U16(d, e.Start + 24); t.Height = BE.U16(d, e.Start + 26);
                childStart = e.Start + 78;
            }
            else if (t.Kind == "audio")
            {
                int ver = BE.U16(d, e.Start + 8);
                t.Channels = BE.U16(d, e.Start + 16); t.BitDepth = BE.U16(d, e.Start + 18);
                t.SampleRate = (int)(BE.U32(d, e.Start + 24) >> 16);
                childStart = e.Start + 28 + (ver == 1 ? 16 : ver == 2 ? 36 : 0);
                if (ver == 2) { t.SampleRate = (int)BitConverter.Int64BitsToDouble(BE.U64(d, e.Start + 32)); t.Channels = BE.I32(d, e.Start + 40); }
            }
            else if (e.Type == "tx3g") childStart = e.Start + 38;
            switch (e.Type)
            {
                case "avc1": case "avc3": t.Codec = "avc"; break;
                case "hvc1": case "hev1": t.Codec = "hevc"; break;
                case "dvh1": case "dvhe": t.Codec = "hevc"; break;
                case "dva1": case "dvav": t.Codec = "avc"; break;
                case "mp4a": t.Codec = "aac"; break;
                case "ac-3": t.Codec = "ac3"; break;
                case "ec-3": t.Codec = "eac3"; break;
                case "Opus": t.Codec = "opus"; break;
                case "fLaC": t.Codec = "flac"; break;
                case "alac": t.Codec = "alac"; break;
                case "vp09": t.Codec = "vp9"; break;
                case "av01": t.Codec = "av1"; break;
                case "tx3g": t.Codec = "tx3g"; break;
                case "text": t.Codec = "qttext"; break;
                case "wvtt": t.Codec = "webvtt"; break;
                case "lpcm": case "sowt": case "twos": case "in24": case "in32": case "fl32": case "fl64": t.Codec = "pcm"; break;
                case ".mp3": t.Codec = "mp3"; break;
                case "mp4v": t.Codec = "mpeg4v"; break;
                case "encv": case "enca": case "enct": case "encs": mi.Encrypted = true; t.Codec = "cifrato"; break;
                default: t.Codec = e.Type.Trim(); break;
            }
            if (childStart < 0 || childStart > e.End) return;
            List<IsoBox> kids;
            try { kids = IsoBox.Children(d, childStart, e.End); }
            catch (InvalidDataException) { if (t.Kind == "video" || t.Kind == "audio") t.Problems.Add("descrizione del campione " + e.Type + " non leggibile"); return; }
            foreach (IsoBox k in kids)
            {
                switch (k.Type)
                {
                    case "avcC": case "hvcC": t.Config = k.Body(); break;
                    case "esds": Esds(t, k); break;
                    case "dac3": case "dec3": case "dOps": case "dfLa": case "vpcC": case "av1C": t.Config = k.Body(); break;
                    case "colr": Colr(t, k); break;
                    case "mdcv":
                        {
                            byte[] b = k.D; int p = k.Start; double[] m = new double[10];
                            // ordine nel box: G, B, R (x,y) 0.00002; bianco; lum max/min 0.0001
                            int[] idx = { 2, 3, 4, 5, 0, 1 };
                            for (int i = 0; i < 6; i++) m[idx[i]] = BE.U16(b, p + 2 * i) * 0.00002;
                            m[6] = BE.U16(b, p + 12) * 0.00002; m[7] = BE.U16(b, p + 14) * 0.00002;
                            m[8] = BE.U32(b, p + 16) * 0.0001; m[9] = BE.U32(b, p + 20) * 0.0001;
                            t.Color.Mastering = m; break;
                        }
                    case "clli": t.Color.MaxCll = BE.U16(k.D, k.Start); t.Color.MaxFall = BE.U16(k.D, k.Start + 2); break;
                    case "pasp": t.ParNum = BE.I32(k.D, k.Start); t.ParDen = BE.I32(k.D, k.Start + 4); break;
                    case "dvcC": case "dvvC": case "dvwC":
                        t.DoviBox = k.Type; t.DoviRecord = k.Body(); t.DoviProfile = t.DoviRecord.Length > 2 ? t.DoviRecord[2] >> 1 : -1; break;
                    case "sinf": mi.Encrypted = true; break;
                    case "fiel": if (k.Len >= 1 && k.D[k.Start] == 2) t.Interlaced = true; break;
                    case "st3d": case "sv3d": case "SA3D": t.Notes.Add("metadati spaziali/360° (" + k.Type + ")"); break;
                    case "wave":
                        foreach (IsoBox w in SafeKids(k)) if (w.Type == "esds") Esds(t, w);
                        break;
                }
            }
            if (t.Codec == "hevc" && t.Config != null) t.Color.BitsPerChannel = HvccBits(t.Config);
        }

        static List<IsoBox> SafeKids(IsoBox b) { try { return b.Kids(); } catch (InvalidDataException) { return new List<IsoBox>(); } }

        public static int HvccBits(byte[] c) { return c != null && c.Length > 17 ? (c[17] & 7) + 8 : -1; }   // bitDepthLumaMinus8 (ISO 14496-15)

        static void Colr(MTrack t, IsoBox k)
        {
            if (k.Len < 4) return;
            string ct = BE.Fcc(k.D, k.Start);
            if ((ct == "nclx" || ct == "nclc") && k.Len >= 10)
            {
                t.Color.Primaries = BE.U16(k.D, k.Start + 4); t.Color.Transfer = BE.U16(k.D, k.Start + 6); t.Color.Matrix = BE.U16(k.D, k.Start + 8);
                if (ct == "nclx" && k.Len >= 11) t.Color.Range = (k.D[k.Start + 10] & 0x80) != 0 ? 2 : 1;
            }
            else t.Notes.Add("profilo colore ICC (" + ct + ")");
        }

        // ES_Descriptor -> DecoderConfigDescriptor (objectTypeIndication) -> DecoderSpecificInfo (AudioSpecificConfig)
        static void Esds(MTrack t, IsoBox k)
        {
            byte[] d = k.D; int p = k.Start + 4, end = k.End;
            int oti = -1; byte[] dsi = null;
            Func<int> len = () => { int n = 0; for (int i = 0; i < 4 && p < end; i++) { int b = d[p++]; n = (n << 7) | (b & 0x7F); if ((b & 0x80) == 0) break; } return n; };
            while (p < end)
            {
                int tag = d[p++]; int l = len();
                if (tag == 3) { p += 2; int fl = d[p++]; if ((fl & 0x80) != 0) p += 2; if ((fl & 0x40) != 0) p += 1 + d[p]; if ((fl & 0x20) != 0) p += 2; continue; }
                if (tag == 4) { oti = d[p]; p += 13; continue; }
                if (tag == 5) { dsi = new byte[Math.Min(l, end - p)]; Buffer.BlockCopy(d, p, dsi, 0, dsi.Length); p += l; continue; }
                p += l;
            }
            if (oti == 0x40 || oti == 0x66 || oti == 0x67 || oti == 0x68) { t.Codec = "aac"; t.Config = dsi; }
            else if (oti == 0x69 || oti == 0x6B) { t.Codec = "mp3"; t.Config = null; }
            else if (oti == 0xA5) t.Codec = "ac3";
            else if (oti == 0xA6) t.Codec = "eac3";
            else if (oti == 0xA9 || oti == 0xAA) t.Codec = "dts";
            else if (oti >= 0) t.Codec = "mp4-oti-0x" + oti.ToString("X2");
        }

        static void Samples(MTrack t, IsoBox stbl)
        {
            byte[] d = stbl.D;
            IsoBox stts = stbl.Kid("stts"), ctts = stbl.Kid("ctts"), stss = stbl.Kid("stss"), stsc = stbl.Kid("stsc"), stsz = stbl.Kid("stsz"), stz2 = stbl.Kid("stz2"), stco = stbl.Kid("stco"), co64 = stbl.Kid("co64");
            if (stts == null || stsc == null || (stsz == null && stz2 == null) || (stco == null && co64 == null)) { t.Problems.Add("tabelle dei campioni incomplete"); return; }
            // dimensioni
            List<int> sizes = new List<int>();
            if (stsz != null)
            {
                int fixedSize = BE.I32(d, stsz.Start + 4); uint n = BE.U32(d, stsz.Start + 8);
                if (n > 50000000) throw new InvalidDataException("numero di campioni non plausibile");
                for (uint i = 0; i < n; i++) sizes.Add(fixedSize != 0 ? fixedSize : BE.I32(d, stsz.Start + 12 + 4 * (int)i));
            }
            else
            {
                int fs = d[stz2.Start + 7]; uint n = BE.U32(d, stz2.Start + 8); int p = stz2.Start + 12;
                for (uint i = 0; i < n; i++)
                {
                    if (fs == 16) sizes.Add(BE.U16(d, p + 2 * (int)i));
                    else if (fs == 8) sizes.Add(d[p + (int)i]);
                    else sizes.Add(((d[p + (int)i / 2] >> ((i & 1) == 0 ? 4 : 0)) & 15));
                }
            }
            int count = sizes.Count;
            // offset dei chunk
            List<long> chunks = new List<long>();
            if (stco != null) { uint n = BE.U32(d, stco.Start + 4); for (uint i = 0; i < n; i++) chunks.Add(BE.U32(d, stco.Start + 8 + 4 * (int)i)); }
            else { uint n = BE.U32(d, co64.Start + 4); for (uint i = 0; i < n; i++) chunks.Add(BE.U64(d, co64.Start + 8 + 8 * (int)i)); }
            uint scN = BE.U32(d, stsc.Start + 4);
            long[] pos = new long[count];
            int si = 0;
            for (uint e = 0; e < scN; e++)
            {
                int p = stsc.Start + 8 + 12 * (int)e;
                long first = BE.U32(d, p) - 1, spc = BE.U32(d, p + 4);
                long next = e + 1 < scN ? (long)BE.U32(d, p + 12) - 1 : chunks.Count;
                for (long c = first; c < next && c < chunks.Count; c++)
                {
                    long off = chunks[(int)c];
                    for (long k = 0; k < spc && si < count; k++) { pos[si] = off; off += sizes[si]; si++; }
                }
            }
            if (si != count) t.Problems.Add("tabella stsc incoerente (" + si + " campioni su " + count + ")");
            // tempi
            long[] dts = new long[count], dur = new long[count];
            {
                uint n = BE.U32(d, stts.Start + 4); long cur = 0; int i = 0;
                for (uint e = 0; e < n; e++)
                {
                    uint c = BE.U32(d, stts.Start + 8 + 8 * (int)e); long delta = BE.U32(d, stts.Start + 12 + 8 * (int)e);
                    for (uint k = 0; k < c && i < count; k++, i++) { dts[i] = cur; dur[i] = delta; cur += delta; }
                }
                if (i != count) t.Problems.Add("tabella stts incoerente");
            }
            long[] cto = new long[count];
            if (ctts != null)
            {
                int v = ctts.D[ctts.Start];
                uint n = BE.U32(d, ctts.Start + 4); int i = 0;
                for (uint e = 0; e < n; e++)
                {
                    uint c = BE.U32(d, ctts.Start + 8 + 8 * (int)e); long off = v == 1 ? BE.I32(d, ctts.Start + 12 + 8 * (int)e) : (long)BE.U32(d, ctts.Start + 12 + 8 * (int)e);
                    if (v == 0 && off > int.MaxValue) off = (int)off;   // alcuni muxer scrivono valori negativi anche in v0
                    for (uint k = 0; k < c && i < count; k++, i++) cto[i] = off;
                }
            }
            HashSet<uint> sync = null;
            if (stss != null) { sync = new HashSet<uint>(); uint n = BE.U32(d, stss.Start + 4); for (uint e = 0; e < n; e++) sync.Add(BE.U32(d, stss.Start + 8 + 4 * (int)e)); }
            t.Samples.Capacity = count;
            for (int i = 0; i < count; i++)
                t.Samples.Add(new MSample { Pos = pos[i], Size = sizes[i], Dts = dts[i], Cto = cto[i], Dur = dur[i], Key = sync == null || sync.Contains((uint)(i + 1)) });
        }
    }
}

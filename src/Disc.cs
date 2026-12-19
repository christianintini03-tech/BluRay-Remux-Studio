// Lettura nativa (sola lettura) di MPLS/CLPI di una struttura BDMV gia' leggibile (copiata dalla versione nativa, invariata nella logica).
// Struttura secondo la documentazione pubblica (libbluray / BD-ROM part 3). I test usano strutture
// sintetiche generate con gli stessi presupposti: non sostituiscono una prova su dischi reali.
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Brs
{
    public class MplsStream { public int Pid = -1, Coding, Format = -1, Rate = -1, DynamicRange = -1; public string Lang = "", CodingName = ""; }

    public class Stn
    {
        public List<MplsStream> Video = new List<MplsStream>(), Audio = new List<MplsStream>(), PG = new List<MplsStream>(), IG = new List<MplsStream>();
        public List<MplsStream> SecondaryAudio = new List<MplsStream>(), SecondaryVideo = new List<MplsStream>(), DV = new List<MplsStream>();
    }

    public class PlayItem { public string Clip = "", Codec = ""; public long In, Out; public double Duration; public bool MultiAngle; public int Angles = 1, ConnectionCondition; public Stn Stn; }
    public class Mark { public int Type, PlayItem; public long Time; }

    public class Mpls
    {
        public string Path = "", Name = "", Version = "";
        public List<PlayItem> PlayItems = new List<PlayItem>();
        public List<Mark> Marks = new List<Mark>();
        public int SubPaths;
        public double Duration;
        public List<double> Chapters = new List<double>();
    }

    public class Clpi { public int AtcCount; public List<long[]> Stc = new List<long[]>(); }

    public class DiscPlaylist { public string Name = "", Path = "", Error = ""; public Mpls Mpls; public List<ClipRef> Clips = new List<ClipRef>(); }

    public class DiscStructure
    {
        public string Root = "";
        public List<string> Notes = new List<string>(), Problems = new List<string>();
        public List<DiscPlaylist> Playlists = new List<DiscPlaylist>();
    }

    public static class Disc
    {
        static readonly Dictionary<int, string> Codings = new Dictionary<int, string>
        {
            {0x01,"MPEG-1 Video"},{0x02,"MPEG-2 Video"},{0x1B,"H.264/AVC"},{0x20,"H.264/MVC"},{0xEA,"VC-1"},{0x24,"H.265/HEVC"},
            {0x03,"MPEG-1 Audio"},{0x04,"MPEG-2 Audio"},{0x80,"LPCM"},{0x81,"Dolby Digital (AC-3)"},{0x82,"DTS"},{0x83,"Dolby TrueHD"},
            {0x84,"Dolby Digital Plus (E-AC-3)"},{0x85,"DTS-HD High Resolution"},{0x86,"DTS-HD Master Audio"},{0xA1,"E-AC-3 (secondario)"},
            {0xA2,"DTS-HD (secondario)"},{0x90,"PGS"},{0x91,"IG (menu)"},{0x92,"Text subtitle"}
        };
        static readonly int[] VideoCodings = { 0x01, 0x02, 0x1B, 0x20, 0xEA, 0x24 };
        static readonly int[] AudioCodings = { 0x03, 0x04, 0x80, 0x81, 0x82, 0x83, 0x84, 0x85, 0x86, 0xA1, 0xA2 };

        public static string CodingName(int c) { string n; return Codings.TryGetValue(c, out n) ? n : string.Format("sconosciuto 0x{0:X2}", c); }

        static void Need(byte[] b, int o, int n) { if (o < 0 || o + n > b.Length) throw new InvalidDataException("MPLS/CLPI troncato (offset " + o + ")"); }
        static int U8(byte[] b, int o) { Need(b, o, 1); return b[o]; }
        static int U16(byte[] b, int o) { Need(b, o, 2); return (b[o] << 8) | b[o + 1]; }
        static long U32(byte[] b, int o) { Need(b, o, 4); return ((long)b[o] << 24) | ((long)b[o + 1] << 16) | ((long)b[o + 2] << 8) | b[o + 3]; }
        static string Ascii(byte[] b, int o, int n) { Need(b, o, n); return Encoding.ASCII.GetString(b, o, n); }

        static MplsStream Entry(byte[] b, ref int o)
        {
            int elen = U8(b, o), etype = U8(b, o + 1);
            MplsStream s = new MplsStream();
            switch (etype)
            {
                case 1: s.Pid = U16(b, o + 2); break;
                case 2: s.Pid = U16(b, o + 4); break;
                case 3: s.Pid = U16(b, o + 3); break;
                case 4: s.Pid = U16(b, o + 3); break;   // UHD DV EL: subpath_id(8) + PID(16), verificato sui byte di un MPLS reale
            }
            int a = o + 1 + elen;
            int alen = U8(b, a);
            s.Coding = U8(b, a + 1);
            s.CodingName = CodingName(s.Coding);
            if (Array.IndexOf(VideoCodings, s.Coding) >= 0)
            {
                s.Format = U8(b, a + 2) >> 4; s.Rate = U8(b, a + 2) & 0x0F;
                if (s.Coding == 0x24 && alen >= 3) s.DynamicRange = U8(b, a + 3) >> 4;
            }
            else if (Array.IndexOf(AudioCodings, s.Coding) >= 0) { s.Format = U8(b, a + 2) >> 4; s.Rate = U8(b, a + 2) & 0x0F; s.Lang = Ascii(b, a + 3, 3); }
            else if (s.Coding == 0x90 || s.Coding == 0x91) s.Lang = Ascii(b, a + 2, 3);
            else if (s.Coding == 0x92) s.Lang = Ascii(b, a + 3, 3);
            o = a + 1 + alen;
            return s;
        }

        static void SkipRefs(byte[] b, ref int p) { int n = U8(b, p); p += 2 + n; if (n % 2 == 1) p++; }

        static Stn ReadStn(byte[] b, int o)
        {
            int len = U16(b, o), end = o + 2 + len;
            int nV = U8(b, o + 4), nA = U8(b, o + 5), nPG = U8(b, o + 6), nIG = U8(b, o + 7);
            int nSA = U8(b, o + 8), nSV = U8(b, o + 9), nPiP = U8(b, o + 10), nDV = U8(b, o + 11);
            Stn s = new Stn();
            int p = o + 16;
            for (int i = 0; i < nV; i++) s.Video.Add(Entry(b, ref p));
            for (int i = 0; i < nA; i++) s.Audio.Add(Entry(b, ref p));
            for (int i = 0; i < nPG + nPiP; i++) s.PG.Add(Entry(b, ref p));
            for (int i = 0; i < nIG; i++) s.IG.Add(Entry(b, ref p));
            for (int i = 0; i < nSA; i++) { s.SecondaryAudio.Add(Entry(b, ref p)); SkipRefs(b, ref p); }
            for (int i = 0; i < nSV; i++) { s.SecondaryVideo.Add(Entry(b, ref p)); SkipRefs(b, ref p); SkipRefs(b, ref p); }
            for (int i = 0; i < nDV && p < end; i++) s.DV.Add(Entry(b, ref p));
            if (p > end) throw new InvalidDataException("STN_table incoerente");
            return s;
        }

        public static Mpls ReadMpls(string path)
        {
            byte[] b = File.ReadAllBytes(path);
            if (b.Length < 40 || Ascii(b, 0, 4) != "MPLS") throw new InvalidDataException("Non e' un file MPLS: " + path);
            Mpls m = new Mpls();
            m.Path = path; m.Name = System.IO.Path.GetFileName(path); m.Version = Ascii(b, 4, 4);
            int pl = (int)U32(b, 8), mk = (int)U32(b, 12);
            int nItems = U16(b, pl + 6);
            m.SubPaths = U16(b, pl + 8);
            int q = pl + 10;
            for (int i = 0; i < nItems; i++)
            {
                int ilen = U16(b, q);
                PlayItem it = new PlayItem();
                it.Clip = Ascii(b, q + 2, 5); it.Codec = Ascii(b, q + 7, 4);
                int flags = U16(b, q + 11);
                it.MultiAngle = ((flags >> 4) & 1) == 1; it.ConnectionCondition = flags & 0x0F;
                it.In = U32(b, q + 14); it.Out = U32(b, q + 18);
                it.Duration = (it.Out - it.In) / 45000.0;
                int r = q + 34;
                if (it.MultiAngle) { it.Angles = U8(b, r); r += 2 + 10 * Math.Max(0, it.Angles - 1); }
                it.Stn = ReadStn(b, r);
                m.PlayItems.Add(it);
                q = q + 2 + ilen;
            }
            if (mk > 0 && mk + 6 <= b.Length)
            {
                int n = U16(b, mk + 4);
                for (int i = 0; i < n; i++)
                {
                    int x = mk + 6 + 14 * i;
                    Mark k = new Mark(); k.Type = U8(b, x + 1); k.PlayItem = U16(b, x + 2); k.Time = U32(b, x + 4);
                    m.Marks.Add(k);
                }
            }
            List<double> offs = new List<double>();
            double acc = 0;
            foreach (PlayItem it in m.PlayItems) { offs.Add(acc); acc += it.Duration; }
            m.Duration = acc;
            foreach (Mark k in m.Marks)
            {
                if (k.Type != 1 || k.PlayItem >= m.PlayItems.Count) continue;
                double t = Math.Round(offs[k.PlayItem] + (k.Time - m.PlayItems[k.PlayItem].In) / 45000.0, 3);
                if (m.Chapters.Count == 0 || Math.Abs(m.Chapters[m.Chapters.Count - 1] - t) > 0.001) m.Chapters.Add(t);
            }
            return m;
        }

        public static Clpi ReadClpi(string path)
        {
            byte[] b = File.ReadAllBytes(path);
            if (b.Length < 40 || Ascii(b, 0, 4) != "HDMV") throw new InvalidDataException("Non e' un file CLPI: " + path);
            int seq = (int)U32(b, 8);
            Clpi c = new Clpi();
            c.AtcCount = U8(b, seq + 5);
            int p = seq + 6;
            for (int a = 0; a < c.AtcCount; a++)
            {
                int nStc = U8(b, p + 4);
                p += 6;
                for (int s = 0; s < nStc; s++) { c.Stc.Add(new long[] { U32(b, p + 6), U32(b, p + 10) }); p += 14; }
            }
            return c;
        }

        public static DiscStructure ReadStructure(string root)
        {
            DiscStructure res = new DiscStructure();
            res.Root = root;
            string bdmv = Path.Combine(root, "BDMV");
            foreach (string sub in new string[] { "PLAYLIST", "STREAM", "CLIPINF" })
            {
                string d = Path.Combine(bdmv, sub);
                if (!Directory.Exists(d)) { res.Problems.Add("Cartella BDMV\\" + sub + " mancante"); continue; }
                if (PathUtil.IsReparse(d)) res.Problems.Add("BDMV\\" + sub + " e' un reparse point/junction: non seguito");
            }
            if (Directory.Exists(bdmv) && PathUtil.IsReparse(bdmv)) res.Problems.Add("La cartella BDMV e' un reparse point/junction: non seguita");
            if (res.Problems.Count > 0) return res;
            if (Directory.Exists(Path.Combine(bdmv, "JAR")))
                res.Notes.Add("Disco con BD-J (menu Java): menu, giochi ed extra BD-J non sono il film principale e non vengono elaborati.");
            if (Directory.Exists(Path.Combine(root, "AACS")))
                res.Notes.Add("Cartella AACS presente: verranno accettati solo flussi gia' leggibili in chiaro; nessuna decifratura viene eseguita.");
            PathUtil.Children pl = PathUtil.SafeChildren(Path.Combine(bdmv, "PLAYLIST"));
            foreach (string s in pl.Skipped) res.Notes.Add("Reparse point ignorato: " + s);
            Dictionary<string, ClipRef> cache = new Dictionary<string, ClipRef>(StringComparer.OrdinalIgnoreCase);
            Dictionary<string, Clpi> clpis = new Dictionary<string, Clpi>(StringComparer.OrdinalIgnoreCase);
            foreach (FileInfo f in pl.Files)
            {
                if (!string.Equals(f.Extension, ".mpls", StringComparison.OrdinalIgnoreCase)) continue;
                DiscPlaylist e = new DiscPlaylist(); e.Name = f.Name; e.Path = f.FullName;
                try { e.Mpls = ReadMpls(f.FullName); }
                catch (Exception ex) { e.Error = "MPLS non leggibile: " + ex.Message; res.Playlists.Add(e); continue; }
                foreach (PlayItem it in e.Mpls.PlayItems)
                {
                    ClipRef c;
                    if (!cache.TryGetValue(it.Clip, out c))
                    {
                        c = new ClipRef(); c.Name = it.Clip; c.TsStatus = "mancante";
                        string m2 = Path.Combine(bdmv, "STREAM", it.Clip + ".m2ts");
                        if (File.Exists(m2))
                        {
                            c.Path = m2;
                            if (PathUtil.IsReparse(m2)) c.TsStatus = "reparse";
                            else
                            {
                                c.Size = new FileInfo(m2).Length;
                                try { c.TsStatus = Disk.CheckM2ts(m2); } catch (Exception ex) { c.TsStatus = "illeggibile: " + ex.Message; }
                            }
                        }
                        string cl = Path.Combine(bdmv, "CLIPINF", it.Clip + ".clpi");
                        Clpi cp = null;
                        if (File.Exists(cl) && !PathUtil.IsReparse(cl)) { try { cp = ReadClpi(cl); } catch (Exception ex) { c.ClpiError = ex.Message; } }
                        else c.ClpiError = "CLPI mancante";
                        cache[it.Clip] = c; clpis[it.Clip] = cp;
                    }
                    Clpi ci = clpis[it.Clip];
                    ClipRef r = new ClipRef();
                    r.Name = c.Name; r.Path = c.Path; r.Size = c.Size; r.TsStatus = c.TsStatus; r.ClpiError = c.ClpiError;
                    r.In = it.In; r.Out = it.Out; r.MultiAngle = it.MultiAngle;
                    r.FullCoverage = ci != null && ci.AtcCount == 1 && ci.Stc.Count == 1 && Math.Abs(it.In - ci.Stc[0][0]) <= 2 && Math.Abs(it.Out - ci.Stc[0][1]) <= 2;
                    e.Clips.Add(r);
                }
                res.Playlists.Add(e);
            }
            return res;
        }
    }
}

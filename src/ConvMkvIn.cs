// Lettore Matroska/WebM tollerante per i file in INGRESSO del convertitore (codice separato dal writer
// e dal lettore di verifica stretto MkvReader): SimpleBlock e BlockGroup, lacing Xiph/EBML/fisso, cluster e
// segment a dimensione sconosciuta, header stripping. Indicizza i frame (posizione, dimensione, tempi)
// senza caricarli in memoria. Cifratura, compressione zlib e capitoli ordinati vengono segnalati.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace Brs
{
    public static class MkvIn
    {
        const uint EBML = 0x1A45DFA3, SEGMENT = 0x18538067, CLUSTER = 0x1F43B675, INFO = 0x1549A966, TRACKS = 0x1654AE6B, CUES = 0x1C53BB6B,
            CHAPTERS = 0x1043A770, TAGS = 0x1254C367, ATTACH = 0x1941A469, SEEKHEAD = 0x114D9B74, VOID = 0xEC, CRC = 0xBF;
        static readonly HashSet<uint> Level1 = new HashSet<uint> { CLUSTER, INFO, TRACKS, CUES, CHAPTERS, TAGS, ATTACH, SEEKHEAD };

        class Src
        {
            public FileStream S; public long Len;
            public int Byte() { int b = S.ReadByte(); if (b < 0) throw new EndOfStreamException(); return b; }
            public uint Id()
            {
                int b = Byte();
                int len = b >= 0x80 ? 1 : b >= 0x40 ? 2 : b >= 0x20 ? 3 : b >= 0x10 ? 4 : 0;
                if (len == 0) throw new InvalidDataException("ID EBML non valido a offset " + (S.Position - 1));
                uint v = (uint)b; for (int i = 1; i < len; i++) v = (v << 8) | (uint)Byte(); return v;
            }
            // -1 = dimensione sconosciuta
            public long Size()
            {
                int b = Byte(); int len = 1, mask = 0x80;
                while (len <= 8 && (b & mask) == 0) { len++; mask >>= 1; }
                if (len > 8) throw new InvalidDataException("dimensione EBML non valida a offset " + (S.Position - 1));
                long v = b & (mask - 1); bool ones = v == mask - 1;
                for (int i = 1; i < len; i++) { int x = Byte(); v = (v << 8) | (uint)x; if (x != 0xFF) ones = false; }
                return ones ? -1 : v;
            }
            public byte[] Bytes(long n)
            {
                if (n < 0 || n > (64L << 20)) throw new InvalidDataException("elemento di " + n + " byte non plausibile");
                byte[] b = new byte[n]; int g = 0; while (g < n) { int k = S.Read(b, g, (int)n - g); if (k <= 0) throw new EndOfStreamException(); g += k; } return b;
            }
        }

        static ulong U(byte[] d) { ulong v = 0; foreach (byte b in d) v = (v << 8) | b; return v; }
        static double F(byte[] d)
        {
            byte[] r = (byte[])d.Clone(); Array.Reverse(r);
            if (d.Length == 4) return BitConverter.ToSingle(r, 0);
            if (d.Length == 8) return BitConverter.ToDouble(r, 0);
            return 0;
        }

        // Figli di un master in memoria (dimensioni sempre note).
        public static List<KeyValuePair<uint, byte[]>> Kids(byte[] d)
        {
            List<KeyValuePair<uint, byte[]>> r = new List<KeyValuePair<uint, byte[]>>();
            int p = 0;
            while (p < d.Length)
            {
                int b = d[p]; int il = b >= 0x80 ? 1 : b >= 0x40 ? 2 : b >= 0x20 ? 3 : b >= 0x10 ? 4 : 0;
                if (il == 0 || p + il >= d.Length) throw new InvalidDataException("ID EBML non valido");
                uint id = 0; for (int i = 0; i < il; i++) id = (id << 8) | d[p + i];
                p += il;
                int s0 = d[p]; int sl = 1, mask = 0x80; while (sl <= 8 && (s0 & mask) == 0) { sl++; mask >>= 1; }
                if (sl > 8 || p + sl > d.Length) throw new InvalidDataException("dimensione EBML non valida");
                long v = s0 & (mask - 1); for (int i = 1; i < sl; i++) v = (v << 8) | d[p + i];
                p += sl;
                if (v < 0 || p + v > d.Length) throw new InvalidDataException("elemento EBML oltre il padre");
                byte[] body = new byte[v]; Buffer.BlockCopy(d, p, body, 0, (int)v);
                r.Add(new KeyValuePair<uint, byte[]>(id, body)); p += (int)v;
            }
            return r;
        }

        public class Index
        {
            public double TimestampScale = 1000000;
            public Dictionary<int, MTrack> ByNumber = new Dictionary<int, MTrack>();
            public long[] LastBlockTs;
        }

        public static MediaInfo Read(string path, CancelFlag cancel = null, Action<long, long> progress = null)
        {
            MediaInfo mi = new MediaInfo { Path = path };
            Index ix = new Index();
            using (FileStream fs = PathUtil.OpenSource(path, 1 << 20))
            {
                Src s = new Src { S = fs, Len = fs.Length };
                mi.FileBytes = fs.Length;
                if (s.Id() != EBML) throw new InvalidDataException("non e' un file EBML");
                long hs = s.Size(); if (hs < 0) throw new InvalidDataException("header EBML a dimensione sconosciuta");
                foreach (var e in Kids(s.Bytes(hs))) if (e.Key == 0x4282) mi.Brand = Encoding.ASCII.GetString(e.Value);
                mi.Container = mi.Brand == "webm" ? "webm" : "mkv";
                if (mi.Brand != "matroska" && mi.Brand != "webm") throw new InvalidDataException("DocType '" + mi.Brand + "' non riconosciuto");
                // eventuali elementi Void prima del Segment
                uint id;
                while (true) { id = s.Id(); if (id == SEGMENT) break; long z = s.Size(); if (z < 0) throw new InvalidDataException("elemento sconosciuto prima del Segment"); fs.Position += z; }
                long segSize = s.Size();
                long segEnd = segSize < 0 ? s.Len : fs.Position + segSize;
                if (segEnd > s.Len) { mi.Notes.Add("Segment dichiarato piu' lungo del file: file troncato?"); segEnd = s.Len; mi.Blockers.Add("Il file MKV risulta troncato (Segment oltre la fine del file)."); }
                long lastProg = 0;
                bool seenCluster = false;
                while (fs.Position < segEnd)
                {
                    if (cancel != null && cancel.IsCancelled) throw new OperationCancelled();
                    if (segEnd - fs.Position < 2) break;
                    long at = fs.Position;
                    try { id = s.Id(); } catch (EndOfStreamException) { break; }
                    long size;
                    try { size = s.Size(); } catch (EndOfStreamException) { mi.Blockers.Add("Il file MKV termina a meta' di un elemento (troncato)."); break; }
                    if (id == CLUSTER)
                    {
                        seenCluster = true;
                        Cluster(s, size, segEnd, mi, ix);
                        if (progress != null && fs.Position - lastProg > (32 << 20)) { lastProg = fs.Position; progress(fs.Position, s.Len); }
                        continue;
                    }
                    if (size < 0) throw new InvalidDataException("elemento 0x" + id.ToString("X") + " a dimensione sconosciuta non supportato");
                    if (fs.Position + size > segEnd) { mi.Blockers.Add("Elemento 0x" + id.ToString("X") + " oltre la fine del file (troncato)."); break; }
                    switch (id)
                    {
                        case INFO: Info(mi, ix, s.Bytes(size)); break;
                        case TRACKS: Tracks(mi, ix, s.Bytes(size)); break;
                        case CHAPTERS: Chapters(mi, s.Bytes(size)); break;
                        case ATTACH: foreach (var e in Kids(s.Bytes(size))) if (e.Key == 0x61A7) mi.Attachments++; break;
                        case TAGS: mi.HasGlobalTags = true; fs.Position += size; break;
                        default: fs.Position += size; break;
                    }
                    if (seenCluster && id == TRACKS) mi.Blockers.Add("Tracce dichiarate dopo i cluster: struttura non supportata.");
                }
            }
            Finish(mi, ix);
            return mi;
        }

        static void Info(MediaInfo mi, Index ix, byte[] b)
        {
            double dur = -1;
            foreach (var e in Kids(b))
            {
                if (e.Key == 0x2AD7B1) ix.TimestampScale = U(e.Value);
                else if (e.Key == 0x4489) dur = F(e.Value);
                else if (e.Key == 0x7BA9) mi.Title = Encoding.UTF8.GetString(e.Value);
            }
            if (ix.TimestampScale <= 0) throw new InvalidDataException("TimestampScale nullo");
            if (dur > 0) mi.DurationSec = dur * ix.TimestampScale / 1e9;
        }

        static string CodecOf(string id)
        {
            if (id == "V_MPEG4/ISO/AVC") return "avc"; if (id == "V_MPEGH/ISO/HEVC") return "hevc"; if (id == "V_VP9") return "vp9"; if (id == "V_VP8") return "vp8";
            if (id == "V_AV1") return "av1"; if (id == "V_MPEG2") return "mpeg2"; if (id.StartsWith("A_AAC")) return "aac"; if (id == "A_AC3") return "ac3"; if (id == "A_EAC3") return "eac3";
            if (id == "A_MPEG/L3") return "mp3"; if (id == "A_OPUS") return "opus"; if (id == "A_VORBIS") return "vorbis"; if (id == "A_FLAC") return "flac";
            if (id.StartsWith("A_DTS")) return "dts"; if (id == "A_TRUEHD") return "truehd"; if (id.StartsWith("A_PCM")) return "pcm";
            if (id == "S_TEXT/UTF8") return "text"; if (id == "S_TEXT/ASS" || id == "S_TEXT/SSA" || id == "S_ASS" || id == "S_SSA") return "ass";
            if (id == "S_HDMV/PGS") return "pgs"; if (id == "S_VOBSUB") return "vobsub"; if (id == "S_TEXT/WEBVTT" || id == "D_WEBVTT/SUBTITLES") return "webvtt";
            return "altro";
        }

        static void Tracks(MediaInfo mi, Index ix, byte[] b)
        {
            foreach (var te in Kids(b))
            {
                if (te.Key != 0xAE) continue;
                MTrack t = new MTrack { Default = true, RawMkvEntry = te.Value };
                int type = 0;
                string langB = null, langIetf = null;
                foreach (var e in Kids(te.Value))
                {
                    switch (e.Key)
                    {
                        case 0xD7: t.Id = (int)U(e.Value); break;
                        case 0x83: type = (int)U(e.Value); break;
                        case 0x86: t.CodecTag = Encoding.ASCII.GetString(e.Value); break;
                        case 0x63A2: t.Config = e.Value; break;
                        case 0x22B59C: langB = Encoding.ASCII.GetString(e.Value); break;
                        case 0x22B59D: langIetf = Encoding.ASCII.GetString(e.Value); break;
                        case 0x536E: t.Name = Encoding.UTF8.GetString(e.Value); break;
                        case 0x88: t.Default = U(e.Value) != 0; break;
                        case 0x55AA: t.Forced = U(e.Value) != 0; break;
                        case 0xB9: t.Enabled = U(e.Value) != 0; break;
                        case 0x23E383: t.DefaultDurationNs = (long)U(e.Value); break;
                        case 0x56AA: t.CodecDelayNs = (long)U(e.Value); break;
                        case 0x56BB: t.SeekPreRollNs = (long)U(e.Value); break;
                        case 0xE0: Video(t, e.Value); break;
                        case 0xE1:
                            foreach (var a in Kids(e.Value))
                            {
                                if (a.Key == 0xB5) t.SampleRate = (int)Math.Round(F(a.Value));
                                else if (a.Key == 0x78B5) t.Notes.Add("frequenza di uscita " + F(a.Value) + " Hz (SBR)");
                                else if (a.Key == 0x9F) t.Channels = (int)U(a.Value);
                                else if (a.Key == 0x6264) t.BitDepth = (int)U(a.Value);
                            }
                            break;
                        case 0x6D80: Encodings(t, e.Value); break;
                        case 0x41E4:
                            {
                                uint btype = 0; byte[] rec = null;
                                foreach (var m in Kids(e.Value)) { if (m.Key == 0x41E7) btype = (uint)U(m.Value); else if (m.Key == 0x41ED) rec = m.Value; }
                                if (btype == MkvIds.DvcC || btype == MkvIds.DvvC) { t.DoviBox = btype == MkvIds.DvcC ? "dvcC" : "dvvC"; t.DoviRecord = rec; t.DoviProfile = rec != null && rec.Length > 2 ? rec[2] >> 1 : -1; }
                                else t.Notes.Add("mappatura BlockAddition tipo 0x" + btype.ToString("X"));
                                break;
                            }
                    }
                }
                t.Kind = type == 1 ? "video" : type == 2 ? "audio" : type == 17 ? "subtitle" : "data";
                t.Codec = CodecOf(t.CodecTag);
                t.Lang = langB ?? "eng";   // default Matroska
                if (langIetf != null && langB == null) t.Lang = Lang.Valid3(langIetf) ? langIetf : t.Lang;
                if (langIetf != null) t.Notes.Add("lingua BCP 47: " + langIetf);
                if (t.Lang == "") t.Lang = "und";
                t.Timescale = (long)Math.Round(1e9 / ix.TimestampScale);
                if (Math.Abs(t.Timescale * ix.TimestampScale - 1e9) > 0.5) mi.Blockers.Add("TimestampScale " + ix.TimestampScale + " non divisore di 1 s: non supportato.");
                if (t.Codec == "hevc" && t.Config != null) t.Color.BitsPerChannel = IsoReader.HvccBits(t.Config);
                if (ix.ByNumber.ContainsKey(t.Id)) throw new InvalidDataException("numero di traccia duplicato " + t.Id);
                ix.ByNumber[t.Id] = t;
                mi.Tracks.Add(t);
            }
        }

        static void Video(MTrack t, byte[] b)
        {
            foreach (var v in Kids(b))
            {
                switch (v.Key)
                {
                    case 0xB0: t.Width = (int)U(v.Value); break;
                    case 0xBA: t.Height = (int)U(v.Value); break;
                    case 0x54B0: t.DisplayWidth = (int)U(v.Value); break;
                    case 0x54BA: t.DisplayHeight = (int)U(v.Value); break;
                    case 0x54B2: if (U(v.Value) != 0) t.Notes.Add("unita' di visualizzazione non in pixel"); break;
                    case 0x9A: t.Interlaced = U(v.Value) == 1; break;
                    case 0x53B8: if (U(v.Value) != 0) t.Notes.Add("video stereoscopico 3D (StereoMode " + U(v.Value) + ")"); break;
                    case 0x55B0:
                        foreach (var c in Kids(v.Value))
                        {
                            switch (c.Key)
                            {
                                case 0x55B1: t.Color.Matrix = (int)U(c.Value); break;
                                case 0x55B2: t.Color.BitsPerChannel = (int)U(c.Value); break;
                                case 0x55B9: t.Color.Range = (int)U(c.Value); break;
                                case 0x55BA: t.Color.Transfer = (int)U(c.Value); break;
                                case 0x55BB: t.Color.Primaries = (int)U(c.Value); break;
                                case 0x55BC: t.Color.MaxCll = (int)U(c.Value); break;
                                case 0x55BD: t.Color.MaxFall = (int)U(c.Value); break;
                                case 0x55D0:
                                    t.Color.Mastering = new double[10];
                                    foreach (var m in Kids(c.Value)) if (m.Key >= 0x55D1 && m.Key <= 0x55DA) t.Color.Mastering[m.Key - 0x55D1] = F(m.Value);
                                    break;
                            }
                        }
                        break;
                    case 0x7670:
                        foreach (var p in Kids(v.Value))
                        {
                            if (p.Key == 0x7671 && U(p.Value) != 0) t.Notes.Add("proiezione video 360°/sferica");
                            else if (p.Key == 0x7675) { double roll = F(p.Value); if (Math.Abs(roll) > 0.01) { t.Rotation = -1; t.Notes.Add("rotazione Matroska (ProjectionPoseRoll " + roll + "°)"); } }
                        }
                        break;
                }
            }
        }

        static void Encodings(MTrack t, byte[] b)
        {
            foreach (var enc in Kids(b))
            {
                if (enc.Key != 0x6240) continue;
                int scope = 1;
                foreach (var e in Kids(enc.Value))
                {
                    if (e.Key == 0x5032) scope = (int)U(e.Value);
                    else if (e.Key == 0x5035) t.Problems.Add("traccia cifrata (ContentEncryption): non viene letta ne' copiata");
                    else if (e.Key == 0x5034)
                    {
                        int algo = 0; byte[] settings = null;
                        foreach (var c in Kids(e.Value)) { if (c.Key == 0x4254) algo = (int)U(c.Value); else if (c.Key == 0x4255) settings = c.Value; }
                        if (algo == 3 && (scope & 1) != 0) t.StripHeader = settings ?? new byte[0];
                        else if ((scope & 1) != 0) t.Problems.Add("frame compressi (ContentCompAlgo " + algo + "): non supportato");
                    }
                }
            }
        }

        static void Chapters(MediaInfo mi, byte[] b)
        {
            int editions = 0;
            foreach (var ed in Kids(b))
            {
                if (ed.Key != 0x45B9) continue;
                editions++;
                bool ordered = false, hidden = false;
                List<MChapter> list = new List<MChapter>();
                foreach (var x in Kids(ed.Value))
                {
                    if (x.Key == 0x45DD) ordered = U(x.Value) != 0;
                    else if (x.Key == 0x45BD) hidden = U(x.Value) != 0;
                    else if (x.Key == 0xB6) Atom(mi, x.Value, list, 0);
                }
                if (ordered) mi.ChaptersOrdered = true;
                if (editions == 1) mi.Chapters = list;
                else mi.Notes.Add("edizione di capitoli aggiuntiva n. " + editions + (hidden ? " (nascosta)" : "") + " con " + list.Count + " capitoli");
            }
            if (editions > 1) mi.Losses.Add("Capitoli: " + editions + " edizioni presenti, viene trasferita solo la prima.");
        }

        static void Atom(MediaInfo mi, byte[] b, List<MChapter> list, int depth)
        {
            MChapter c = new MChapter();
            bool hidden = false;
            foreach (var x in Kids(b))
            {
                switch (x.Key)
                {
                    case 0x91: c.StartNs = (long)U(x.Value); break;
                    case 0x92: c.EndNs = (long)U(x.Value); break;
                    case 0x98: hidden = U(x.Value) != 0; break;
                    case 0x6E67: mi.ChaptersOrdered = true; break;
                    case 0x80:
                        foreach (var dsp in Kids(x.Value))
                        {
                            if (dsp.Key == 0x85 && c.Name.Length == 0) c.Name = Encoding.UTF8.GetString(dsp.Value);
                            else if (dsp.Key == 0x437C && c.Lang.Length == 0) c.Lang = Encoding.ASCII.GetString(dsp.Value);
                        }
                        break;
                    case 0xB6:
                        if (depth == 0) mi.Notes.Add("capitoli annidati: vengono considerati solo quelli di primo livello");
                        break;
                }
            }
            if (!hidden && depth == 0) list.Add(c);
        }

        static void Cluster(Src s, long size, long segEnd, MediaInfo mi, Index ix)
        {
            FileStream fs = s.S;
            long end = size < 0 ? segEnd : fs.Position + size;
            if (end > segEnd) { mi.Blockers.Add("Cluster oltre la fine del file (troncato)."); end = segEnd; }
            long ts = -1;
            while (fs.Position < end)
            {
                long at = fs.Position;
                if (end - at < 2) { fs.Position = end; break; }
                uint id = s.Id();
                if (size < 0 && (Level1.Contains(id) || id == SEGMENT)) { fs.Position = at; return; }
                long sz = s.Size();
                if (sz < 0) throw new InvalidDataException("elemento a dimensione sconosciuta dentro un cluster");
                long bodyEnd = fs.Position + sz;
                if (bodyEnd > end) { mi.Blockers.Add("Blocco oltre la fine del cluster o del file (troncato) a offset " + at + "."); fs.Position = end; return; }
                if (id == 0xE7) ts = (long)U(s.Bytes(sz));
                else if (id == 0xA3) { if (ts < 0) throw new InvalidDataException("SimpleBlock prima del Timestamp del cluster"); Block(s, sz, ts, true, true, -1, false, mi, ix); }
                else if (id == 0xA0)
                {
                    if (ts < 0) throw new InvalidDataException("BlockGroup prima del Timestamp del cluster");
                    long blockPos = -1, blockSize = 0, dur = -1; bool refd = false, additions = false;
                    while (fs.Position < bodyEnd)
                    {
                        uint cid = s.Id(); long cs = s.Size();
                        if (cs < 0) throw new InvalidDataException("dimensione sconosciuta nel BlockGroup");
                        if (cid == 0xA1) { blockPos = fs.Position; blockSize = cs; fs.Position += cs; }
                        else if (cid == 0x9B) dur = (long)U(s.Bytes(cs));
                        else if (cid == 0xFB) { refd = true; fs.Position += cs; }
                        else if (cid == 0x75A1) { additions = true; fs.Position += cs; }
                        else fs.Position += cs;
                    }
                    if (blockPos >= 0)
                    {
                        long back = fs.Position; fs.Position = blockPos;
                        Block(s, blockSize, ts, false, !refd, dur, additions, mi, ix);
                        fs.Position = back;
                    }
                }
                fs.Position = bodyEnd;
            }
        }

        static void Block(Src s, long size, long clusterTs, bool isSimple, bool groupKey, long dur, bool additions, MediaInfo mi, Index ix)
        {
            FileStream fs = s.S;
            long start = fs.Position, end = start + size;
            // numero di traccia (vint), timestamp relativo (16 bit), flag
            int b0 = s.Byte(); int tl = 1, tm = 0x80; while (tl <= 8 && (b0 & tm) == 0) { tl++; tm >>= 1; }
            long track = b0 & (tm - 1); for (int i = 1; i < tl; i++) track = (track << 8) | (uint)s.Byte();
            int hi = s.Byte(), lo = s.Byte(); short rel = (short)((hi << 8) | lo);
            int flags = s.Byte();
            MTrack t;
            if (!ix.ByNumber.TryGetValue((int)track, out t)) { mi.Notes.Add("blocco della traccia " + track + " non dichiarata"); fs.Position = end; return; }
            // SimpleBlock: keyframe nel byte dei flag; BlockGroup: keyframe se non c'e' ReferenceBlock
            bool isKey = isSimple ? (flags & 0x80) != 0 : groupKey;
            if (dur >= 0) t.HasDurations = true;
            if (additions) t.HasBlockAdditions = true;
            int lacing = (flags >> 1) & 3;
            long tsAbs = clusterTs + rel;
            List<long> sizes = new List<long>();
            if (lacing == 0) sizes.Add(end - fs.Position);
            else
            {
                int frames = s.Byte() + 1;
                long payloadStart, total = 0;
                if (lacing == 1)   // Xiph
                {
                    for (int i = 0; i < frames - 1; i++) { long v = 0; int x; do { x = s.Byte(); v += x; } while (x == 255); sizes.Add(v); total += v; }
                }
                else if (lacing == 3)   // EBML
                {
                    long first = ReadVint(s, false); sizes.Add(first); total += first; long prev = first;
                    for (int i = 1; i < frames - 1; i++) { long d = ReadVint(s, true); prev += d; if (prev < 0) throw new InvalidDataException("lacing EBML non valido"); sizes.Add(prev); total += prev; }
                }
                payloadStart = fs.Position;
                if (lacing == 2)   // fisso
                {
                    long all = end - payloadStart; if (all % frames != 0) throw new InvalidDataException("lacing fisso non divisibile");
                    for (int i = 0; i < frames; i++) sizes.Add(all / frames);
                }
                else { long last = end - payloadStart - total; if (last < 0) throw new InvalidDataException("lacing oltre la fine del blocco"); sizes.Add(last); }
            }
            long pos = fs.Position;
            long frameDur = sizes.Count > 1 ? LacedDuration(t, ix.TimestampScale) : 0;
            if (sizes.Count > 1 && frameDur <= 0) t.Problems.Add("frame raggruppati (lacing) senza durata nota: non supportato");
            for (int i = 0; i < sizes.Count; i++)
            {
                MSample sm = new MSample { Pos = pos, Size = (int)sizes[i], Dts = tsAbs + i * frameDur, Cto = 0, Key = isKey || t.Kind != "video", Dur = dur >= 0 && sizes.Count == 1 ? dur : -1 };
                t.Samples.Add(sm);
                pos += sizes[i];
            }
            fs.Position = end;
        }

        static long ReadVint(Src s, bool signed)
        {
            int b = s.Byte(); int len = 1, mask = 0x80; while (len <= 8 && (b & mask) == 0) { len++; mask >>= 1; }
            long v = b & (mask - 1); for (int i = 1; i < len; i++) v = (v << 8) | (uint)s.Byte();
            if (signed) v -= (1L << (7 * len - 1)) - 1;
            return v;
        }

        // Durata (in unita' di TimestampScale) di un frame dentro un blocco con lacing.
        static long LacedDuration(MTrack t, double scale)
        {
            if (t.DefaultDurationNs > 0) return (long)Math.Round(t.DefaultDurationNs / scale);
            int spf = t.Codec == "aac" ? 1024 : t.Codec == "ac3" || t.Codec == "eac3" ? 1536 : t.Codec == "mp3" ? 1152 : 0;
            if (spf > 0 && t.SampleRate > 0) return (long)Math.Round(spf * 1e9 / t.SampleRate / scale);
            return 0;
        }

        // Ricostruisce DTS (Matroska memorizza solo il PTS, in ordine di decodifica) e le durate.
        static void Finish(MediaInfo mi, Index ix)
        {
            foreach (MTrack t in mi.Tracks)
            {
                List<MSample> sm = t.Samples;
                int n = sm.Count;
                if (n == 0) continue;
                long[] pts = sm.Select(x => x.Dts).ToArray();   // in Block il campo Dts contiene il PTS
                long ddur = t.DefaultDurationNs > 0 ? (long)Math.Round(t.DefaultDurationNs / ix.TimestampScale) : 0;
                if (t.Kind == "video")
                {
                    long[] sorted = (long[])pts.Clone(); Array.Sort(sorted);
                    long delay = 0;
                    for (int i = 0; i < n; i++) delay = Math.Max(delay, sorted[i] - pts[i]);
                    // durata di ogni frame in ordine di presentazione
                    Dictionary<long, long> durByPts = new Dictionary<long, long>();
                    for (int i = 0; i < n; i++)
                    {
                        long d = i + 1 < n ? sorted[i + 1] - sorted[i] : (ddur > 0 ? ddur : (i > 0 ? sorted[i] - sorted[i - 1] : 1));
                        if (!durByPts.ContainsKey(sorted[i])) durByPts[sorted[i]] = d;
                        else t.Problems.Add("due frame video con lo stesso timestamp " + sorted[i]);
                    }
                    for (int i = 0; i < n; i++)
                    {
                        MSample x = sm[i];
                        long dts = sorted[i] - delay;
                        x.Cto = pts[i] - dts; x.Dts = dts;
                        x.Dur = i + 1 < n ? (sorted[i + 1] - delay) - dts : durByPts[sorted[n - 1]];
                        if (x.Dur <= 0) x.Dur = 1;
                        sm[i] = x;
                    }
                }
                else
                {
                    for (int i = 0; i < n; i++)
                    {
                        MSample x = sm[i];
                        if (i + 1 < n && pts[i + 1] < pts[i] && t.Kind == "audio") t.Problems.Add("timestamp audio non crescenti");
                        if (x.Dur < 0) x.Dur = i + 1 < n ? Math.Max(0, pts[i + 1] - pts[i]) : (ddur > 0 ? ddur : (i > 0 ? sm[i - 1].Dur : 1));
                        if (t.Kind == "audio" && i + 1 == n && ddur > 0) x.Dur = ddur;
                        sm[i] = x;
                    }
                }
                if (t.StripHeader != null && t.StripHeader.Length > 0) t.Notes.Add("header stripping: " + t.StripHeader.Length + " byte ripristinati in ogni frame");
            }
            if (mi.DurationSec <= 0) mi.DurationSec = mi.Tracks.Where(x => x.Samples.Count > 0).Select(x => x.DurationSec).DefaultIfEmpty(0).Max();
        }
    }
}

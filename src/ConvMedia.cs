// Convertitore di file video: modello comune delle tracce lette dai contenitori (MP4/MOV, MKV/WebM),
// riconoscimento del formato dal CONTENUTO (mai dalla sola estensione), lingue e colore.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace Brs
{
    public struct MSample
    {
        public long Pos;      // offset nel file sorgente
        public int Size;
        public long Dts;      // unita' della timescale della traccia
        public long Cto;      // PTS - DTS (puo' essere negativo per ctts v1)
        public long Dur;
        public bool Key;
        public long Pts { get { return Dts + Cto; } }
    }

    public class MColor
    {
        public int Primaries = -1, Transfer = -1, Matrix = -1, Range = -1, MaxCll = -1, MaxFall = -1, BitsPerChannel = -1;
        public double[] Mastering;   // Rx Ry Gx Gy Bx By Wx Wy Lmax Lmin
        public bool IsHdr { get { return Transfer == 16 || Transfer == 18; } }   // PQ (SMPTE 2084) o HLG
        public bool Any { get { return Primaries >= 0 || Transfer >= 0 || Matrix >= 0 || Range >= 0 || MaxCll >= 0 || Mastering != null; } }
        public string Describe()
        {
            if (!Any) return "non indicato";
            string tr = Transfer == 16 ? "PQ/HDR10" : Transfer == 18 ? "HLG" : Transfer == 1 ? "BT.709" : Transfer < 0 ? "?" : Transfer.ToString();
            string pr = Primaries == 9 ? "BT.2020" : Primaries == 1 ? "BT.709" : Primaries < 0 ? "?" : Primaries.ToString();
            string s = "primarie " + pr + ", trasferimento " + tr;
            if (Mastering != null) s += ", mastering display";
            if (MaxCll >= 0) s += ", MaxCLL " + MaxCll + "/MaxFALL " + MaxFall;
            return s;
        }
    }

    public class MChapter { public long StartNs, EndNs = -1; public string Name = ""; public string Lang = ""; }

    public class MTrack
    {
        public int Id;                       // numero di traccia nel contenitore sorgente
        public string Kind = "";             // video, audio, subtitle, data
        public string Codec = "";            // avc, hevc, aac, ac3, eac3, mp3, opus, vorbis, flac, dts, truehd, pcm, vp8, vp9, av1, text, ass, pgs, vobsub, tx3g, altro
        public string CodecTag = "";         // identificativo originale (fourcc MP4 o CodecID Matroska)
        public byte[] Config;                // avcC, hvcC, AudioSpecificConfig, ...
        public string Lang = "und", Name = "";
        public bool Default, Forced, Enabled = true;
        public int Width, Height, DisplayWidth, DisplayHeight, ParNum, ParDen;
        public int Channels, SampleRate, BitDepth;
        public int Rotation;                 // gradi in senso orario: 0, 90, 180, 270; -1 = matrice non standard
        public int[] Matrix;                 // matrice tkhd (9 valori) se presente
        public bool Interlaced;
        public MColor Color = new MColor();
        public string DoviBox = "";          // dvcC / dvvC
        public byte[] DoviRecord;
        public int DoviProfile = -1;
        public long Timescale = 1000;
        public List<MSample> Samples = new List<MSample>();
        public long DefaultDurationNs;
        public long CodecDelayNs, SeekPreRollNs;
        // Edit list MP4 (unita': timescale del filmato per la durata, della traccia per media_time)
        public List<long[]> Edits = new List<long[]>();   // {segment_duration, media_time, rate*65536}
        public long MovieTimescale = 1000;
        public byte[] StripHeader;           // MKV: header stripping (ContentCompAlgo 3)
        public byte[] RawMkvEntry;           // corpo grezzo della TrackEntry Matroska
        public bool HasBlockAdditions, HasDurations;
        public List<string> Problems = new List<string>();   // impedimenti per la copia di questa traccia
        public List<string> Notes = new List<string>();
        public int ChapterTrackFor = -1;     // MP4: traccia testo usata come capitoli (tref 'chap')
        public bool IsChapterTrack;
        public string Handler = "";

        public long DurationTs
        {
            get
            {
                if (Samples.Count == 0) return 0;
                long min = long.MaxValue, max = long.MinValue;
                foreach (MSample s in Samples) { if (s.Pts < min) min = s.Pts; if (s.Pts + s.Dur > max) max = s.Pts + s.Dur; }
                return max - min;
            }
        }
        public double DurationSec { get { return Timescale > 0 ? DurationTs / (double)Timescale : 0; } }
        public long Bytes { get { long b = 0; foreach (MSample s in Samples) b += s.Size; return b; } }

        public string Describe()
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("#" + Id + " " + KindIt(Kind) + " " + CodecName(Codec) + (CodecTag.Length > 0 ? " (" + CodecTag + ")" : ""));
            if (Kind == "video")
            {
                sb.Append(" " + Width + "x" + Height);
                if (Samples.Count > 1 && DurationSec > 0) sb.Append(" " + (Samples.Count / DurationSec).ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) + " fps");
                if (Rotation != 0) sb.Append(Rotation > 0 ? " rotazione " + Rotation + "°" : " matrice di visualizzazione non standard");
                if (Interlaced) sb.Append(" interlacciato");
                if (Color.Any) sb.Append(", colore: " + Color.Describe());
                if (DoviBox.Length > 0) sb.Append(", Dolby Vision profilo " + DoviProfile + " (" + DoviBox + ")");
            }
            else if (Kind == "audio") sb.Append(" " + Channels + " canali " + SampleRate + " Hz");
            if (Kind != "video") sb.Append(" [" + Lang + "]");
            if (Name.Length > 0) sb.Append(" \"" + Name + "\"");
            if (Default) sb.Append(" predefinita");
            if (Forced) sb.Append(" forzata");
            if (IsChapterTrack) sb.Append(" (traccia capitoli)");
            sb.Append(", " + Samples.Count + " campioni");
            return sb.ToString();
        }

        public static string KindIt(string k) { return k == "video" ? "video" : k == "audio" ? "audio" : k == "subtitle" ? "sottotitoli" : "dati"; }
        public static string CodecName(string c)
        {
            switch (c)
            {
                case "avc": return "H.264/AVC"; case "hevc": return "H.265/HEVC"; case "aac": return "AAC"; case "ac3": return "Dolby Digital (AC-3)";
                case "eac3": return "Dolby Digital Plus (E-AC-3)"; case "mp3": return "MP3"; case "opus": return "Opus"; case "vorbis": return "Vorbis";
                case "flac": return "FLAC"; case "dts": return "DTS"; case "truehd": return "Dolby TrueHD"; case "pcm": return "PCM"; case "vp8": return "VP8";
                case "vp9": return "VP9"; case "av1": return "AV1"; case "text": return "testo SRT/UTF-8"; case "tx3g": return "testo MP4 (tx3g)";
                case "ass": return "testo ASS/SSA"; case "pgs": return "immagini PGS"; case "vobsub": return "immagini VobSub"; case "mpeg2": return "MPEG-2 video";
            }
            return c.Length > 0 ? c : "sconosciuto";
        }
    }

    public class MediaInfo
    {
        public string Path = "", Container = "", Brand = "", Title = "";
        public long FileBytes;
        public double DurationSec;
        public List<MTrack> Tracks = new List<MTrack>();
        public List<MChapter> Chapters = new List<MChapter>();
        public List<string> Blockers = new List<string>();    // impediscono qualsiasi copia senza perdita
        public List<string> Losses = new List<string>();      // elementi non trasferibili da elencare prima di scrivere
        public List<string> Notes = new List<string>();
        public bool ChaptersOrdered, Fragmented, Encrypted;
        public int Attachments;
        public bool HasGlobalTags;
        public MTrack Track(int id) { foreach (MTrack t in Tracks) if (t.Id == id) return t; return null; }
        public IEnumerable<MTrack> Media { get { return Tracks.Where(t => !t.IsChapterTrack); } }
    }

    public static class Sniff
    {
        // Riconosce il contenitore dai primi byte del file. Ritorna mp4, mov, mkv, webm, ts, m2ts, avi oppure "".
        public static string Container(string path, out string brand)
        {
            brand = "";
            byte[] h = new byte[4096];
            int n;
            using (FileStream fs = PathUtil.OpenSource(path, 65536))
            {
                n = 0; while (n < h.Length) { int k = fs.Read(h, n, h.Length - n); if (k <= 0) break; n += k; }
            }
            if (n >= 12 && h[0] == 0x1A && h[1] == 0x45 && h[2] == 0xDF && h[3] == 0xA3)
            {
                string dt = Encoding.ASCII.GetString(h, 0, n);
                int i = dt.IndexOf("webm", StringComparison.Ordinal), j = dt.IndexOf("matroska", StringComparison.Ordinal);
                if (i >= 0 && (j < 0 || i < j)) { brand = "webm"; return "webm"; }
                brand = "matroska"; return "mkv";
            }
            if (n >= 12 && h[0] == 'R' && h[1] == 'I' && h[2] == 'F' && h[3] == 'F' && h[8] == 'A' && h[9] == 'V' && h[10] == 'I') { brand = "AVI"; return "avi"; }
            if (n >= 8)
            {
                string t = Encoding.ASCII.GetString(h, 4, 4);
                if (t == "ftyp" && n >= 12)
                {
                    brand = Encoding.ASCII.GetString(h, 8, 4);
                    return brand == "qt  " ? "mov" : "mp4";
                }
                if (t == "moov" || t == "mdat" || t == "wide" || t == "free" || t == "skip") { brand = "(senza ftyp)"; return "mov"; }
            }
            if (n >= 188 * 3 && h[0] == 0x47 && h[188] == 0x47 && h[376] == 0x47) { brand = "MPEG-TS"; return "ts"; }
            if (n >= 192 * 3 && h[4] == 0x47 && h[196] == 0x47 && h[388] == 0x47) { brand = "BDAV M2TS"; return "m2ts"; }
            return "";
        }

        public static string ContainerName(string c)
        {
            switch (c)
            {
                case "mp4": return "MP4"; case "mov": return "QuickTime MOV"; case "mkv": return "Matroska MKV"; case "webm": return "WebM";
                case "ts": return "MPEG-TS"; case "m2ts": return "M2TS (BDAV)"; case "avi": return "AVI";
            }
            return "non riconosciuto";
        }

        // Estensioni coerenti con il contenuto (solo per avvisare: il formato si decide dal contenuto).
        public static bool ExtensionMatches(string c, string ext)
        {
            ext = (ext ?? "").ToLowerInvariant();
            switch (c)
            {
                case "mp4": return ext == ".mp4" || ext == ".m4v" || ext == ".mov";
                case "mov": return ext == ".mov" || ext == ".mp4" || ext == ".qt";
                case "mkv": return ext == ".mkv" || ext == ".mk3d";
                case "webm": return ext == ".webm" || ext == ".mkv";
                case "ts": return ext == ".ts" || ext == ".mts" || ext == ".m2t" || ext == ".tsv";
                case "m2ts": return ext == ".m2ts" || ext == ".mts";
                case "avi": return ext == ".avi";
            }
            return false;
        }
    }

    public static class Lang
    {
        // ISO 639-2/B (Matroska) <-> ISO 639-2/T (MP4): le differenze piu' comuni.
        static readonly string[][] BT = { new[] { "ger", "deu" }, new[] { "fre", "fra" }, new[] { "chi", "zho" }, new[] { "dut", "nld" }, new[] { "gre", "ell" },
            new[] { "cze", "ces" }, new[] { "per", "fas" }, new[] { "rum", "ron" }, new[] { "slo", "slk" }, new[] { "ice", "isl" }, new[] { "mac", "mkd" },
            new[] { "alb", "sqi" }, new[] { "arm", "hye" }, new[] { "baq", "eus" }, new[] { "bur", "mya" }, new[] { "geo", "kat" }, new[] { "may", "msa" },
            new[] { "wel", "cym" }, new[] { "tib", "bod" } };
        public static string ToT(string b) { foreach (string[] p in BT) if (p[0] == b) return p[1]; return b; }
        public static string ToB(string t) { foreach (string[] p in BT) if (p[1] == t) return p[0]; return t; }
        public static bool Valid3(string s) { return s != null && s.Length == 3 && s.All(c => c >= 'a' && c <= 'z'); }

        // Codice MP4 (mdhd): 3 lettere compresse in 15 bit; 0x7FFF / 0 = non definito; valori < 0x400 sono codici Macintosh.
        public static string FromMp4(int code)
        {
            if (code == 0x7FFF || code == 0x55C4) return "und";
            if (code < 0x400) return code == 0 ? "eng" : "und";
            char a = (char)(((code >> 10) & 31) + 0x60), b = (char)(((code >> 5) & 31) + 0x60), c = (char)((code & 31) + 0x60);
            string s = new string(new[] { a, b, c });
            return Valid3(s) ? ToB(s) : "und";
        }
        public static int ToMp4(string lang)
        {
            string t = ToT(Valid3(lang) ? lang : "und");
            return ((t[0] - 0x60) << 10) | ((t[1] - 0x60) << 5) | (t[2] - 0x60);
        }
    }

    // H.264: dal primo SPS dell'avcC ricava se il flusso puo' contenere campi interlacciati (frame_mbs_only_flag = 0).
    // Ritorna 1 interlacciabile, 0 solo progressivo, -1 non determinabile.
    public static class AvcInfo
    {
        public static int MaybeInterlaced(byte[] avcC)
        {
            try
            {
                if (avcC == null || avcC.Length < 8 || (avcC[5] & 31) == 0) return -1;
                int len = (avcC[6] << 8) | avcC[7];
                if (8 + len > avcC.Length || len < 4) return -1;
                byte[] sps = Rbsp.Unescape(avcC, 9, len - 1);   // senza l'intestazione NAL
                BitReader br = new BitReader(sps);
                int profile = (int)br.U(8); br.U(8); br.U(8); br.Ue();
                if (profile == 100 || profile == 110 || profile == 122 || profile == 244 || profile == 44 || profile == 83 || profile == 86 || profile == 118 || profile == 128 || profile == 138 || profile == 139 || profile == 134 || profile == 135)
                {
                    long chroma = br.Ue(); if (chroma == 3) br.U1();
                    br.Ue(); br.Ue(); br.U1();
                    if (br.U1() == 1)
                        for (int i = 0; i < (chroma != 3 ? 8 : 12); i++)
                            if (br.U1() == 1)
                            {
                                int size = i < 6 ? 16 : 64; long last = 8, next = 8;
                                for (int j = 0; j < size; j++) { if (next != 0) next = (last + br.Se() + 256) % 256; last = next == 0 ? last : next; }
                            }
                }
                br.Ue();
                long poc = br.Ue();
                if (poc == 0) br.Ue();
                else if (poc == 1) { br.U1(); br.Se(); br.Se(); long n = br.Ue(); for (long i = 0; i < n; i++) br.Se(); }
                br.Ue(); br.U1(); br.Ue(); br.Ue();
                return br.U1() == 1 ? 0 : 1;
            }
            catch { return -1; }
        }
    }

    // Rotazione dalla matrice tkhd (valori 16.16 per a,b,c,d).
    public static class Rot
    {
        public static int FromMatrix(int[] m)
        {
            if (m == null || m.Length < 5) return 0;
            int a = m[0], b = m[1], c = m[3], d = m[4];
            const int one = 0x10000;
            if (a == one && b == 0 && c == 0 && d == one) return 0;
            if (a == 0 && b == one && c == -one && d == 0) return 90;
            if (a == -one && b == 0 && c == 0 && d == -one) return 180;
            if (a == 0 && b == -one && c == one && d == 0) return 270;
            return -1;
        }
        public static int[] ToMatrix(int deg, int w, int h)
        {
            const int one = 0x10000;
            int[] m = { one, 0, 0, 0, one, 0, 0, 0, 0x40000000 };
            if (deg == 90) { m[0] = 0; m[1] = one; m[3] = -one; m[4] = 0; m[6] = h << 16; }
            else if (deg == 180) { m[0] = -one; m[4] = -one; m[6] = w << 16; m[7] = h << 16; }
            else if (deg == 270) { m[0] = 0; m[1] = -one; m[3] = one; m[4] = 0; m[7] = w << 16; }
            return m;
        }
    }

    // Lettura big-endian da array.
    public static class BE
    {
        public static int U16(byte[] b, int p) { return (b[p] << 8) | b[p + 1]; }
        public static int I16(byte[] b, int p) { return (short)((b[p] << 8) | b[p + 1]); }
        public static int U24(byte[] b, int p) { return (b[p] << 16) | (b[p + 1] << 8) | b[p + 2]; }
        public static uint U32(byte[] b, int p) { return (uint)((b[p] << 24) | (b[p + 1] << 16) | (b[p + 2] << 8) | b[p + 3]); }
        public static int I32(byte[] b, int p) { return (int)U32(b, p); }
        public static long U64(byte[] b, int p) { return ((long)U32(b, p) << 32) | U32(b, p + 4); }
        public static string Fcc(byte[] b, int p) { return Encoding.ASCII.GetString(b, p, 4); }
    }
}

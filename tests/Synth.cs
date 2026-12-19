// Generatore di dischi BDMV sintetici per i test (codice di scrittura separato dal demuxer dell'app).
// Produce flussi elementari con valori noti, li impacchetta in M2TS (192 byte/pacchetto), scrive MPLS e CLPI.
// Le impronte attese sono calcolate qui direttamente dai NAL/frame generati, non passando dal demuxer.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace BrsTest
{
    public class BitW
    {
        readonly List<byte> _b = new List<byte>();
        int _bit;
        public void U(int n, long v) { for (int i = n - 1; i >= 0; i--) Bit((int)((v >> i) & 1)); }
        public void Bit(int v)
        {
            if (_bit == 0) _b.Add(0);
            if (v != 0) _b[_b.Count - 1] |= (byte)(0x80 >> _bit);
            _bit = (_bit + 1) & 7;
        }
        public void Ue(long v) { long x = v + 1; int len = 0; while ((x >> len) > 1) len++; U(len, 0); U(len + 1, x); }
        public void Se(long v) { Ue(v <= 0 ? -2 * v : 2 * v - 1); }
        public byte[] Rbsp() { Bit(1); while (_bit != 0) Bit(0); return _b.ToArray(); }
    }

    public static class NalW
    {
        public static byte[] Escape(byte[] r)
        {
            List<byte> o = new List<byte>();
            int z = 0;
            foreach (byte b in r)
            {
                if (z >= 2 && b <= 3) { o.Add(3); z = 0; }
                o.Add(b);
                z = b == 0 ? z + 1 : 0;
            }
            return o.ToArray();
        }
        public static byte[] Hevc(int type, byte[] rbsp) { return new byte[] { (byte)(type << 1), 1 }.Concat(Escape(rbsp)).ToArray(); }
        public static byte[] Avc(int nalRefIdc, int type, byte[] rbsp) { return new byte[] { (byte)((nalRefIdc << 5) | type) }.Concat(Escape(rbsp)).ToArray(); }
    }

    public class Rnd
    {
        Random _r;
        public Rnd(int seed) { _r = new Random(seed); }
        public byte[] NonZero(int n) { byte[] b = new byte[n]; for (int i = 0; i < n; i++) b[i] = (byte)_r.Next(1, 256); return b; }
        public byte[] Any(int n) { byte[] b = new byte[n]; _r.NextBytes(b); return b; }
        public int Next(int a, int b) { return _r.Next(a, b); }
    }

    // Un PES da scrivere: payload ES + tempi (90 kHz).
    public class EsUnit { public byte[] Data; public long Pts = -1, Dts = -1; public int StreamIdExt = -1; public int StreamId = 0xE0; }

    public class EsTrack
    {
        public int Pid, StreamType;
        public List<byte[]> Descriptors = new List<byte[]>();
        public List<EsUnit> Units = new List<EsUnit>();
        public bool DeclaredLength;   // PES_packet_length valorizzato (audio/sottotitoli)
    }

    public class ClipSpec
    {
        public string Name = "00001";
        public List<EsTrack> Tracks = new List<EsTrack>();
        public long In45, Out45;
        public bool Encrypted;
        public int DropPid = -1, DropAfterPackets = 50, DupPid = -1, DupAt = 70; public bool DupIdentical;
        public bool ClpiWider;    // presentazione CLPI piu' ampia della playlist (clip usata solo in parte)
    }

    public class StnSpec
    {
        public List<int[]> Video = new List<int[]>();       // pid, coding, format, rate, dynamicRange
        public List<object[]> Audio = new List<object[]>(); // pid, coding, lang
        public List<object[]> Pg = new List<object[]>();    // pid, coding, lang
        public List<int[]> Dv = new List<int[]>();          // pid, coding
    }

    public class PlaylistSpec
    {
        public string Name = "00001";
        public List<ClipSpec> Clips = new List<ClipSpec>();
        public StnSpec Stn = new StnSpec();
        public List<long[]> Marks = new List<long[]>(); // indice play item, tempo 45 kHz
        public bool MultiAngle;
    }

    // ------------------------------------------------------------------ flussi elementari
    public class VideoExpect
    {
        public List<byte[]> Bl = new List<byte[]>(), El = new List<byte[]>(), Rpu = new List<byte[]>(), H10p = new List<byte[]>();
        public List<long> PtsDecodeOrder = new List<long>();
        public long Aus, Irap;
        public byte[] Vps, Sps, Pps;
        public static string Hash(List<byte[]> l)
        {
            using (SHA256 s = SHA256.Create())
            {
                foreach (byte[] n in l) { byte[] len = { (byte)(n.Length >> 24), (byte)(n.Length >> 16), (byte)(n.Length >> 8), (byte)n.Length }; s.TransformBlock(len, 0, 4, null, 0); s.TransformBlock(n, 0, n.Length, null, 0); }
                s.TransformFinalBlock(new byte[0], 0, 0);
                return string.Concat(s.Hash.Select(b => b.ToString("x2")).ToArray());
            }
        }
    }

    public static class Es
    {
        public static byte[] HevcSps(int width, int height, bool vui)
        {
            BitW w = new BitW();
            w.U(4, 0); w.U(3, 0); w.U(1, 1);
            w.U(2, 0); w.U(1, 0); w.U(5, 2); w.U(32, 0x20000000L);
            w.U(8, 0x90); w.U(8, 0); w.U(8, 0); w.U(8, 0); w.U(8, 0); w.U(8, 0);
            w.U(8, 153);
            w.Ue(0); w.Ue(1); w.Ue(width); w.Ue(height); w.U(1, 0);
            w.Ue(2); w.Ue(2); w.Ue(4);
            w.U(1, 1); w.Ue(4); w.Ue(2); w.Ue(0);
            w.Ue(0); w.Ue(3); w.Ue(0); w.Ue(3); w.Ue(1); w.Ue(1);
            w.U(1, 0); w.U(1, 1); w.U(1, 1); w.U(1, 0);
            w.Ue(2);
            w.Ue(2); w.Ue(0); w.Ue(0); w.U(1, 1); w.Ue(1); w.U(1, 1);            // set 0: 2 negativi
            w.U(1, 1); w.U(1, 0); w.Ue(0); w.U(1, 1); w.U(1, 0); w.U(1, 1); w.U(1, 1); // set 1 predetto (3 voci)
            w.U(1, 0); w.U(1, 1); w.U(1, 1);
            w.U(1, vui ? 1 : 0);
            if (vui)
            {
                w.U(1, 1); w.U(8, 1);       // aspect ratio 1:1
                w.U(1, 0);                  // overscan
                w.U(1, 1); w.U(3, 5); w.U(1, 0); w.U(1, 1); w.U(8, 9); w.U(8, 16); w.U(8, 9);
                w.U(1, 0); w.U(1, 0); w.U(1, 0); w.U(1, 0); w.U(1, 0); w.U(1, 0); w.U(1, 0);
            }
            w.U(1, 0);
            return NalW.Hevc(33, w.Rbsp());
        }

        public static byte[] Sei(int type, byte[] payload)
        {
            List<byte> r = new List<byte>();
            int t = type; while (t >= 255) { r.Add(255); t -= 255; } r.Add((byte)t);
            int s = payload.Length; while (s >= 255) { r.Add(255); s -= 255; } r.Add((byte)s);
            r.AddRange(payload);
            r.Add(0x80);
            return r.ToArray();
        }

        public static byte[] MasteringPayload()
        {
            int[] v = { 13250, 34500, 7500, 3000, 34000, 16000, 15635, 16450 };
            List<byte> b = new List<byte>();
            foreach (int x in v) { b.Add((byte)(x >> 8)); b.Add((byte)x); }
            uint max = 10000000, min = 50;
            b.AddRange(new byte[] { (byte)(max >> 24), (byte)(max >> 16), (byte)(max >> 8), (byte)max, (byte)(min >> 24), (byte)(min >> 16), (byte)(min >> 8), (byte)min });
            return b.ToArray();
        }

        static byte[] AnnexB(List<byte[]> nals)
        {
            MemoryStream m = new MemoryStream();
            bool first = true;
            foreach (byte[] n in nals) { if (first) m.WriteByte(0); first = false; m.Write(new byte[] { 0, 0, 1 }, 0, 3); m.Write(n, 0, n.Length); }
            return m.ToArray();
        }

        public class VideoOptions
        {
            public bool Hevc = true, Hdr10 = true, Hdr10Plus, RpuInBl, El, Aud = true, Vui = true, SkipLastEl;
            public int Frames = 48, Gop = 24;
            public long BasePts = 900000;
            public int Seed = 1;
        }

        // Corpo di slice con byte casuali (anche zeri) protetti da emulation prevention; primo bit = first_slice,
        // ultimo byte non nullo come uno stop bit reale.
        static byte[] SliceBody(Rnd r, int n)
        {
            byte[] raw = new byte[] { (byte)(0x80 | r.Next(1, 128)) }.Concat(r.Any(n)).Concat(new byte[] { 0x80 }).ToArray();
            for (int i = 1; i + 3 < raw.Length; i += 97) { raw[i] = 0; raw[i + 1] = 0; }   // garantisce sequenze 00 00 xx
            return NalW.Escape(raw);
        }

        // Ordine di decodifica I P B B P B B ... ; PTS in ordine di presentazione, DTS crescenti.
        public static void Video(VideoOptions o, EsTrack bl, EsTrack el, VideoExpect ex)
        {
            Rnd r = new Rnd(o.Seed);
            const long step = 3750; // 24 fps
            byte[] vps = NalW.Hevc(32, r.NonZero(20)), sps = o.Hevc ? HevcSps(3840, 2160, o.Vui) : NalW.Avc(3, 7, new byte[] { 0x64, 0x00, 0x29 }.Concat(r.NonZero(12)).ToArray());
            byte[] pps = o.Hevc ? NalW.Hevc(34, r.NonZero(8)) : NalW.Avc(3, 8, r.NonZero(6));
            byte[] pps2 = o.Hevc ? NalW.Hevc(34, r.NonZero(9)) : NalW.Avc(3, 8, r.NonZero(7));   // secondo PPS (id diverso)
            // una SEI prefix con due messaggi (137 mastering + 144 CLL) e un solo rbsp_trailing_bits
            byte[] m137 = Sei(137, MasteringPayload());
            byte[] seiHdr = NalW.Hevc(39, m137.Take(m137.Length - 1).Concat(Sei(144, new byte[] { 0x03, 0xE8, 0x01, 0x90 })).ToArray());
            byte[] elVps = NalW.Hevc(32, r.NonZero(18)), elSps = NalW.Hevc(33, r.NonZero(30)), elPps = NalW.Hevc(34, r.NonZero(7));
            if (ex.Sps == null) { ex.Vps = vps; ex.Sps = sps; ex.Pps = pps; }   // il CodecPrivate usa i parametri della prima clip
            // ordine di decodifica -> indice di presentazione
            List<int> dec = new List<int> { 0 };
            int k = 1;
            while (k < o.Frames)
            {
                int p = k + 2;
                if (p < o.Frames) { dec.Add(p); dec.Add(k); dec.Add(k + 1); k += 3; }
                else { for (int i = k; i < o.Frames; i++) dec.Add(i); break; }
            }
            for (int di = 0; di < dec.Count; di++)
            {
                int disp = dec[di];
                bool key = disp % o.Gop == 0;
                long pts = o.BasePts + disp * step, dts = o.BasePts + (di - 1) * step;
                List<byte[]> nals = new List<byte[]>();
                if (o.Aud) nals.Add(o.Hevc ? new byte[] { 0x46, 0x01, 0x50 } : new byte[] { 0x09, 0xF0 });
                if (key) { if (o.Hevc) nals.Add(vps); nals.Add(sps); nals.Add(pps); nals.Add(pps2); if (o.Hevc && o.Hdr10) nals.Add(seiHdr); }
                if (o.Hevc && o.Hdr10Plus)
                {
                    byte[] t35 = new byte[] { 0xB5, 0x00, 0x3C, 0x00, 0x01, 0x04 }.Concat(r.NonZero(40)).ToArray();
                    nals.Add(NalW.Hevc(39, Sei(4, t35)));
                    ex.H10p.Add(t35);
                }
                byte[] slice;
                if (o.Hevc) slice = new byte[] { (byte)((key ? 19 : 1) << 1), 1 }.Concat(SliceBody(r, r.Next(300, 1500))).ToArray();
                else slice = new byte[] { (byte)(key ? 0x65 : 0x41) }.Concat(SliceBody(r, r.Next(300, 1500))).ToArray();
                nals.Add(slice);
                byte[] rpu = null;
                if (o.RpuInBl || o.El) rpu = new byte[] { 0x7C, 0x01 }.Concat(r.NonZero(r.Next(60, 200))).ToArray();
                if (o.RpuInBl) nals.Add(rpu);
                foreach (byte[] n in nals)
                {
                    int t = o.Hevc ? (n[0] >> 1) & 0x3F : n[0] & 0x1F;
                    if (o.Hevc ? (t == 35 || t == 38) : (t == 9 || t == 12)) continue;
                    if (o.Hevc && t == 62) ex.Rpu.Add(n); else ex.Bl.Add(n);
                }
                ex.Aus++; if (key) ex.Irap++;
                ex.PtsDecodeOrder.Add(pts);
                bl.Units.Add(new EsUnit { Data = AnnexB(nals), Pts = pts, Dts = dts, StreamId = 0xE0 });
                if (o.El && el != null)
                {
                    if (o.SkipLastEl && di == dec.Count - 1) continue;
                    List<byte[]> en = new List<byte[]>();
                    en.Add(new byte[] { 0x46, 0x01, 0x50 });
                    if (key) { en.Add(elVps); en.Add(elSps); en.Add(elPps); }
                    en.Add(new byte[] { (byte)((key ? 19 : 1) << 1), 1 }.Concat(SliceBody(r, r.Next(100, 400))).ToArray());
                    en.Add(rpu);
                    foreach (byte[] n in en)
                    {
                        int t = (n[0] >> 1) & 0x3F;
                        if (t == 35) continue;
                        if (t == 62) ex.Rpu.Add(n); else ex.El.Add(n);
                    }
                    el.Units.Add(new EsUnit { Data = AnnexB(en), Pts = pts, Dts = dts, StreamId = 0xE0 });
                }
            }
        }

        public static byte[] Ac3Frame(Rnd r)
        {
            byte[] f = r.Any(448);
            f[0] = 0x0B; f[1] = 0x77; f[4] = 14; f[5] = 0x40; f[6] = 0xE1;
            return f;
        }

        public static byte[] Eac3Frame(Rnd r, bool dependent)
        {
            int size = dependent ? 512 : 1024;
            byte[] f = r.Any(size);
            int words = size / 2 - 1;
            f[0] = 0x0B; f[1] = 0x77; f[2] = (byte)((dependent ? 0x40 : 0) | (words >> 8)); f[3] = (byte)words; f[4] = 0x3F; f[5] = 0x80;
            return f;
        }

        public static byte[] TrueHdAu(Rnd r, bool major)
        {
            int words = major ? 64 : 40;
            byte[] f = r.Any(words * 2);
            f[0] = (byte)(0xF0 | (words >> 8)); f[1] = (byte)words;
            if (major) { f[4] = 0xF8; f[5] = 0x72; f[6] = 0x6F; f[7] = 0xBA; f[8] = 0x00; f[9] = 0x00; f[10] = 0x00; f[11] = 0x4F; }
            return f;
        }

        public static byte[] DtsFrame(Rnd r, bool withExt)
        {
            int core = 1024;
            byte[] c = r.Any(core);
            c[0] = 0x7F; c[1] = 0xFE; c[2] = 0x80; c[3] = 0x01;
            BitW w = new BitW();
            w.U(1, 1); w.U(5, 31); w.U(1, 0); w.U(7, 15); w.U(14, core - 1); w.U(6, 9); w.U(4, 13); w.U(5, 15);
            w.U(1, 0); w.U(1, 0); w.U(1, 0); w.U(1, 0); w.U(1, 0); w.U(3, 0); w.U(1, 0); w.U(1, 1); w.U(2, 1);
            byte[] h = w.Rbsp();
            for (int i = 0; i < 7; i++) c[4 + i] = h[i];   // 56 bit di intestazione core
            if (!withExt) return c;
            int ext = 2000;
            byte[] e = r.Any(ext);
            e[0] = 0x64; e[1] = 0x58; e[2] = 0x20; e[3] = 0x25;
            BitW x = new BitW();
            x.U(8, 0); x.U(2, 0); x.U(1, 0); x.U(8, 15); x.U(16, ext - 1);
            byte[] xh = x.Rbsp();
            for (int i = 0; i < 5; i++) e[4 + i] = xh[i];
            return c.Concat(e).ToArray();
        }

        public static List<byte[]> PgsDisplaySet(bool forced, bool withObject, Rnd r)
        {
            List<byte[]> segs = new List<byte[]>();
            List<byte> pcs = new List<byte> { 0x07, 0x80, 0x04, 0x38, 0x10, 0x00, 0x01, 0x80, 0x00, 0x00, (byte)(withObject ? 1 : 0) };
            if (withObject) pcs.AddRange(new byte[] { 0x00, 0x00, 0x00, (byte)(forced ? 0x40 : 0x00), 0x01, 0x00, 0x03, 0x00 });
            segs.Add(Seg(0x16, pcs.ToArray()));
            segs.Add(Seg(0x17, new byte[] { 1, 0, 0x01, 0x00, 0x03, 0x00, 0x02, 0x00, 0x00, 0x80 }));
            if (withObject)
            {
                segs.Add(Seg(0x14, new byte[] { 0, 0, 1, 0x10, 0x80, 0x80, 0xFF }));
                segs.Add(Seg(0x15, new byte[] { 0, 0, 0, 0xC0, 0x00, 0x00, 0x20, 0x02, 0x00, 0x00, 0x10 }.Concat(r.Any(20)).ToArray()));
            }
            segs.Add(Seg(0x80, new byte[0]));
            return segs;
        }

        static byte[] Seg(int type, byte[] body) { return new byte[] { (byte)type, (byte)(body.Length >> 8), (byte)body.Length }.Concat(body).ToArray(); }
    }

    // ------------------------------------------------------------------ M2TS, MPLS, CLPI
    public static class DiscW
    {
        static byte[] PtsBytes(int prefix, long ts)
        {
            return new byte[] { (byte)((prefix << 4) | (int)(((ts >> 30) & 7) << 1) | 1), (byte)(ts >> 22), (byte)(((ts >> 15) & 0x7F) << 1 | 1), (byte)(ts >> 7), (byte)(((ts & 0x7F) << 1) | 1) };
        }

        public static byte[] Pes(EsUnit u, bool declared)
        {
            List<byte> h = new List<byte>();
            int flags = 0;
            List<byte> opt = new List<byte>();
            if (u.Pts >= 0 && u.Dts >= 0 && u.Dts != u.Pts) { flags |= 0xC0; opt.AddRange(PtsBytes(3, u.Pts & 0x1FFFFFFFFL)); opt.AddRange(PtsBytes(1, u.Dts & 0x1FFFFFFFFL)); }
            else if (u.Pts >= 0) { flags |= 0x80; opt.AddRange(PtsBytes(2, u.Pts & 0x1FFFFFFFFL)); }
            if (u.StreamIdExt >= 0) { flags |= 0x01; opt.Add(0x01); opt.Add(0x81); opt.Add((byte)(u.StreamIdExt & 0x7F)); }
            int sid = u.StreamIdExt >= 0 ? 0xFD : u.StreamId;
            int len = 3 + opt.Count + u.Data.Length;
            int declaredLen = declared ? len : 0;
            if (declaredLen > 65535) declaredLen = 0;
            h.AddRange(new byte[] { 0, 0, 1, (byte)sid, (byte)(declaredLen >> 8), (byte)declaredLen, 0x80, (byte)flags, (byte)opt.Count });
            h.AddRange(opt);
            h.AddRange(u.Data);
            return h.ToArray();
        }

        static uint Crc32(byte[] d, int off, int len)
        {
            uint crc = 0xFFFFFFFF;
            for (int i = off; i < off + len; i++)
            {
                crc ^= (uint)d[i] << 24;
                for (int k = 0; k < 8; k++) crc = (crc & 0x80000000) != 0 ? (crc << 1) ^ 0x04C11DB7 : crc << 1;
            }
            return crc;
        }

        static byte[] Section(byte tableId, int ext, byte[] body)
        {
            List<byte> s = new List<byte>();
            int secLen = 5 + body.Length + 4;
            s.Add(tableId); s.Add((byte)(0xB0 | (secLen >> 8))); s.Add((byte)secLen);
            s.Add((byte)(ext >> 8)); s.Add((byte)ext); s.Add(0xC1); s.Add(0); s.Add(0);
            s.AddRange(body);
            byte[] a = s.ToArray();
            uint crc = Crc32(a, 0, a.Length);
            return a.Concat(new byte[] { (byte)(crc >> 24), (byte)(crc >> 16), (byte)(crc >> 8), (byte)crc }).ToArray();
        }

        public static byte[] DoviDescriptor(int profile, int level, int rpu, int el, int bl, int compat, int depPid)
        {
            int v = (profile << 9) | (level << 3) | (rpu << 2) | (el << 1) | bl;
            List<byte> d = new List<byte> { 0xB0, 0, 1, 0, (byte)(v >> 8), (byte)v };
            if (bl == 0) { int x = depPid << 3 | 7; d.Add((byte)(x >> 8)); d.Add((byte)x); }
            d.Add((byte)(compat << 4));
            d[1] = (byte)(d.Count - 2);
            return d.ToArray();
        }

        class Writer
        {
            public FileStream Fs; public Dictionary<int, int> Cc = new Dictionary<int, int>(); public long Ats; public bool Encrypted;
            public int DropPid = -1, DropAfter, PidCount; public int DupPid = -1, DupAt; public bool DupIdentical;
            int _dupCount;
            public void Packet(int pid, bool pusi, byte[] payload, int off, int len)
            {
                if (pid == DropPid && !pusi) { PidCount++; if (PidCount == DropAfter) { int c0; Cc.TryGetValue(pid, out c0); Cc[pid] = (c0 + 1) & 15; return; } }
                byte[] p = new byte[192];
                Ats += 1000;
                uint tp = (uint)(Ats & 0x3FFFFFFF) | (Encrypted ? 0xC0000000u : 0);
                p[0] = (byte)(tp >> 24); p[1] = (byte)(tp >> 16); p[2] = (byte)(tp >> 8); p[3] = (byte)tp;
                int cc; if (!Cc.TryGetValue(pid, out cc)) cc = 0; else cc = (cc + 1) & 15; Cc[pid] = cc;
                p[4] = 0x47; p[5] = (byte)((pusi ? 0x40 : 0) | (pid >> 8)); p[6] = (byte)pid;
                int room = 184;
                if (len < room)
                {
                    int af = room - len; // byte di adaptation field complessivi
                    p[7] = (byte)(0x30 | cc);
                    p[8] = (byte)(af - 1);
                    if (af > 1) { p[9] = 0x00; for (int i = 10; i < 8 + af; i++) p[i] = 0xFF; }
                    Buffer.BlockCopy(payload, off, p, 8 + af, len);
                }
                else { p[7] = (byte)(0x10 | cc); Buffer.BlockCopy(payload, off, p, 8, 184); }
                Fs.Write(p, 0, 192);
                // duplicato con lo stesso CC: identico (ammesso) o con payload diverso (errore)
                if (pid == DupPid && !pusi && ++_dupCount == DupAt) { byte[] q = (byte[])p.Clone(); if (!DupIdentical) q[191] ^= 0x5A; Fs.Write(q, 0, 192); }
            }
            public void Payload(int pid, byte[] d)
            {
                int o = 0; bool first = true;
                while (o < d.Length) { int n = Math.Min(184, d.Length - o); Packet(pid, first, d, o, n); first = false; o += n; }
            }
        }

        public static void WriteM2ts(string path, ClipSpec c)
        {
            using (FileStream fs = new FileStream(path, FileMode.CreateNew))
            {
                Writer w = new Writer { Fs = fs, Encrypted = c.Encrypted, DropPid = c.DropPid, DropAfter = c.DropAfterPackets, DupPid = c.DupPid, DupAt = c.DupAt, DupIdentical = c.DupIdentical };
                byte[] pat = Section(0x00, 1, new byte[] { 0x00, 0x01, 0xE1, 0x00 });
                List<byte> pmtBody = new List<byte> { 0xF0, 0x01, 0xF0, 0x00 }; // PCR PID 0x1001, program info 0
                foreach (EsTrack t in c.Tracks)
                {
                    byte[] desc = t.Descriptors.SelectMany(x => x).ToArray();
                    pmtBody.Add((byte)t.StreamType); pmtBody.Add((byte)(0xE0 | (t.Pid >> 8))); pmtBody.Add((byte)t.Pid);
                    pmtBody.Add((byte)(0xF0 | (desc.Length >> 8))); pmtBody.Add((byte)desc.Length); pmtBody.AddRange(desc);
                }
                byte[] pmt = Section(0x02, 1, pmtBody.ToArray());
                Action psi = () => { w.Payload(0, new byte[] { 0 }.Concat(pat).ToArray()); w.Payload(0x100, new byte[] { 0 }.Concat(pmt).ToArray()); };
                psi();
                // interleaving per DTS (o PTS) crescente
                var all = new List<Tuple<long, int, EsTrack, EsUnit>>();
                int seq = 0;
                foreach (EsTrack t in c.Tracks) foreach (EsUnit u in t.Units) all.Add(Tuple.Create(u.Dts >= 0 ? u.Dts : u.Pts, seq++, t, u));
                all.Sort((a, b) => a.Item1 != b.Item1 ? a.Item1.CompareTo(b.Item1) : a.Item2.CompareTo(b.Item2));
                int count = 0;
                foreach (var x in all)
                {
                    if (++count % 64 == 0) psi();
                    w.Payload(x.Item3.Pid, Pes(x.Item4, x.Item3.DeclaredLength));
                }
                // allineamento a 32 pacchetti (unita' da 6144 byte)
                while (fs.Length % 6144 != 0) w.Packet(0x1FFF, false, new byte[184], 0, 184);
            }
        }

        static void U16(List<byte> b, int v) { b.Add((byte)(v >> 8)); b.Add((byte)v); }
        static void U32(List<byte> b, long v) { b.Add((byte)(v >> 24)); b.Add((byte)(v >> 16)); b.Add((byte)(v >> 8)); b.Add((byte)v); }

        static byte[] Entry(int pid) { List<byte> e = new List<byte> { 9, 1 }; U16(e, pid); e.AddRange(new byte[6]); return e.ToArray(); }
        // voce DV degli UHD (tipo 4): subpath_id(8) + PID(16), come nei byte di un MPLS reale (09 04 00 10 15 ...)
        static byte[] EntryDv(int pid) { List<byte> e = new List<byte> { 9, 4, 0 }; U16(e, pid); e.AddRange(new byte[5]); return e.ToArray(); }

        static byte[] Stn(StnSpec s)
        {
            List<byte> b = new List<byte>();
            foreach (int[] v in s.Video) { b.AddRange(Entry(v[0])); b.AddRange(new byte[] { 5, (byte)v[1], (byte)((v[2] << 4) | v[3]), (byte)(v[4] << 4), 0, 0 }); }
            foreach (object[] a in s.Audio) { b.AddRange(Entry((int)a[0])); b.AddRange(new byte[] { 5, (byte)(int)a[1], 0x31 }); b.AddRange(Encoding.ASCII.GetBytes((string)a[2])); }
            foreach (object[] p in s.Pg) { b.AddRange(Entry((int)p[0])); b.AddRange(new byte[] { 5, (byte)(int)p[1] }); b.AddRange(Encoding.ASCII.GetBytes((string)p[2])); b.Add(0); }
            foreach (int[] d in s.Dv) { b.AddRange(EntryDv(d[0])); b.AddRange(new byte[] { 5, (byte)d[1], 0x81, 0x20, 0, 0 }); }
            List<byte> o = new List<byte>();
            U16(o, b.Count + 14);
            o.AddRange(new byte[] { 0, 0, (byte)s.Video.Count, (byte)s.Audio.Count, (byte)s.Pg.Count, 0, 0, 0, 0, (byte)s.Dv.Count, 0, 0, 0, 0 });
            o.AddRange(b);
            return o.ToArray();
        }

        public static void WriteMpls(string path, PlaylistSpec p)
        {
            List<byte> items = new List<byte>();
            byte[] stn = Stn(p.Stn);
            foreach (ClipSpec c in p.Clips)
            {
                List<byte> it = new List<byte>();
                it.AddRange(Encoding.ASCII.GetBytes(c.Name)); it.AddRange(Encoding.ASCII.GetBytes("M2TS"));
                U16(it, (p.MultiAngle ? 0x10 : 0) | 1); it.Add(0);
                U32(it, c.In45); U32(it, c.Out45);
                it.AddRange(new byte[8]); it.Add(0); it.Add(0); U16(it, 0);
                if (p.MultiAngle) { it.Add(2); it.Add(0); it.AddRange(Encoding.ASCII.GetBytes(c.Name)); it.AddRange(Encoding.ASCII.GetBytes("M2TS")); it.Add(0); }
                it.AddRange(stn);
                U16(items, it.Count); items.AddRange(it);
            }
            List<byte> pl = new List<byte>();
            U32(pl, 6 + items.Count); U16(pl, 0); U16(pl, p.Clips.Count); U16(pl, 0); pl.AddRange(items);
            List<byte> mk = new List<byte>();
            U32(mk, 2 + 14 * p.Marks.Count); U16(mk, p.Marks.Count);
            foreach (long[] m in p.Marks) { mk.Add(0); mk.Add(1); U16(mk, (int)m[0]); U32(mk, m[1]); U16(mk, 0xFFFF); U32(mk, 0); }
            List<byte> f = new List<byte>();
            f.AddRange(Encoding.ASCII.GetBytes("MPLS0300"));
            int plStart = 40 + 14, mkStart = plStart + pl.Count;
            U32(f, plStart); U32(f, mkStart); U32(f, 0);
            while (f.Count < 40) f.Add(0);
            f.AddRange(new byte[14]); // AppInfoPlayList (non letta)
            f.AddRange(pl); f.AddRange(mk);
            File.WriteAllBytes(path, f.ToArray());
        }

        public static void WriteClpi(string path, ClipSpec c)
        {
            List<byte> f = new List<byte>();
            f.AddRange(Encoding.ASCII.GetBytes("HDMV0300"));
            int seq = 40;
            U32(f, seq); while (f.Count < 40) f.Add(0);
            long start = c.ClpiWider ? c.In45 - 45000 : c.In45, end = c.ClpiWider ? c.Out45 + 45000 : c.Out45;
            List<byte> s = new List<byte>();
            U32(s, 0); s.Add(0); s.Add(1);
            U32(s, 0); s.Add(1); s.Add(0);
            U16(s, 0x1001); U32(s, 0); U32(s, start); U32(s, end);
            f.AddRange(s);
            File.WriteAllBytes(path, f.ToArray());
        }

        // Scrive un disco completo in root (BDMV\PLAYLIST, STREAM, CLIPINF). Clip condivise scritte una volta.
        public static void WriteDisc(string root, List<PlaylistSpec> playlists)
        {
            string bdmv = Path.Combine(root, "BDMV");
            foreach (string d in new[] { "PLAYLIST", "STREAM", "CLIPINF" }) Directory.CreateDirectory(Path.Combine(bdmv, d));
            File.WriteAllBytes(Path.Combine(bdmv, "index.bdmv"), Encoding.ASCII.GetBytes("INDX0300").Concat(new byte[32]).ToArray());
            HashSet<string> written = new HashSet<string>();
            foreach (PlaylistSpec p in playlists)
            {
                WriteMpls(Path.Combine(bdmv, "PLAYLIST", p.Name + ".mpls"), p);
                foreach (ClipSpec c in p.Clips)
                {
                    if (!written.Add(c.Name)) continue;
                    WriteM2ts(Path.Combine(bdmv, "STREAM", c.Name + ".m2ts"), c);
                    WriteClpi(Path.Combine(bdmv, "CLIPINF", c.Name + ".clpi"), c);
                }
            }
        }
    }
}

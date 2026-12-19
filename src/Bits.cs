// Lettura bit-a-bit di RBSP e parsing dei parametri video necessari al contenitore
// (HEVC: VPS/SPS per hvcC, VUI colore; SEI HDR10/HDR10+; AVC: SPS per avcC).
using System;
using System.Collections.Generic;
using System.IO;

namespace Brs
{
    public class BitReader
    {
        readonly byte[] _b;
        int _pos; // in bit
        readonly int _len;
        public BitReader(byte[] b, int offset = 0) { _b = b; _pos = offset * 8; _len = b.Length * 8; }
        public int BitsLeft { get { return _len - _pos; } }
        public int U1() { return (int)U(1); }
        public long U(int n)
        {
            if (n == 0) return 0;
            if (_pos + n > _len) throw new InvalidDataException("bitstream troncato");
            long v = 0;
            for (int i = 0; i < n; i++) { v = (v << 1) | (uint)((_b[_pos >> 3] >> (7 - (_pos & 7))) & 1); _pos++; }
            return v;
        }
        public void Skip(int n) { if (_pos + n > _len) throw new InvalidDataException("bitstream troncato"); _pos += n; }
        public long Ue()
        {
            int z = 0;
            while (U1() == 0) { z++; if (z > 31) throw new InvalidDataException("Exp-Golomb non valido"); }
            return ((1L << z) - 1) + U(z);
        }
        public long Se() { long k = Ue(); return (k & 1) == 1 ? (k + 1) / 2 : -(k / 2); }
    }

    public static class Rbsp
    {
        // Rimuove gli emulation_prevention_three_byte (00 00 03 -> 00 00).
        public static byte[] Unescape(byte[] d, int off, int len)
        {
            MemoryStream ms = new MemoryStream(len);
            int z = 0;
            for (int i = off; i < off + len; i++)
            {
                byte b = d[i];
                if (z >= 2 && b == 3) { z = 0; continue; }
                ms.WriteByte(b);
                z = b == 0 ? z + 1 : 0;
            }
            return ms.ToArray();
        }
    }

    public class HevcSps
    {
        public int ProfileSpace, Tier, ProfileIdc, LevelIdc, ChromaFormat = 1, BitDepthLuma = 8, BitDepthChroma = 8, Width, Height;
        public uint CompatFlags;
        public byte[] Constraint = new byte[6];
        public bool VuiParsed, ColourDescription, FullRange;
        public int Primaries = -1, Transfer = -1, Matrix = -1;
        public string VuiError = "";
        public int MaxSubLayersMinus1;
        public bool TemporalIdNested;
    }

    public class Mastering
    {
        // Valori grezzi della SEI 137 (unita' 0.00002 per le coordinate, 0.0001 cd/m2 per la luminanza).
        public int[] Gx = new int[3], Gy = new int[3];
        public int Wx, Wy;
        public long MaxLum, MinLum;
        public string Describe()
        {
            return string.Format("G({0},{1}) B({2},{3}) R({4},{5}) WP({6},{7}) L({8},{9})", Gx[0], Gy[0], Gx[1], Gy[1], Gx[2], Gy[2], Wx, Wy, MaxLum, MinLum);
        }
    }

    public static class Hevc
    {
        public static int NalType(byte[] nal, int off) { return (nal[off] >> 1) & 0x3F; }

        public static HevcSps ParseSps(byte[] nal)
        {
            byte[] r = Rbsp.Unescape(nal, 2, nal.Length - 2);
            BitReader b = new BitReader(r);
            HevcSps s = new HevcSps();
            b.Skip(4); // sps_video_parameter_set_id
            s.MaxSubLayersMinus1 = (int)b.U(3);
            s.TemporalIdNested = b.U1() == 1;
            ProfileTierLevel(b, s, s.MaxSubLayersMinus1);
            b.Ue(); // sps_seq_parameter_set_id
            s.ChromaFormat = (int)b.Ue();
            if (s.ChromaFormat == 3) b.U1();
            int w = (int)b.Ue(), h = (int)b.Ue();
            int cl = 0, cr = 0, ct = 0, cb = 0;
            if (b.U1() == 1) { cl = (int)b.Ue(); cr = (int)b.Ue(); ct = (int)b.Ue(); cb = (int)b.Ue(); }
            int subW = (s.ChromaFormat == 1 || s.ChromaFormat == 2) ? 2 : 1, subH = s.ChromaFormat == 1 ? 2 : 1;
            s.Width = w - subW * (cl + cr); s.Height = h - subH * (ct + cb);
            s.BitDepthLuma = (int)b.Ue() + 8; s.BitDepthChroma = (int)b.Ue() + 8;
            try { ParseRestAndVui(b, s); s.VuiParsed = true; }
            catch (Exception ex) { s.VuiError = ex.Message; }
            return s;
        }

        static void ProfileTierLevel(BitReader b, HevcSps s, int maxSub)
        {
            s.ProfileSpace = (int)b.U(2); s.Tier = b.U1(); s.ProfileIdc = (int)b.U(5);
            s.CompatFlags = (uint)b.U(32);
            for (int i = 0; i < 6; i++) s.Constraint[i] = (byte)b.U(8);
            s.LevelIdc = (int)b.U(8);
            bool[] pp = new bool[8], lp = new bool[8];
            for (int i = 0; i < maxSub; i++) { pp[i] = b.U1() == 1; lp[i] = b.U1() == 1; }
            if (maxSub > 0) for (int i = maxSub; i < 8; i++) b.Skip(2);
            for (int i = 0; i < maxSub; i++) { if (pp[i]) b.Skip(88); if (lp[i]) b.Skip(8); }
        }

        static void ParseRestAndVui(BitReader b, HevcSps s)
        {
            int log2MaxPoc = (int)b.Ue() + 4;
            bool subOrder = b.U1() == 1;
            for (int i = subOrder ? 0 : s.MaxSubLayersMinus1; i <= s.MaxSubLayersMinus1; i++) { b.Ue(); b.Ue(); b.Ue(); }
            b.Ue(); b.Ue(); b.Ue(); b.Ue(); b.Ue(); b.Ue();
            if (b.U1() == 1) { if (b.U1() == 1) ScalingList(b); }
            b.U1(); b.U1(); // amp, sao
            if (b.U1() == 1) { b.Skip(8); b.Ue(); b.Ue(); b.U1(); } // pcm
            int nSets = (int)b.Ue();
            if (nSets > 64) throw new InvalidDataException("num_short_term_ref_pic_sets non valido");
            int[] numDelta = new int[nSets + 1];
            for (int i = 0; i < nSets; i++) numDelta[i] = StRefPicSet(b, i, numDelta);
            if (b.U1() == 1)
            {
                int n = (int)b.Ue();
                for (int i = 0; i < n; i++) { b.Skip(log2MaxPoc); b.U1(); }
            }
            b.U1(); b.U1(); // temporal mvp, strong intra smoothing
            if (b.U1() == 0) return; // nessuna VUI
            if (b.U1() == 1) { int idc = (int)b.U(8); if (idc == 255) b.Skip(32); }
            if (b.U1() == 1) b.U1();
            if (b.U1() == 1)
            {
                b.Skip(3); s.FullRange = b.U1() == 1;
                if (b.U1() == 1) { s.ColourDescription = true; s.Primaries = (int)b.U(8); s.Transfer = (int)b.U(8); s.Matrix = (int)b.U(8); }
            }
        }

        static void ScalingList(BitReader b)
        {
            for (int sizeId = 0; sizeId < 4; sizeId++)
                for (int m = 0; m < 6; m += (sizeId == 3) ? 3 : 1)
                {
                    if (b.U1() == 0) b.Ue();
                    else
                    {
                        int coef = Math.Min(64, 1 << (4 + (sizeId << 1)));
                        if (sizeId > 1) b.Se();
                        for (int i = 0; i < coef; i++) b.Se();
                    }
                }
        }

        static int StRefPicSet(BitReader b, int idx, int[] numDelta)
        {
            bool inter = idx != 0 && b.U1() == 1;
            if (inter)
            {
                int refIdx = idx - 1;
                b.U1(); b.Ue();
                int n = 0;
                for (int j = 0; j <= numDelta[refIdx]; j++)
                {
                    bool used = b.U1() == 1;
                    bool useDelta = true;
                    if (!used) useDelta = b.U1() == 1;
                    if (used || useDelta) n++;
                }
                return n;
            }
            int neg = (int)b.Ue(), pos = (int)b.Ue();
            if (neg > 16 || pos > 16) throw new InvalidDataException("st_ref_pic_set non valido");
            for (int i = 0; i < neg + pos; i++) { b.Ue(); b.U1(); }
            return neg + pos;
        }

        // SEI prefix: mastering display (137), content light level (144), HDR10+ (T.35, 4).
        public class SeiInfo { public Mastering Mastering; public int MaxCll = -1, MaxFall = -1; public int Hdr10Plus; }

        public static void ParseSei(byte[] nal, int off, int len, SeiInfo info)
        {
            byte[] s = Rbsp.Unescape(nal, off + 2, len - 2);
            int p = 0;
            while (p < s.Length)
            {
                if (s.Length - p <= 1) break;
                int type = 0; while (p < s.Length && s[p] == 0xFF) { type += 255; p++; }
                if (p >= s.Length) break; type += s[p++];
                int size = 0; while (p < s.Length && s[p] == 0xFF) { size += 255; p++; }
                if (p >= s.Length) break; size += s[p++];
                if (p + size > s.Length) break;
                if (type == 137 && size >= 24)
                {
                    Mastering m = new Mastering();
                    for (int c = 0; c < 3; c++) { m.Gx[c] = (s[p + c * 4] << 8) | s[p + c * 4 + 1]; m.Gy[c] = (s[p + c * 4 + 2] << 8) | s[p + c * 4 + 3]; }
                    m.Wx = (s[p + 12] << 8) | s[p + 13]; m.Wy = (s[p + 14] << 8) | s[p + 15];
                    m.MaxLum = ((long)s[p + 16] << 24) | ((long)s[p + 17] << 16) | ((long)s[p + 18] << 8) | s[p + 19];
                    m.MinLum = ((long)s[p + 20] << 24) | ((long)s[p + 21] << 16) | ((long)s[p + 22] << 8) | s[p + 23];
                    info.Mastering = m;
                }
                else if (type == 144 && size >= 4) { info.MaxCll = (s[p] << 8) | s[p + 1]; info.MaxFall = (s[p + 2] << 8) | s[p + 3]; }
                else if (type == 4 && IsHdr10Plus(s, p, size)) info.Hdr10Plus++;
                p += size;
            }
        }

        // ITU-T T.35: paese 0xB5 (USA), provider 0x003C (Samsung), oriented code 0x0001, application id 4 (ST 2094-40).
        public static bool IsHdr10Plus(byte[] s, int p, int size)
        {
            return size >= 6 && s[p] == 0xB5 && s[p + 1] == 0x00 && s[p + 2] == 0x3C && s[p + 3] == 0x00 && s[p + 4] == 0x01 && s[p + 5] == 0x04;
        }

        // HEVCDecoderConfigurationRecord (ISO/IEC 14496-15) con VPS/SPS/PPS, lunghezza NAL 4 byte.
        public static byte[] BuildHvcc(HevcSps s, List<byte[]> vps, List<byte[]> sps, List<byte[]> pps)
        {
            MemoryStream m = new MemoryStream();
            m.WriteByte(1);
            m.WriteByte((byte)((s.ProfileSpace << 6) | (s.Tier << 5) | s.ProfileIdc));
            m.WriteByte((byte)(s.CompatFlags >> 24)); m.WriteByte((byte)(s.CompatFlags >> 16)); m.WriteByte((byte)(s.CompatFlags >> 8)); m.WriteByte((byte)s.CompatFlags);
            m.Write(s.Constraint, 0, 6);
            m.WriteByte((byte)s.LevelIdc);
            m.WriteByte(0xF0); m.WriteByte(0x00);          // min_spatial_segmentation_idc = 0
            m.WriteByte(0xFC);                              // parallelismType = 0
            m.WriteByte((byte)(0xFC | s.ChromaFormat));
            m.WriteByte((byte)(0xF8 | (s.BitDepthLuma - 8)));
            m.WriteByte((byte)(0xF8 | (s.BitDepthChroma - 8)));
            m.WriteByte(0); m.WriteByte(0);                 // avgFrameRate = 0
            m.WriteByte((byte)(((s.MaxSubLayersMinus1 + 1) << 3) | ((s.TemporalIdNested ? 1 : 0) << 2) | 3));
            List<KeyValuePair<int, List<byte[]>>> arrays = new List<KeyValuePair<int, List<byte[]>>>();
            if (vps.Count > 0) arrays.Add(new KeyValuePair<int, List<byte[]>>(32, vps));
            if (sps.Count > 0) arrays.Add(new KeyValuePair<int, List<byte[]>>(33, sps));
            if (pps.Count > 0) arrays.Add(new KeyValuePair<int, List<byte[]>>(34, pps));
            m.WriteByte((byte)arrays.Count);
            foreach (KeyValuePair<int, List<byte[]>> a in arrays)
            {
                m.WriteByte((byte)(0x80 | a.Key));
                m.WriteByte((byte)(a.Value.Count >> 8)); m.WriteByte((byte)a.Value.Count);
                foreach (byte[] n in a.Value) { m.WriteByte((byte)(n.Length >> 8)); m.WriteByte((byte)n.Length); m.Write(n, 0, n.Length); }
            }
            return m.ToArray();
        }
    }

    public static class Avc
    {
        // AVCDecoderConfigurationRecord minimo (SPS/PPS, lunghezza NAL 4 byte).
        public static byte[] BuildAvcc(List<byte[]> sps, List<byte[]> pps)
        {
            if (sps.Count == 0 || sps[0].Length < 4) throw new InvalidDataException("SPS AVC mancante");
            MemoryStream m = new MemoryStream();
            m.WriteByte(1); m.WriteByte(sps[0][1]); m.WriteByte(sps[0][2]); m.WriteByte(sps[0][3]);
            m.WriteByte(0xFF);
            m.WriteByte((byte)(0xE0 | sps.Count));
            foreach (byte[] n in sps) { m.WriteByte((byte)(n.Length >> 8)); m.WriteByte((byte)n.Length); m.Write(n, 0, n.Length); }
            m.WriteByte((byte)pps.Count);
            foreach (byte[] n in pps) { m.WriteByte((byte)(n.Length >> 8)); m.WriteByte((byte)n.Length); m.Write(n, 0, n.Length); }
            return m.ToArray();
        }
    }

    // Annex B -> elenco di NAL (senza start code e senza zeri di coda).
    public static class AnnexB
    {
        public static List<byte[]> Split(byte[] d, int off, int len)
        {
            List<byte[]> r = new List<byte[]>();
            int end = off + len;
            int i = off, start = -1;
            while (i + 2 < end)
            {
                if (d[i] == 0 && d[i + 1] == 0 && d[i + 2] == 1)
                {
                    if (start >= 0) Add(r, d, start, i);
                    i += 3; start = i; continue;
                }
                i++;
            }
            if (start >= 0) Add(r, d, start, end);
            return r;
        }

        static void Add(List<byte[]> r, byte[] d, int s, int e)
        {
            while (e > s && d[e - 1] == 0) e--;
            if (e <= s) return;
            byte[] n = new byte[e - s];
            Buffer.BlockCopy(d, s, n, 0, n.Length);
            r.Add(n);
        }

        // Byte prima del primo start code (devono essere solo zeri).
        public static bool LeadingGarbage(byte[] d, int off, int len)
        {
            for (int i = off; i + 2 < off + len; i++)
            {
                if (d[i] == 0 && d[i + 1] == 0 && d[i + 2] == 1) return false;
                if (d[i] != 0) return true;
            }
            for (int i = off; i < off + len; i++) if (d[i] != 0) return true;
            return false;
        }
    }
}

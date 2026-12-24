// Impronte normalizzate dei payload, calcolate in modo indipendente sui due lati:
//  - sorgente: byte ES grezzi di ogni PID (scansione Annex-B in streaming, attraverso i confini dei PES);
//  - risultato: blocchi letti dal file MKV con il lettore separato (NAL con lunghezza a 4 byte).
// Video: sequenza completa dei NAL per strato (BL, EL, RPU), inclusi parametri e SEI; esclusi solo
// AUD e filler. HDR10 e HDR10+ sono quindi coperti byte per byte; in piu' si contano le SEI HDR.
using System;
using System.Collections.Generic;
using System.IO;

namespace Brs
{
    public class VideoDigest
    {
        public UnitHash Bl = new UnitHash(), El = new UnitHash(), Rpu = new UnitHash(), Hdr10Plus = new UnitHash(), Times = new UnitHash();
        public long Aus, Irap, MasteringSei, CllSei;
        public byte[] FirstSps, FirstVps, FirstPps;
        public void Finish() { Bl.Finish(); El.Finish(); Rpu.Finish(); Hdr10Plus.Finish(); Times.Finish(); }
    }

    public class RawDigest
    {
        public UnitHash Data = new UnitHash(false), Times = new UnitHash();
        public long Units, FirstMs = long.MinValue, LastMs = long.MinValue;
        public bool Monotonic = true;
        public List<long[]> Decreases = new List<long[]>();   // {precedente, attuale} quando il tempo torna indietro
        public void Finish() { Data.Finish(); Times.Finish(); }
    }

    // Classificazione comune dei NAL (stessa regola sui due lati, codice di estrazione diverso).
    public static class NalClass
    {
        public static bool Skip(bool hevc, int t) { return hevc ? (t == 35 || t == 38) : (t == 9 || t == 12); }
        public static bool Aud(bool hevc, int t) { return hevc ? t == 35 : t == 9; }
        public static int Type(bool hevc, byte[] d, int off) { return hevc ? (d[off] >> 1) & 0x3F : d[off] & 0x1F; }

        public static void Sei(byte[] d, int off, int len, VideoDigest g)
        {
            byte[] s = Rbsp.Unescape(d, off + 2, len - 2);
            int p = 0;
            while (p < s.Length)
            {
                if (s.Length - p <= 1) break;
                int type = 0; while (p < s.Length && s[p] == 0xFF) { type += 255; p++; }
                if (p >= s.Length) break; type += s[p++];
                int size = 0; while (p < s.Length && s[p] == 0xFF) { size += 255; p++; }
                if (p >= s.Length) break; size += s[p++];
                if (p + size > s.Length) break;
                if (type == 137) g.MasteringSei++;
                else if (type == 144) g.CllSei++;
                else if (type == 4 && Hevc.IsHdr10Plus(s, p, size)) g.Hdr10Plus.Add(s, p, size);
                p += size;
            }
        }
    }

    // Lato sorgente: scansione Annex-B in streaming di un PID video.
    public class SourceVideoScanner
    {
        readonly bool _hevc, _el;
        readonly VideoDigest _g;
        MemoryStream _cur = new MemoryStream(1 << 20);
        bool _in;
        int _zeros;

        public SourceVideoScanner(VideoDigest g, bool hevc, bool el) { _g = g; _hevc = hevc; _el = el; }

        public void Write(byte[] buf, int off, int count)
        {
            int end = off + count, seg = off;
            for (int i = off; i < end; i++)
            {
                byte b = buf[i];
                if (b == 0) { _zeros++; continue; }
                if (b == 1 && _zeros >= 2)
                {
                    if (_in) { _cur.Write(buf, seg, i - seg); Emit(); }
                    _cur.SetLength(0); _in = true; seg = i + 1; _zeros = 0; continue;
                }
                _zeros = 0;
            }
            if (_in && end > seg) _cur.Write(buf, seg, end - seg);
        }

        void Emit(bool omitTrailingEos = false)
        {
            byte[] d = _cur.GetBuffer();
            int len = (int)_cur.Length; if (omitTrailingEos && _hevc && !_el && len == 1 && d[0] == 0x48) { _cur.SetLength(0); return; }
            while (len > 0 && d[len - 1] == 0) len--;
            _cur.SetLength(0);
            if (len < 1) return;
            int t = NalClass.Type(_hevc, d, 0);
            if (NalClass.Aud(_hevc, t)) { if (!_el) _g.Aus++; return; }
            if (NalClass.Skip(_hevc, t)) return;
            if (_hevc && t == 62) { _g.Rpu.Add(d, 0, len); return; }
            if (_el) { _g.El.Add(d, 0, len); return; }
            _g.Bl.Add(d, 0, len);
            if (_hevc)
            {
                if (t >= 16 && t <= 21 && len > 2 && (d[2] & 0x80) != 0) _g.Irap++;
                if (t == 39) NalClass.Sei(d, 0, len, _g);
                if (t == 32 && _g.FirstVps == null) _g.FirstVps = Copy(d, len);
                if (t == 33 && _g.FirstSps == null) _g.FirstSps = Copy(d, len);
                if (t == 34 && _g.FirstPps == null) _g.FirstPps = Copy(d, len);
            }
            else
            {
                if (t == 5 && len > 1 && (d[1] & 0x80) != 0) _g.Irap++;
                if (t == 7 && _g.FirstSps == null) _g.FirstSps = Copy(d, len);
                if (t == 8 && _g.FirstPps == null) _g.FirstPps = Copy(d, len);
            }
        }

        static byte[] Copy(byte[] d, int len) { byte[] r = new byte[len]; Buffer.BlockCopy(d, 0, r, 0, len); return r; }

        public void Finish(bool omitTrailingEos = false) { if (_in) Emit(omitTrailingEos); _in = false; }
    }

    // Lato risultato: blocchi MKV con NAL a lunghezza 4 byte.
    public class OutputVideoScanner
    {
        readonly bool _hevc;
        readonly VideoDigest _g;
        public long KeyFlags, BadBlocks;
        public OutputVideoScanner(VideoDigest g, bool hevc) { _g = g; _hevc = hevc; }

        public void Block(long ms, bool key, byte[] d, int off, int len)
        {
            _g.Aus++;
            _g.Times.AddLong(ms);
            if (key) KeyFlags++;
            int p = off, end = off + len;
            while (p < end)
            {
                if (p + 4 > end) { BadBlocks++; return; }
                int n = (d[p] << 24) | (d[p + 1] << 16) | (d[p + 2] << 8) | d[p + 3];
                p += 4;
                if (n <= 0 || p + n > end) { BadBlocks++; return; }
                int t = NalClass.Type(_hevc, d, p);
                if (_hevc && t == 63)
                {
                    if (n < 3 || d[p + 1] != 0x01) { BadBlocks++; return; }
                    int it = NalClass.Type(true, d, p + 2);
                    if (!NalClass.Skip(true, it)) _g.El.Add(d, p + 2, n - 2);
                }
                else if (_hevc && t == 62) _g.Rpu.Add(d, p, n);
                else if (!NalClass.Skip(_hevc, t))
                {
                    _g.Bl.Add(d, p, n);
                    if (_hevc)
                    {
                        if (t >= 16 && t <= 21 && n > 2 && (d[p + 2] & 0x80) != 0) _g.Irap++;
                        if (t == 39) NalClass.Sei(d, p, n, _g);
                    }
                    else if (t == 5 && n > 1 && (d[p + 1] & 0x80) != 0) _g.Irap++;
                }
                p += n;
            }
        }
    }
}

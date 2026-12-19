// Lettore Matroska indipendente dal writer (codice separato), usato solo per la verifica del risultato.
// Controlla la struttura EBML (dimensioni coerenti con il contenitore padre, Segment fino a fine file)
// e restituisce tracce, capitoli, cue e ogni blocco con il suo timestamp assoluto.
using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace Brs
{
    public class MkvTrackInfo
    {
        public int Number, Type;
        public ulong Uid;
        public string CodecId = "", Lang = "eng", Name = "";   // "eng" e' il default Matroska se Language manca
        public byte[] CodecPrivate;
        public bool Default = true, Forced, LangPresent;
        public int Width, Height, Channels, BitDepth;
        public double SampleRate;
        public int Matrix = -1, Transfer = -1, Primaries = -1, Range = -1, MaxCll = -1, MaxFall = -1;
        public double[] Mastering;   // Rx Ry Gx Gy Bx By Wx Wy Lmax Lmin
        public uint DoviType;
        public byte[] DoviRecord;
        public string DoviName = "";
    }

    public class MkvFile
    {
        public string DocType = "";
        public double TimestampScale = 1000000, DurationMs = -1;
        public List<MkvTrackInfo> Tracks = new List<MkvTrackInfo>();
        public List<long> ChaptersMs = new List<long>();
        public long CuePoints, Clusters, Blocks, MaxCuePosition = -1;
        public HashSet<long> ClusterPositions = new HashSet<long>();   // posizioni relative ai dati del Segment
        public List<byte[]> RawTrackEntries = new List<byte[]>();   // corpo grezzo di ogni TrackEntry, nell'ordine del file
        public List<string> Problems = new List<string>();
        public string Sha256 = "";
        public long FileBytes;
        public MkvTrackInfo Track(int n) { foreach (MkvTrackInfo t in Tracks) if (t.Number == n) return t; return null; }
    }

    public class MkvReader
    {
        readonly string _path;
        Stream _s;
        SHA256 _sha;
        long _pos;
        readonly CancelFlag _cancel;
        public Action<int, long, bool, byte[], int, int> OnBlock;   // traccia, ms, keyframe, dati, offset, lunghezza
        public Action<long, long> OnProgress;

        public MkvReader(string path, CancelFlag cancel) { _path = path; _cancel = cancel; }

        int Byte()
        {
            int b = _s.ReadByte();
            if (b < 0) throw new InvalidDataException("fine file inattesa a offset " + _pos);
            _sha.TransformBlock(new byte[] { (byte)b }, 0, 1, null, 0);
            _pos++;
            return b;
        }

        void Read(byte[] buf, int off, int n)
        {
            int got = 0;
            while (got < n) { int k = _s.Read(buf, off + got, n - got); if (k <= 0) throw new InvalidDataException("fine file inattesa a offset " + _pos); got += k; }
            _sha.TransformBlock(buf, off, n, null, 0);
            _pos += n;
        }

        uint ReadId()
        {
            int b = Byte();
            int len = b >= 0x80 ? 1 : b >= 0x40 ? 2 : b >= 0x20 ? 3 : b >= 0x10 ? 4 : 0;
            if (len == 0) throw new InvalidDataException("ID EBML non valido a offset " + (_pos - 1));
            uint v = (uint)b;
            for (int i = 1; i < len; i++) v = (v << 8) | (uint)Byte();
            return v;
        }

        long ReadSize()
        {
            int b = Byte();
            int len = 1; int mask = 0x80;
            while (len <= 8 && (b & mask) == 0) { len++; mask >>= 1; }
            if (len > 8) throw new InvalidDataException("dimensione EBML non valida a offset " + (_pos - 1));
            long v = b & (mask - 1);
            bool allOnes = v == mask - 1;
            for (int i = 1; i < len; i++) { int x = Byte(); v = (v << 8) | (uint)x; if (x != 0xFF) allOnes = false; }
            if (allOnes) throw new InvalidDataException("elemento a dimensione sconosciuta: non ammesso dal motore integrato");
            return v;
        }

        static ulong U(byte[] d) { ulong v = 0; foreach (byte b in d) v = (v << 8) | b; return v; }
        static double F(byte[] d)
        {
            byte[] r = (byte[])d.Clone(); Array.Reverse(r);
            if (d.Length == 4) return BitConverter.ToSingle(r, 0);
            if (d.Length == 8) return BitConverter.ToDouble(r, 0);
            throw new InvalidDataException("float EBML di lunghezza " + d.Length);
        }

        byte[] Body(long size, long max = 256L << 20)
        {
            if (size > max) throw new InvalidDataException("elemento troppo grande (" + size + " byte) a offset " + _pos);
            byte[] b = new byte[size];
            Read(b, 0, (int)size);
            return b;
        }

        // Elenco dei figli di un master gia' in memoria.
        static List<KeyValuePair<uint, byte[]>> Children(byte[] d, int off, int len)
        {
            List<KeyValuePair<uint, byte[]>> r = new List<KeyValuePair<uint, byte[]>>();
            int p = off, end = off + len;
            while (p < end)
            {
                int b = d[p];
                int il = b >= 0x80 ? 1 : b >= 0x40 ? 2 : b >= 0x20 ? 3 : b >= 0x10 ? 4 : 0;
                if (il == 0 || p + il > end) throw new InvalidDataException("ID EBML non valido nel master");
                uint id = 0; for (int i = 0; i < il; i++) id = (id << 8) | d[p + i];
                p += il;
                if (p >= end) throw new InvalidDataException("dimensione EBML mancante");
                int s0 = d[p]; int sl = 1, mask = 0x80;
                while (sl <= 8 && (s0 & mask) == 0) { sl++; mask >>= 1; }
                if (sl > 8 || p + sl > end) throw new InvalidDataException("dimensione EBML non valida nel master");
                long v = s0 & (mask - 1);
                for (int i = 1; i < sl; i++) v = (v << 8) | d[p + i];
                p += sl;
                if (v < 0 || p + v > end) throw new InvalidDataException("elemento EBML oltre il master padre");
                byte[] body = new byte[v];
                Buffer.BlockCopy(d, p, body, 0, (int)v);
                r.Add(new KeyValuePair<uint, byte[]>(id, body));
                p += (int)v;
            }
            return r;
        }

        static List<KeyValuePair<uint, byte[]>> Children(byte[] d) { return Children(d, 0, d.Length); }

        public MkvFile Read()
        {
            MkvFile f = new MkvFile();
            _sha = new SHA256CryptoServiceProvider();
            using (FileStream fs = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read, 4 << 20, FileOptions.SequentialScan))
            {
                _s = fs;
                long total = fs.Length;
                f.FileBytes = total;
                if (ReadId() != 0x1A45DFA3) throw new InvalidDataException("non e' un file EBML");
                byte[] hdr = Body(ReadSize());
                foreach (KeyValuePair<uint, byte[]> e in Children(hdr)) if (e.Key == 0x4282) f.DocType = Encoding.ASCII.GetString(e.Value);
                if (f.DocType != "matroska") f.Problems.Add("DocType '" + f.DocType + "' diverso da matroska");
                if (ReadId() != 0x18538067) throw new InvalidDataException("Segment assente");
                long segSize = ReadSize();
                long segStart = _pos;
                if (segStart + segSize != total) f.Problems.Add("dimensione del Segment (" + segSize + ") non coerente con il file (" + (total - segStart) + ")");
                long lastReport = 0;
                while (_pos < segStart + segSize)
                {
                    if (_cancel != null && _cancel.IsCancelled) throw new OperationCancelled();
                    long elemStart = _pos - segStart;
                    uint id = ReadId();
                    long size = ReadSize();
                    if (_pos + size > segStart + segSize) throw new InvalidDataException("elemento 0x" + id.ToString("X") + " oltre la fine del Segment");
                    byte[] body = Body(size);
                    switch (id)
                    {
                        case 0x1549A966: Info(f, body); break;
                        case 0x1654AE6B: foreach (KeyValuePair<uint, byte[]> e in Children(body)) if (e.Key == 0xAE) { f.Tracks.Add(TrackEntry(e.Value)); f.RawTrackEntries.Add(e.Value); } break;
                        case 0x1043A770: Chapters(f, body); break;
                        case 0x1F43B675: f.ClusterPositions.Add(elemStart); Cluster(f, body); break;
                        case 0x1C53BB6B: Cues(f, body); break;
                        case 0x114D9B74: case 0xEC: case 0x1254C367: case 0x1941A469: break;
                        default: f.Problems.Add("elemento di primo livello inatteso 0x" + id.ToString("X")); break;
                    }
                    if (OnProgress != null && _pos - lastReport > (64 << 20)) { lastReport = _pos; OnProgress(_pos, total); }
                }
                if (_pos != total) f.Problems.Add("byte dopo la fine del Segment");
                _sha.TransformFinalBlock(new byte[0], 0, 0);
                f.Sha256 = Hex.Of(_sha.Hash);
            }
            return f;
        }


        // Cues: ogni CueClusterPosition (a 64 bit) deve puntare all'inizio di un Cluster realmente letto.
        void Cues(MkvFile f, byte[] body)
        {
            foreach (KeyValuePair<uint, byte[]> e in Children(body))
            {
                if (e.Key != 0xBB) continue;
                f.CuePoints++;
                foreach (KeyValuePair<uint, byte[]> tp in Children(e.Value))
                {
                    if (tp.Key != 0xB7) continue;
                    foreach (KeyValuePair<uint, byte[]> c in Children(tp.Value))
                    {
                        if (c.Key != 0xF1) continue;
                        long p = (long)U(c.Value);
                        if (p > f.MaxCuePosition) f.MaxCuePosition = p;
                        if (!f.ClusterPositions.Contains(p)) f.Problems.Add("Cue verso una posizione che non e' un Cluster: " + p);
                    }
                }
            }
        }
        void Info(MkvFile f, byte[] body)
        {
            foreach (KeyValuePair<uint, byte[]> e in Children(body))
            {
                if (e.Key == 0x2AD7B1) f.TimestampScale = U(e.Value);
                else if (e.Key == 0x4489) f.DurationMs = F(e.Value);
            }
            if (f.TimestampScale != 1000000) f.Problems.Add("TimestampScale " + f.TimestampScale + " diverso da 1 ms");
        }

        MkvTrackInfo TrackEntry(byte[] body)
        {
            MkvTrackInfo t = new MkvTrackInfo();
            foreach (KeyValuePair<uint, byte[]> e in Children(body))
            {
                switch (e.Key)
                {
                    case 0xD7: t.Number = (int)U(e.Value); break;
                    case 0x73C5: t.Uid = U(e.Value); break;
                    case 0x83: t.Type = (int)U(e.Value); break;
                    case 0x86: t.CodecId = Encoding.ASCII.GetString(e.Value); break;
                    case 0x63A2: t.CodecPrivate = e.Value; break;
                    case 0x22B59C: t.Lang = Encoding.ASCII.GetString(e.Value); t.LangPresent = true; break;
                    case 0x536E: t.Name = Encoding.UTF8.GetString(e.Value); break;
                    case 0x88: t.Default = U(e.Value) != 0; break;
                    case 0x55AA: t.Forced = U(e.Value) != 0; break;
                    case 0x41E4:
                        foreach (KeyValuePair<uint, byte[]> m in Children(e.Value))
                        {
                            if (m.Key == 0x41E7) t.DoviType = (uint)U(m.Value);
                            else if (m.Key == 0x41ED) t.DoviRecord = m.Value;
                            else if (m.Key == 0x41A4) t.DoviName = Encoding.UTF8.GetString(m.Value);
                        }
                        break;
                    case 0xE0:
                        foreach (KeyValuePair<uint, byte[]> v in Children(e.Value))
                        {
                            if (v.Key == 0xB0) t.Width = (int)U(v.Value);
                            else if (v.Key == 0xBA) t.Height = (int)U(v.Value);
                            else if (v.Key == 0x55B0)
                                foreach (KeyValuePair<uint, byte[]> c in Children(v.Value))
                                {
                                    switch (c.Key)
                                    {
                                        case 0x55B1: t.Matrix = (int)U(c.Value); break;
                                        case 0x55B9: t.Range = (int)U(c.Value); break;
                                        case 0x55BA: t.Transfer = (int)U(c.Value); break;
                                        case 0x55BB: t.Primaries = (int)U(c.Value); break;
                                        case 0x55BC: t.MaxCll = (int)U(c.Value); break;
                                        case 0x55BD: t.MaxFall = (int)U(c.Value); break;
                                        case 0x55D0:
                                            t.Mastering = new double[10];
                                            foreach (KeyValuePair<uint, byte[]> mm in Children(c.Value))
                                                if (mm.Key >= 0x55D1 && mm.Key <= 0x55DA) t.Mastering[mm.Key - 0x55D1] = F(mm.Value);
                                            break;
                                    }
                                }
                        }
                        break;
                    case 0xE1:
                        foreach (KeyValuePair<uint, byte[]> a in Children(e.Value))
                        {
                            if (a.Key == 0xB5) t.SampleRate = F(a.Value);
                            else if (a.Key == 0x9F) t.Channels = (int)U(a.Value);
                            else if (a.Key == 0x6264) t.BitDepth = (int)U(a.Value);
                        }
                        break;
                }
            }
            return t;
        }

        void Chapters(MkvFile f, byte[] body)
        {
            foreach (KeyValuePair<uint, byte[]> ed in Children(body))
                if (ed.Key == 0x45B9)
                    foreach (KeyValuePair<uint, byte[]> at in Children(ed.Value))
                        if (at.Key == 0xB6)
                            foreach (KeyValuePair<uint, byte[]> x in Children(at.Value))
                                if (x.Key == 0x91) f.ChaptersMs.Add((long)(U(x.Value) / 1000000UL));
        }

        void Cluster(MkvFile f, byte[] body)
        {
            f.Clusters++;
            long ts = -1;
            int p = 0;
            // lettura sequenziale senza copiare i blocchi
            while (p < body.Length)
            {
                int b = body[p];
                int il = b >= 0x80 ? 1 : b >= 0x40 ? 2 : b >= 0x20 ? 3 : b >= 0x10 ? 4 : 0;
                if (il == 0 || p + il > body.Length) throw new InvalidDataException("ID non valido nel cluster");
                uint id = 0; for (int i = 0; i < il; i++) id = (id << 8) | body[p + i];
                p += il;
                int s0 = body[p]; int sl = 1, mask = 0x80;
                while (sl <= 8 && (s0 & mask) == 0) { sl++; mask >>= 1; }
                if (sl > 8 || p + sl > body.Length) throw new InvalidDataException("dimensione non valida nel cluster");
                long v = s0 & (mask - 1);
                for (int i = 1; i < sl; i++) v = (v << 8) | body[p + i];
                p += sl;
                if (p + v > body.Length) throw new InvalidDataException("elemento oltre la fine del cluster");
                if (id == 0xE7) { ulong x = 0; for (int i = 0; i < v; i++) x = (x << 8) | body[p + i]; ts = (long)x; }
                else if (id == 0xA3)
                {
                    if (ts < 0) throw new InvalidDataException("SimpleBlock prima del Timestamp del cluster");
                    int q = p;
                    int t0 = body[q]; int tl = 1, tm = 0x80;
                    while (tl <= 8 && (t0 & tm) == 0) { tl++; tm >>= 1; }
                    long track = t0 & (tm - 1);
                    for (int i = 1; i < tl; i++) track = (track << 8) | body[q + i];
                    q += tl;
                    short rel = (short)((body[q] << 8) | body[q + 1]);
                    int flags = body[q + 2];
                    q += 3;
                    if ((flags & 0x06) != 0) throw new InvalidDataException("lacing non atteso nel SimpleBlock");
                    f.Blocks++;
                    if (OnBlock != null) OnBlock((int)track, ts + rel, (flags & 0x80) != 0, body, q, (int)(p + v - q));
                }
                else if (id == 0xA0) throw new InvalidDataException("BlockGroup non atteso (il motore scrive solo SimpleBlock)");
                p += (int)v;
            }
        }
    }
}

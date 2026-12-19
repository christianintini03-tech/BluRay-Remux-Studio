// Writer Matroska integrato: EBML header, Segment (SeekHead, Info, Tracks, Chapters, Cluster, Cues).
// Dimensioni sempre note (nessun elemento a dimensione sconosciuta); Segment, durata e SeekHead
// vengono completati a fine scrittura.
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Brs
{
    public static class Ebml
    {
        public static void Id(Stream s, uint id)
        {
            if (id >= 0x1000000) s.WriteByte((byte)(id >> 24));
            if (id >= 0x10000) s.WriteByte((byte)(id >> 16));
            if (id >= 0x100) s.WriteByte((byte)(id >> 8));
            s.WriteByte((byte)id);
        }

        public static int SizeLen(long v)
        {
            int n = 1;
            while (n < 8 && v >= (1L << (7 * n)) - 1) n++;
            return n;
        }

        public static void Size(Stream s, long v, int len = 0)
        {
            if (len == 0) len = SizeLen(v);
            ulong x = (ulong)v | (1UL << (7 * len));
            for (int i = len - 1; i >= 0; i--) s.WriteByte((byte)(x >> (8 * i)));
        }

        public static void Bin(Stream s, uint id, byte[] d) { Id(s, id); Size(s, d.Length); s.Write(d, 0, d.Length); }
        public static void Str(Stream s, uint id, string v) { Bin(s, id, Encoding.UTF8.GetBytes(v)); }
        public static void UInt(Stream s, uint id, ulong v)
        {
            int n = 1; while (n < 8 && (v >> (8 * n)) != 0) n++;
            Id(s, id); Size(s, n);
            for (int i = n - 1; i >= 0; i--) s.WriteByte((byte)(v >> (8 * i)));
        }
        public static void Float(Stream s, uint id, double v)
        {
            byte[] b = BitConverter.GetBytes(v);
            Array.Reverse(b);
            Id(s, id); Size(s, 8); s.Write(b, 0, 8);
        }
        public static void Master(Stream s, uint id, MemoryStream body) { Id(s, id); Size(s, body.Length); body.WriteTo(s); }
    }

    public class MkvTrackHeader
    {
        public int Number;
        public ulong Uid;
        public int Type;                // 1 video, 2 audio, 17 sottotitoli
        public string CodecId = "", Lang = "und", Name = "";
        public byte[] CodecPrivate;
        public bool Default, Forced;
        public ulong DefaultDurationNs;
        public int Width, Height;
        public int DisplayWidth, DisplayHeight;   // convertitore: aspetto di visualizzazione (0 = come i pixel)
        public ulong CodecDelayNs, SeekPreRollNs;
        public double SampleRate;
        public int Channels, BitDepth;
        // Colore / HDR10
        public int Matrix = -1, Transfer = -1, Primaries = -1, Range = -1, BitsPerChannel = -1, MaxCll = -1, MaxFall = -1;
        public Mastering Mastering;
        // Dolby Vision
        public byte[] DoviRecord;
        public uint DoviType;
    }

    public class MkvWriter : IDisposable
    {
        const uint SEGMENT = 0x18538067, SEEKHEAD = 0x114D9B74, INFO = 0x1549A966, TRACKS = 0x1654AE6B, CHAPTERS = 0x1043A770, CLUSTER = 0x1F43B675, CUES = 0x1C53BB6B, VOID = 0xEC;
        const int SeekReserve = 200;
        readonly FileStream _fs;
        long _segData, _seekPos, _durationPos, _infoPos, _tracksPos, _chaptersPos = -1, _cuesPos = -1;
        MemoryStream _cluster;
        long _clusterTs = -1, _clusterPos = -1;
        readonly List<long[]> _cues = new List<long[]>(); // tempo ms, traccia, posizione cluster
        long _maxEndMs;
        public long Clusters, Blocks;
        readonly Random _rnd = new Random();
        public int VideoTrack = -1;
        public long ClusterMaxBytes = 32L << 20;
        public long ClusterMinMs = 1000;
        // Convertitore: nomi e lingua dei capitoli (null = "Capitolo NN", italiano, come per i dischi).
        public List<string> ChapterNames;
        public string ChapterLang;

        public MkvWriter(string path) { _fs = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read, 4 << 20); }

        public ulong NewUid() { byte[] b = new byte[8]; _rnd.NextBytes(b); ulong u = BitConverter.ToUInt64(b, 0) & 0x7FFFFFFFFFFFFFFFUL; return u == 0 ? 1 : u; }

        public void Begin(string title, List<MkvTrackHeader> tracks, List<double> chaptersSec) { Begin(title, tracks, chaptersSec, null); }

        // rawEntries: TrackEntry gia' esistenti copiate byte per byte (prima delle tracce generate da "tracks").
        public void Begin(string title, List<MkvTrackHeader> tracks, List<double> chaptersSec, List<byte[]> rawEntries)
        {
            MemoryStream h = new MemoryStream();
            Ebml.UInt(h, 0x4286, 1); Ebml.UInt(h, 0x42F7, 1); Ebml.UInt(h, 0x42F2, 4); Ebml.UInt(h, 0x42F3, 8);
            Ebml.Str(h, 0x4282, "matroska"); Ebml.UInt(h, 0x4287, 4); Ebml.UInt(h, 0x4285, 2);
            Ebml.Master(_fs, 0x1A45DFA3, h);
            Ebml.Id(_fs, SEGMENT); Ebml.Size(_fs, 0, 8);
            _segData = _fs.Position;
            _seekPos = _fs.Position;
            WriteVoid(_fs, SeekReserve);

            _infoPos = _fs.Position - _segData;
            MemoryStream info = new MemoryStream();
            Ebml.UInt(info, 0x2AD7B1, 1000000);
            byte[] uid = new byte[16]; _rnd.NextBytes(uid); Ebml.Bin(info, 0x73A4, uid);
            if (!string.IsNullOrEmpty(title)) Ebml.Str(info, 0x7BA9, title);
            Ebml.Str(info, 0x4D80, "BluRay Remux Studio (motore integrato)");
            Ebml.Str(info, 0x5741, "BluRay Remux Studio (autonomo)");
            long durOffsetInInfo = info.Length;
            Ebml.Float(info, 0x4489, 0);
            Ebml.Id(_fs, INFO); Ebml.Size(_fs, info.Length);
            _durationPos = _fs.Position + durOffsetInInfo + 3; // id (2 byte) + size (1 byte)
            info.WriteTo(_fs);

            _tracksPos = _fs.Position - _segData;
            MemoryStream tr = new MemoryStream();
            if (rawEntries != null) foreach (byte[] raw in rawEntries) { Ebml.Id(tr, 0xAE); Ebml.Size(tr, raw.Length); tr.Write(raw, 0, raw.Length); }
            foreach (MkvTrackHeader t in tracks) Ebml.Master(tr, 0xAE, Track(t));
            Ebml.Master(_fs, TRACKS, tr);

            if (chaptersSec != null && chaptersSec.Count > 0)
            {
                _chaptersPos = _fs.Position - _segData;
                MemoryStream ed = new MemoryStream();
                Ebml.UInt(ed, 0x45BC, NewUid());
                for (int i = 0; i < chaptersSec.Count; i++)
                {
                    MemoryStream at = new MemoryStream();
                    Ebml.UInt(at, 0x73C4, NewUid());
                    Ebml.UInt(at, 0x91, (ulong)Math.Round(chaptersSec[i] * 1000.0) * 1000000UL);
                    MemoryStream disp = new MemoryStream();
                    Ebml.Str(disp, 0x85, ChapterNames != null && i < ChapterNames.Count && !string.IsNullOrEmpty(ChapterNames[i]) ? ChapterNames[i] : "Capitolo " + (i + 1).ToString("00"));
                    Ebml.Str(disp, 0x437C, ChapterLang ?? "ita");
                    Ebml.Master(at, 0x80, disp);
                    Ebml.Master(ed, 0xB6, at);
                }
                MemoryStream ch = new MemoryStream();
                Ebml.Master(ch, 0x45B9, ed);
                Ebml.Master(_fs, CHAPTERS, ch);
            }
        }

        static void WriteVoid(Stream s, int total)
        {
            // total = byte complessivi occupati dall'elemento Void
            Ebml.Id(s, VOID);
            int body = total - 1 - 8;
            Ebml.Size(s, body, 8);
            s.Write(new byte[body], 0, body);
        }

        MemoryStream Track(MkvTrackHeader t)
        {
            MemoryStream m = new MemoryStream();
            Ebml.UInt(m, 0xD7, (ulong)t.Number);
            Ebml.UInt(m, 0x73C5, t.Uid);
            Ebml.UInt(m, 0x83, (ulong)t.Type);
            Ebml.UInt(m, 0x88, t.Default ? 1UL : 0UL);
            Ebml.UInt(m, 0x55AA, t.Forced ? 1UL : 0UL);
            Ebml.UInt(m, 0x9C, 0);
            Ebml.Str(m, 0x22B59C, string.IsNullOrEmpty(t.Lang) ? "und" : t.Lang);
            if (!string.IsNullOrEmpty(t.Name)) Ebml.Str(m, 0x536E, t.Name);
            Ebml.Str(m, 0x86, t.CodecId);
            if (t.CodecPrivate != null && t.CodecPrivate.Length > 0) Ebml.Bin(m, 0x63A2, t.CodecPrivate);
            if (t.DefaultDurationNs > 0) Ebml.UInt(m, 0x23E383, t.DefaultDurationNs);
            if (t.CodecDelayNs > 0) Ebml.UInt(m, 0x56AA, t.CodecDelayNs);
            if (t.SeekPreRollNs > 0) Ebml.UInt(m, 0x56BB, t.SeekPreRollNs);
            if (t.DoviRecord != null)
            {
                MemoryStream bam = new MemoryStream();
                Ebml.Str(bam, 0x41A4, MkvIds.DvMappingName);
                Ebml.UInt(bam, 0x41E7, t.DoviType);
                Ebml.Bin(bam, 0x41ED, t.DoviRecord);
                Ebml.Master(m, 0x41E4, bam);
            }
            if (t.Type == 1)
            {
                MemoryStream v = new MemoryStream();
                Ebml.UInt(v, 0xB0, (ulong)t.Width); Ebml.UInt(v, 0xBA, (ulong)t.Height);
                if (t.DisplayWidth > 0 && t.DisplayHeight > 0 && (t.DisplayWidth != t.Width || t.DisplayHeight != t.Height)) { Ebml.UInt(v, 0x54B0, (ulong)t.DisplayWidth); Ebml.UInt(v, 0x54BA, (ulong)t.DisplayHeight); }
                MemoryStream c = new MemoryStream();
                if (t.Matrix >= 0) Ebml.UInt(c, 0x55B1, (ulong)t.Matrix);
                if (t.BitsPerChannel > 0) Ebml.UInt(c, 0x55B2, (ulong)t.BitsPerChannel);
                if (t.Range >= 0) Ebml.UInt(c, 0x55B9, (ulong)t.Range);
                if (t.Transfer >= 0) Ebml.UInt(c, 0x55BA, (ulong)t.Transfer);
                if (t.Primaries >= 0) Ebml.UInt(c, 0x55BB, (ulong)t.Primaries);
                if (t.MaxCll >= 0) Ebml.UInt(c, 0x55BC, (ulong)t.MaxCll);
                if (t.MaxFall >= 0) Ebml.UInt(c, 0x55BD, (ulong)t.MaxFall);
                if (t.Mastering != null)
                {
                    Mastering x = t.Mastering;
                    MemoryStream mm = new MemoryStream();
                    // SEI 137: indice 0 = verde, 1 = blu, 2 = rosso
                    Ebml.Float(mm, 0x55D1, x.Gx[2] * 0.00002); Ebml.Float(mm, 0x55D2, x.Gy[2] * 0.00002);
                    Ebml.Float(mm, 0x55D3, x.Gx[0] * 0.00002); Ebml.Float(mm, 0x55D4, x.Gy[0] * 0.00002);
                    Ebml.Float(mm, 0x55D5, x.Gx[1] * 0.00002); Ebml.Float(mm, 0x55D6, x.Gy[1] * 0.00002);
                    Ebml.Float(mm, 0x55D7, x.Wx * 0.00002); Ebml.Float(mm, 0x55D8, x.Wy * 0.00002);
                    Ebml.Float(mm, 0x55D9, x.MaxLum * 0.0001); Ebml.Float(mm, 0x55DA, x.MinLum * 0.0001);
                    Ebml.Master(c, 0x55D0, mm);
                }
                if (c.Length > 0) Ebml.Master(v, 0x55B0, c);
                Ebml.Master(m, 0xE0, v);
            }
            else if (t.Type == 2)
            {
                MemoryStream a = new MemoryStream();
                if (t.SampleRate > 0) Ebml.Float(a, 0xB5, t.SampleRate);
                if (t.Channels > 0) Ebml.UInt(a, 0x9F, (ulong)t.Channels);
                if (t.BitDepth > 0) Ebml.UInt(a, 0x6264, (ulong)t.BitDepth);
                Ebml.Master(m, 0xE1, a);
            }
            return m;
        }

        // Frame in ordine di decodifica; timestamp in ms sulla timeline della playlist.
        public void Write(int track, long tsMs, bool key, byte[] data, long durMs)
        {
            bool newCluster = _cluster == null;
            if (!newCluster)
            {
                long rel = tsMs - _clusterTs;
                if (rel > 32000 || rel < -32000) newCluster = true;
                else if (_cluster.Length + data.Length > ClusterMaxBytes) newCluster = true;
                else if (track == VideoTrack && key && rel >= ClusterMinMs) newCluster = true;
            }
            if (newCluster)
            {
                FlushCluster();
                _clusterTs = Math.Max(0, tsMs);
                _clusterPos = _fs.Position - _segData;
                _cluster = new MemoryStream(1 << 22);
                Ebml.UInt(_cluster, 0xE7, (ulong)_clusterTs);
            }
            long r = tsMs - _clusterTs;
            if (r > 32767 || r < -32768) throw new InvalidOperationException("Timestamp relativo fuori intervallo (" + tsMs + " ms)");
            if (track == VideoTrack && key) _cues.Add(new long[] { Math.Max(0, tsMs), track, _clusterPos });
            Ebml.Id(_cluster, 0xA3);
            int hdr = 1 + 2 + 1;
            Ebml.Size(_cluster, hdr + data.Length);
            _cluster.WriteByte((byte)(0x80 | track));
            _cluster.WriteByte((byte)(r >> 8)); _cluster.WriteByte((byte)r);
            _cluster.WriteByte((byte)(key ? 0x80 : 0x00));
            _cluster.Write(data, 0, data.Length);
            Blocks++;
            if (tsMs + durMs > _maxEndMs) _maxEndMs = tsMs + durMs;
        }

        // Convertitore: BlockGroup con BlockDuration (sottotitoli di testo, che senza durata resterebbero a schermo).
        public void WriteGroup(int track, long tsMs, byte[] data, long durMs)
        {
            if (_cluster == null || tsMs - _clusterTs > 32000 || tsMs - _clusterTs < -32000 || _cluster.Length + data.Length > ClusterMaxBytes)
            {
                FlushCluster();
                _clusterTs = Math.Max(0, tsMs);
                _clusterPos = _fs.Position - _segData;
                _cluster = new MemoryStream(1 << 20);
                Ebml.UInt(_cluster, 0xE7, (ulong)_clusterTs);
            }
            long r = tsMs - _clusterTs;
            if (r > 32767 || r < -32768) throw new InvalidOperationException("Timestamp relativo fuori intervallo (" + tsMs + " ms)");
            MemoryStream blk = new MemoryStream();
            blk.WriteByte((byte)(0x80 | track)); blk.WriteByte((byte)(r >> 8)); blk.WriteByte((byte)r); blk.WriteByte(0);
            blk.Write(data, 0, data.Length);
            MemoryStream g = new MemoryStream();
            Ebml.Bin(g, 0xA1, blk.ToArray());
            Ebml.UInt(g, 0x9B, (ulong)Math.Max(0, durMs));
            Ebml.Master(_cluster, 0xA0, g);
            Blocks++;
            if (tsMs + durMs > _maxEndMs) _maxEndMs = tsMs + durMs;
        }

        void FlushCluster()
        {
            if (_cluster == null) return;
            Ebml.Master(_fs, CLUSTER, _cluster);
            Clusters++;
            _cluster = null;
        }

        public void Finish(double durationMs)
        {
            FlushCluster();
            if (_cues.Count > 0)
            {
                _cuesPos = _fs.Position - _segData;
                MemoryStream cues = new MemoryStream();
                foreach (long[] c in _cues)
                {
                    MemoryStream cp = new MemoryStream();
                    Ebml.UInt(cp, 0xB3, (ulong)c[0]);
                    MemoryStream pos = new MemoryStream();
                    Ebml.UInt(pos, 0xF7, (ulong)c[1]);
                    Ebml.UInt(pos, 0xF1, (ulong)c[2]);
                    Ebml.Master(cp, 0xB7, pos);
                    Ebml.Master(cues, 0xBB, cp);
                }
                Ebml.Master(_fs, CUES, cues);
            }
            long end = _fs.Position;
            // dimensione del Segment
            _fs.Position = _segData - 8;
            Ebml.Size(_fs, end - _segData, 8);
            // durata
            double dur = durationMs > 0 ? durationMs : _maxEndMs;
            _fs.Position = _durationPos;
            byte[] b = BitConverter.GetBytes(dur); Array.Reverse(b); _fs.Write(b, 0, 8);
            // SeekHead nello spazio riservato
            MemoryStream sh = new MemoryStream();
            AddSeek(sh, INFO, _infoPos); AddSeek(sh, TRACKS, _tracksPos);
            if (_chaptersPos >= 0) AddSeek(sh, CHAPTERS, _chaptersPos);
            if (_cuesPos >= 0) AddSeek(sh, CUES, _cuesPos);
            MemoryStream seek = new MemoryStream();
            Ebml.Master(seek, SEEKHEAD, sh);
            if (seek.Length > SeekReserve - 10) throw new InvalidOperationException("SeekHead troppo grande");
            _fs.Position = _seekPos;
            seek.WriteTo(_fs);
            WriteVoid(_fs, SeekReserve - (int)seek.Length);
            _fs.Position = end;
            _fs.Flush(true);
        }

        static void AddSeek(MemoryStream sh, uint id, long pos)
        {
            MemoryStream s = new MemoryStream();
            MemoryStream idb = new MemoryStream(); Ebml.Id(idb, id);
            Ebml.Bin(s, 0x53AB, idb.ToArray());
            Ebml.UInt(s, 0x53AC, (ulong)pos);
            Ebml.Master(sh, 0x4DBB, s);
        }

        public long Length { get { return _fs.Length; } }

        public void Dispose() { _fs.Dispose(); }
    }
}

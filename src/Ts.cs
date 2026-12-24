// Demuxer BDAV/M2TS integrato, in streaming (pacchetti da 192 byte: 4 byte TP_extra_header + 188 TS).
// Legge solo flussi gia' in chiaro: un pacchetto marcato come protetto o scrambled interrompe la lettura.
// Conteggi per PID (pacchetti, errori di continuita', PES, byte) per la verifica fail-closed.
using System;
using System.Collections.Generic;
using System.IO;

namespace Brs
{
    public class EncryptedSourceException : Exception { public EncryptedSourceException(string m) : base(m) { } }

    public class Pes
    {
        public int Pid, StreamId, StreamIdExt = -1;
        public long Pts = -1, Dts = -1;
        // PTS presente nell'intestazione PES. Serve perche' dopo la rimappatura sulla timeline della playlist
        // un PTS vero puo' diventare negativo (dati poco prima dell'In_time) e non va confuso con "PTS assente" (-1).
        public bool HasPts, HasDts;
        public byte[] Data;      // solo il payload ES (intestazione PES esclusa)
        public int Length;
    }

    public class PmtStream
    {
        public int Pid, StreamType;
        public DoviConfig Dovi = new DoviConfig();
        public List<int> DescriptorTags = new List<int>();
        public string Registration = "";
    }

    public class PidStats
    {
        public long Packets, PayloadPackets, CcErrors, Duplicates, Pes, PesBytes, TruncatedPes, BadPesHeaders, OrphanPayload, TeiErrors;
    }

    public class BdavDemuxer
    {
        readonly string _path;
        readonly CancelFlag _cancel;
        public Func<int, bool> Want;                  // PID da assemblare (null = tutti gli stream del PMT)
        public Action<Pes> OnPes;
        public Action<long, long> OnProgress;         // byte letti, totale
        public long MaxBytes = -1;                    // per l'analisi veloce: limite di lettura
        public bool StopRequested, DiscardPartialOnStop;
        public bool StoppedBeforeEof { get; private set; }

        public int PmtPid = -1, ProgramNumber = -1;
        public List<PmtStream> Streams = new List<PmtStream>();
        public bool PmtChanged;
        public readonly Dictionary<int, PidStats> Stats = new Dictionary<int, PidStats>();
        public long TotalPackets, BytesRead;

        class Assembly { public MemoryStream Buf = new MemoryStream(1 << 16); public bool Active, Started; public int Cc = -1; public byte[] Last = new byte[188]; }
        readonly Dictionary<int, Assembly> _asm = new Dictionary<int, Assembly>();
        byte[] _pmtSection;
        class PsiBuf { public MemoryStream Buf = new MemoryStream(); public bool Active; }
        readonly Dictionary<int, PsiBuf> _psi = new Dictionary<int, PsiBuf>();
        public bool[] WantTable;                      // alternativa veloce a Want (indice = PID)
        public long PsiCrcErrors;

        public BdavDemuxer(string path, CancelFlag cancel) { _path = path; _cancel = cancel; }

        PidStats St(int pid) { PidStats s; if (!Stats.TryGetValue(pid, out s)) { s = new PidStats(); Stats[pid] = s; } return s; }

        public PmtStream Stream(int pid) { foreach (PmtStream s in Streams) if (s.Pid == pid) return s; return null; }

        public void Run()
        {
            using (FileStream fs = PathUtil.OpenSource(_path, 4 << 20))
            {
                long total = fs.Length;
                if (total % 192 != 0) throw new InvalidDataException("Dimensione M2TS non multipla di 192 byte: " + _path);
                byte[] buf = new byte[192 * 8192];
                long lastReport = 0, consumed = 0;
                while (true)
                {
                    if (_cancel != null && _cancel.IsCancelled) throw new OperationCancelled();
                    if (StopRequested) break;
                    if (MaxBytes >= 0 && BytesRead >= MaxBytes) break;
                    int n = 0;
                    while (n < buf.Length) { int k = fs.Read(buf, n, buf.Length - n); if (k <= 0) break; n += k; }
                    if (n == 0) break;
                    if (n % 192 != 0) throw new InvalidDataException("Lettura M2TS troncata: " + _path);
                    for (int p = 0; p < n; p += 192)
                    {
                        Packet(buf, p);
                        consumed = BytesRead + p + 192;
                        if (StopRequested) break;
                    }
                    BytesRead += n;
                    if (OnProgress != null && BytesRead - lastReport > (64 << 20)) { lastReport = BytesRead; OnProgress(BytesRead, total); }
                }
                if (OnProgress != null) OnProgress(BytesRead, total);
                // Il FileStream puo' aver letto in anticipo fino a EOF anche se non tutti i pacchetti sono stati elaborati.
                StoppedBeforeEof = consumed < total && (StopRequested || (MaxBytes >= 0 && BytesRead >= MaxBytes));
                if (!(StoppedBeforeEof && DiscardPartialOnStop))
                    foreach (KeyValuePair<int, Assembly> kv in _asm) if (kv.Value.Active) Flush(kv.Key, kv.Value, true);
            }
        }

        void Packet(byte[] b, int o)
        {
            TotalPackets++;
            if ((b[o] & 0xC0) != 0) throw new EncryptedSourceException("Pacchetto protetto (copy_permission_indicator) a offset " + (BytesRead + o) + ": la sorgente non e' in chiaro, nessuna decifratura viene eseguita.");
            int t = o + 4;
            if (b[t] != 0x47) throw new EncryptedSourceException("Sync byte TS assente a offset " + (BytesRead + o) + ": flusso cifrato o non BDAV, non elaborabile.");
            bool tei = (b[t + 1] & 0x80) != 0, pusi = (b[t + 1] & 0x40) != 0;
            int pid = ((b[t + 1] & 0x1F) << 8) | b[t + 2];
            int scr = (b[t + 3] >> 6) & 3, afc = (b[t + 3] >> 4) & 3, cc = b[t + 3] & 0x0F;
            if (pid == 0x1FFF) return;
            PidStats st = St(pid);
            st.Packets++;
            if (scr != 0) throw new EncryptedSourceException("Pacchetto TS scrambled (PID 0x" + pid.ToString("x4") + "): la sorgente non e' in chiaro.");
            if (tei) { st.TeiErrors++; }
            int p = t + 4;
            bool disc = false;
            if ((afc & 2) != 0)
            {
                int al = b[p];
                if (al > 0) disc = (b[p + 1] & 0x80) != 0;
                p += 1 + al;
                if (p > t + 188) { st.BadPesHeaders++; return; }
            }
            if ((afc & 1) == 0) return;
            st.PayloadPackets++;
            int plen = t + 188 - p;

            if (pid == 0 || pid == PmtPid) { PsiPacket(pid, pusi, b, p, plen); return; }
            if (PmtPid < 0) return;
            if (WantTable != null ? !WantTable[pid] : (Want != null ? !Want(pid) : Stream(pid) == null)) return;

            Assembly a;
            if (!_asm.TryGetValue(pid, out a)) { a = new Assembly(); _asm[pid] = a; }
            if (a.Cc >= 0 && !disc)
            {
                int exp = (a.Cc + 1) & 0x0F;
                if (cc == a.Cc)
                {
                    // duplicato ammesso dallo standard solo se identico al pacchetto precedente
                    bool same = true;
                    for (int i = 0; i < 188; i++) if (a.Last[i] != b[t + i]) { same = false; break; }
                    if (same) { st.Duplicates++; return; }
                    st.CcErrors++;
                }
                else if (cc != exp) st.CcErrors++;
            }
            a.Cc = cc;
            Buffer.BlockCopy(b, t, a.Last, 0, 188);
            if (pusi)
            {
                if (a.Active) Flush(pid, a, false);
                a.Buf.SetLength(0);
                a.Active = true; a.Started = true;
            }
            if (!a.Active) { if (a.Started) st.OrphanPayload++; return; } // prima del primo inizio PES (inizio clip) e' normale
            a.Buf.Write(b, p, plen);
            // PES a lunghezza dichiarata: consegna appena completo
            if (a.Buf.Length >= 6)
            {
                byte[] d = a.Buf.GetBuffer();
                int declared = (d[4] << 8) | d[5];
                if (declared > 0 && a.Buf.Length >= declared + 6) Flush(pid, a, false);
            }
        }

        // Sezioni PSI (PAT/PMT) ricostruite anche su piu' pacchetti TS, con verifica del CRC32.
        void PsiPacket(int pid, bool pusi, byte[] b, int p, int len)
        {
            PsiBuf s;
            if (!_psi.TryGetValue(pid, out s)) { s = new PsiBuf(); _psi[pid] = s; }
            if (pusi)
            {
                int ptr = b[p];
                if (s.Active && ptr > 0) { s.Buf.Write(b, p + 1, Math.Min(ptr, len - 1)); TryPsi(pid, s); }
                s.Buf.SetLength(0); s.Active = true;
                int start = p + 1 + ptr;
                if (start < p + len) s.Buf.Write(b, start, p + len - start);
            }
            else if (s.Active) s.Buf.Write(b, p, len);
            TryPsi(pid, s);
        }

        void TryPsi(int pid, PsiBuf s)
        {
            if (!s.Active || s.Buf.Length < 3) return;
            byte[] d = s.Buf.GetBuffer();
            if (d[0] == 0xFF) { s.Active = false; return; }
            int secLen = ((d[1] & 0x0F) << 8) | d[2];
            if (s.Buf.Length < 3 + secLen) { if (s.Buf.Length > 4096 + 3) s.Active = false; return; }
            byte[] sec = new byte[3 + secLen];
            Buffer.BlockCopy(d, 0, sec, 0, sec.Length);
            s.Active = false;
            if (secLen < 9 || Crc32(sec) != 0) { PsiCrcErrors++; return; }
            if (pid == 0 && sec[0] == 0x00) ParsePat(sec);
            else if (pid == PmtPid && sec[0] == 0x02) ParsePmt(sec);
        }

        public static uint Crc32(byte[] d)
        {
            uint crc = 0xFFFFFFFF;
            foreach (byte x in d)
            {
                crc ^= (uint)x << 24;
                for (int k = 0; k < 8; k++) crc = (crc & 0x80000000) != 0 ? (crc << 1) ^ 0x04C11DB7 : crc << 1;
            }
            return crc;
        }

        void ParsePat(byte[] sec)
        {
            int end = sec.Length - 4;
            for (int q = 8; q + 4 <= end; q += 4)
            {
                int prog = (sec[q] << 8) | sec[q + 1];
                int pmt = ((sec[q + 2] & 0x1F) << 8) | sec[q + 3];
                if (prog != 0 && PmtPid < 0) { PmtPid = pmt; ProgramNumber = prog; }
            }
        }

        void ParsePmt(byte[] sec)
        {
            if (_pmtSection != null)
            {
                if (!Same(sec, _pmtSection)) PmtChanged = true;
                return;
            }
            _pmtSection = sec;
            int progInfo = ((sec[10] & 0x0F) << 8) | sec[11];
            int q = 12 + progInfo;
            int end = sec.Length - 4;
            while (q + 5 <= end)
            {
                PmtStream ps = new PmtStream();
                ps.StreamType = sec[q];
                ps.Pid = ((sec[q + 1] & 0x1F) << 8) | sec[q + 2];
                int esLen = ((sec[q + 3] & 0x0F) << 8) | sec[q + 4];
                int d = q + 5, dend = Math.Min(q + 5 + esLen, end);
                while (d + 2 <= dend)
                {
                    int tag = sec[d], dl = sec[d + 1];
                    if (d + 2 + dl > dend) break;
                    ps.DescriptorTags.Add(tag);
                    if (tag == 0x05 && dl >= 4) ps.Registration = System.Text.Encoding.ASCII.GetString(sec, d + 2, 4);
                    if (tag == 0xB0 && dl >= 4) ps.Dovi = ParseDovi(sec, d + 2, dl);
                    d += 2 + dl;
                }
                Streams.Add(ps);
                q += 5 + esLen;
            }
        }

        // Dolby Vision video stream descriptor (tag 0xB0).
        public static DoviConfig ParseDovi(byte[] b, int o, int len)
        {
            DoviConfig c = new DoviConfig();
            c.VersionMajor = b[o]; c.VersionMinor = b[o + 1];
            int v = (b[o + 2] << 8) | b[o + 3];
            c.Profile = (v >> 9) & 0x7F; c.Level = (v >> 3) & 0x3F; c.Rpu = (v >> 2) & 1; c.El = (v >> 1) & 1; c.Bl = v & 1;
            int q = o + 4;
            if (c.Bl == 0 && q + 2 <= o + len) { c.DependencyPid = ((b[q] << 8) | b[q + 1]) >> 3; q += 2; }
            if (q < o + len) c.Compat = b[q] >> 4;
            c.Found = true;
            return c;
        }

        static bool Same(byte[] a, byte[] b)
        {
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
            return true;
        }

        void Flush(int pid, Assembly a, bool atEof)
        {
            a.Active = false;
            PidStats st = St(pid);
            byte[] d = a.Buf.GetBuffer();
            int n = (int)a.Buf.Length;
            if (n < 9 || d[0] != 0 || d[1] != 0 || d[2] != 1) { st.BadPesHeaders++; return; }
            int sid = d[3];
            int declared = (d[4] << 8) | d[5];
            int total = declared > 0 ? declared + 6 : n;
            if (declared > 0 && n < total) { st.TruncatedPes++; return; }
            if ((d[6] & 0xC0) != 0x80) { st.BadPesHeaders++; return; }
            int flags = d[7], hlen = d[8];
            int h = 9;
            Pes pes = new Pes();
            pes.Pid = pid; pes.StreamId = sid;
            if ((flags & 0x80) != 0) { pes.Pts = Ts(d, h); pes.HasPts = true; h += 5; }
            if ((flags & 0xC0) == 0xC0) { pes.Dts = Ts(d, h); pes.HasDts = true; h += 5; }
            if ((flags & 0x20) != 0) h += 6;  // ESCR
            if ((flags & 0x10) != 0) h += 3;  // ES rate
            if ((flags & 0x08) != 0) h += 1;  // trick mode
            if ((flags & 0x04) != 0) h += 1;  // additional copy info
            if ((flags & 0x02) != 0) h += 2;  // CRC
            if ((flags & 0x01) != 0 && h < 9 + hlen)
            {
                int ef = d[h++];
                if ((ef & 0x80) != 0) h += 16;
                if ((ef & 0x40) != 0) h += 1 + d[h];
                if ((ef & 0x20) != 0) h += 2;
                if ((ef & 0x10) != 0) h += 2;
                if ((ef & 0x01) != 0 && h + 1 < 9 + hlen)
                {
                    int fl = d[h] & 0x7F;
                    if (fl >= 1 && (d[h + 1] & 0x80) == 0) pes.StreamIdExt = d[h + 1] & 0x7F;
                }
            }
            int start = 9 + hlen;
            if (start > total) { st.BadPesHeaders++; return; }
            pes.Length = total - start;
            pes.Data = new byte[pes.Length];
            Buffer.BlockCopy(d, start, pes.Data, 0, pes.Length);
            st.Pes++; st.PesBytes += pes.Length;
            if (OnPes != null) OnPes(pes);
        }

        static long Ts(byte[] d, int h)
        {
            long a = (d[h] >> 1) & 0x07, b = d[h + 1], c = d[h + 2] >> 1, e = d[h + 3], f = d[h + 4] >> 1;
            return (a << 30) + (b << 22) + (c << 15) + (e << 7) + f;
        }
    }
}

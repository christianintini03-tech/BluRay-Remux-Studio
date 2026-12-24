// Packetizer del motore integrato: dai PES del demuxer ai frame Matroska, senza ricodifica.
//  - HEVC/AVC: access unit separate dagli AUD, Annex-B -> NAL con lunghezza a 4 byte; Dolby Vision
//    dual layer: EL accoppiato per PTS e incapsulato in NAL 63, RPU (NAL 62) in coda (formato single-track).
//  - AC-3 / E-AC-3 / TrueHD (+ core AC-3 separato) / DTS (core + estensione HD) / LPCM stereo / PGS.
// Ogni anomalia (sincronismo perso, byte avanzati, AU senza PTS, EL non allineato) e' un errore fatale:
// il job non pubblica nulla.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Brs
{
    // Identificativi e costanti di contenitore raccolti in un solo punto (vedi resoconto: valori da
    // documentazione pubblica, non confrontati con un muxer di riferimento in questo ambiente).
    public static class MkvIds
    {
        public const string Hevc = "V_MPEGH/ISO/HEVC", Avc = "V_MPEG4/ISO/AVC", Ac3 = "A_AC3", Eac3 = "A_EAC3", TrueHd = "A_TRUEHD", Dts = "A_DTS", PcmBig = "A_PCM/INT/BIG", Pgs = "S_HDMV/PGS";
        public const uint DvcC = 0x64766343, DvvC = 0x64767643; // 'dvcC' (profili <= 7), 'dvvC' (profili > 7)
        public const string DvMappingName = "Dolby Vision configuration";
    }

    public class MuxFrame
    {
        public int Track;
        public long Pts, Dts;   // 90 kHz, timeline globale della playlist
        public bool Key;
        public byte[] Data;
        public long Seq;
    }

    public abstract class Packetizer
    {
        public TrackPlan Plan;
        public int TrackNumber;
        public bool ProbeOnly;
        public Action<MuxFrame> Emit;
        public readonly List<string> Errors = new List<string>();
        public readonly List<string> Warnings = new List<string>();
        public long Frames, OutBytes;
        public bool Fatal { get { return Errors.Count > 0; } }

        public abstract bool Ready { get; }
        public virtual byte[] CodecPrivate { get { return null; } }
        public abstract void Push(Pes p);
        public virtual void EndClip() { }
        public virtual void Finish() { }

        protected void Fail(string m) { if (Errors.Count < 20) Errors.Add(Plan.Describe() + ": " + m); }

        protected void Out(long pts, long dts, bool key, byte[] data, bool dtsPresent = false)
        {
            Frames++; OutBytes += data.Length;
            if (ProbeOnly || Emit == null) return;
            MuxFrame f = new MuxFrame();
            f.Track = TrackNumber; f.Pts = pts; f.Dts = dts < 0 && !dtsPresent ? pts : dts; f.Key = key; f.Data = data;
            Emit(f);
        }
    }

    // ---------------------------------------------------------------- video
    public class VideoPacketizer : Packetizer
    {
        class Au { public List<byte[]> Nals = new List<byte[]>(); public long Pts = -1, Dts = -1; public bool HasDts; }

        sealed class Clock
        {
            public long Pts, Dts;
            public bool HasDts, Used;
        }

        // Il payload degli stessi PID e' un flusso Annex B, non una sequenza di file Annex B indipendenti.
        // Conserva una sola NAL aperta, inclusi un eventuale start code o header a cavallo dei PES.
        sealed class HevcPesReader
        {
            const int MaxNal = 64 << 20;
            readonly MemoryStream _nal = new MemoryStream();
            bool _inNal;
            int _zeros;
            Clock _zero1, _zero2, _zero3, _nalClock;

            bool Append(byte[] d, int off, int len, VideoPacketizer pk)
            {
                if (_nal.Length + len > MaxNal) { pk.Fail("NAL HEVC oltre 64 MiB: flusso non supportato"); return false; }
                if (len > 0) _nal.Write(d, off, len);
                return true;
            }

            public void Push(Pes p, VideoPacketizer pk, bool el)
            {
                Clock clock = p.HasPts ? new Clock { Pts = p.Pts, Dts = p.Dts, HasDts = p.HasDts } : null;
                int seg = 0;
                for (int i = 0; i < p.Length; i++)
                {
                    byte b = p.Data[i];
                    if (b == 0)
                    {
                        _zero3 = _zero2; _zero2 = _zero1; _zero1 = clock;
                        if (_zeros < 3) _zeros++;
                        continue;
                    }
                    if (b == 1 && _zeros >= 2)
                    {
                        if (_inNal)
                        {
                            if (!Append(p.Data, seg, i - seg, pk)) return;
                            EmitNal(pk, el, false);
                            if (pk.Fatal) return;
                        }
                        // H.222.0 2.4.3.7: PTS/DTS appartengono alla prima AU che inizia nel PES.
                        // H.265 Annex B: un eventuale zero_byte fa parte del prefisso canonico a 4 byte.
                        _nalClock = _zeros == 3 ? _zero3 : _zero2;
                        _inNal = true; seg = i + 1; _zeros = 0;
                        continue;
                    }
                    if (!_inNal) { pk.Fail("byte prima del primo start code HEVC (" + (el ? "EL" : "BL") + ")"); return; }
                    _zeros = 0;
                }
                if (_inNal) Append(p.Data, seg, p.Length - seg, pk);
            }

            void EmitNal(VideoPacketizer pk, bool el, bool end)
            {
                byte[] data = _nal.GetBuffer();
                int n = (int)_nal.Length;
                while (n > 0 && data[n - 1] == 0) n--;
                if (n < 2)
                {
                    // Single-layer HEVC EOS_NUT (type 36), first header byte only, at physical EOF.
                    // Never drop a fragment between NALs, during a preview, inside a title or from EL.
                    if (end && !el && !pk._dual && pk.AllowTrailingEos && n == 1 && _nal.Length == 1 && data[0] == 0x48
                        && pk.Frames > 0 && pk._bl != null && pk._bl.Nals.Any(x => x.Length >= 3 && pk.Type(x) < 32 && (x[2] & 0x80) != 0))
                    {
                        pk.TrailingEosOmitted = true;
                        pk.Warnings.Add("HEVC: omesso solo il byte 0x48 del marcatore EOS incompleto a fine file; nessun fotogramma omesso. Sorgente intatta.");
                        return;
                    }
                    pk.Fail("NAL troncato (" + (el ? "EL" : "BL") + ")"); return;
                }
                int t = (data[0] >> 1) & 0x3F;
                if ((data[0] & 0x80) != 0 || (data[1] & 7) == 0 || (n < 3 && (t < 32 || t == 35)))
                { pk.Fail("intestazione o payload NAL HEVC non valido (" + (el ? "EL" : "BL") + ")"); return; }
                byte[] nal = new byte[n];
                Buffer.BlockCopy(data, 0, nal, 0, n);
                _nal.SetLength(0);
                pk.PushNal(nal, el, _nalClock);
            }

            public void End(VideoPacketizer pk, bool el)
            {
                if (_inNal) EmitNal(pk, el, true);
                _inNal = false; _zeros = 0; _zero1 = _zero2 = _zero3 = _nalClock = null;
                _nal.SetLength(0);
            }
        }

        readonly bool _hevc, _dual;
        HevcPesReader _blPes, _elPes;
        internal bool AllowTrailingEos, TrailingEosOmitted; public bool RequireAlignedPes; // estratti: il taglio attuale seleziona ancora PES interi
        Au _bl, _el;
        readonly Queue<Au> _blq = new Queue<Au>(), _elq = new Queue<Au>();
        public readonly List<byte[]> Vps = new List<byte[]>(), Sps = new List<byte[]>(), Pps = new List<byte[]>();
        public HevcSps SpsInfo;
        public readonly Hevc.SeiInfo Sei = new Hevc.SeiInfo();
        public long KeyFrames, RpuNals, ElAus, ElAudDropped, ElFillerDropped;
        byte[] _cp;

        public VideoPacketizer(TrackPlan plan, bool hevc, bool dual) { Plan = plan; _hevc = hevc; _dual = dual; }

        public override bool Ready { get { return Sps.Count > 0 && Pps.Count > 0 && (!_hevc || Vps.Count > 0) && !Fatal; } }

        public override byte[] CodecPrivate
        {
            get
            {
                if (_cp != null) return _cp;
                if (!Ready) return null;
                if (_hevc)
                {
                    if (SpsInfo == null) SpsInfo = Hevc.ParseSps(Sps[0]);
                    _cp = Hevc.BuildHvcc(SpsInfo, Vps, Sps, Pps);
                }
                else _cp = Avc.BuildAvcc(Sps, Pps);
                return _cp;
            }
        }

        int Type(byte[] n) { return _hevc ? (n[0] >> 1) & 0x3F : n[0] & 0x1F; }
        bool IsAud(int t) { return _hevc ? t == 35 : t == 9; }

        public override void Push(Pes p) { PushLayer(p, false); }
        public void PushEl(Pes p) { PushLayer(p, true); }

        void PushLayer(Pes p, bool el)
        {
            if (Fatal) return;
            if (_hevc && !RequireAlignedPes)
            {
                HevcPesReader reader = el ? _elPes : _blPes;
                if (reader == null) { reader = new HevcPesReader(); if (el) _elPes = reader; else _blPes = reader; }
                reader.Push(p, this, el);
                return;
            }
            if (AnnexB.LeadingGarbage(p.Data, 0, p.Length)) { Fail("byte non appartenenti a NAL all'inizio di un PES (" + (el ? "EL" : "BL") + "): NAL a cavallo di PES non supportati"); return; }
            List<byte[]> nals = AnnexB.Split(p.Data, 0, p.Length);
            for (int i = 0; i < nals.Count; i++)
            {
                byte[] n = nals[i];
                if (n.Length < (_hevc ? 2 : 1)) { Fail("NAL troncato"); return; }
                Clock clock = i == 0 && p.Pts >= 0 ? new Clock { Pts = p.Pts, Dts = p.Dts } : null;
                PushNal(n, el, clock);
                if (Fatal) return;
            }
        }

        void PushNal(byte[] n, bool el, Clock clock)
        {
            int t = Type(n);
            if (IsAud(t))
            {
                if (clock == null || clock.Used || clock.Pts < 0)
                { Fail("access unit senza PTS univoco (AUD non ancorato al PES)"); return; }
                clock.Used = true;
                if (el) { if (_el != null) CompleteEl(_el); } else { if (_bl != null) CompleteBl(_bl); }
                if (Fatal) return;
                Au a = new Au { Pts = clock.Pts, Dts = clock.Dts, HasDts = clock.HasDts };
                if (el) _el = a; else _bl = a;
            }
            Au cur = el ? _el : _bl;
            if (cur == null) { Fail("dati video prima del primo AUD (access unit delimiter assente): separazione dei frame non dimostrabile"); return; }
            cur.Nals.Add(n);
            if (!el) Inspect(n, t); else if (_hevc && t == 62) Plan.HasRpu = true;
        }

        public void EndProbeWindow()
        {
            // Fine di un campione volontariamente limitato, non fine reale della clip.
            _blPes = _elPes = null; _bl = _el = null; _blq.Clear(); _elq.Clear();
        }

        bool _paramsFrozen;
        static void AddDistinct(List<byte[]> l, byte[] n)
        {
            foreach (byte[] x in l) if (x.Length == n.Length && Enumerable.SequenceEqual(x, n)) return;
            if (l.Count < 16) l.Add(n);
        }

        // Parametri del CodecPrivate: tutti i VPS/SPS/PPS distinti della prima access unit.
        void Inspect(byte[] n, int t)
        {
            if (_hevc)
            {
                if (t == 32 && !_paramsFrozen) AddDistinct(Vps, n);
                else if (t == 33 && !_paramsFrozen) { if (Sps.Count == 0) { try { SpsInfo = Hevc.ParseSps(n); } catch (Exception ex) { Fail("SPS HEVC non interpretabile: " + ex.Message); } } AddDistinct(Sps, n); }
                else if (t == 34 && !_paramsFrozen) AddDistinct(Pps, n);
                else if (t == 39) { try { Hevc.ParseSei(n, 0, n.Length, Sei); } catch { } }
                else if (t == 62) Plan.HasRpu = true;
            }
            else
            {
                if (t == 7 && !_paramsFrozen) AddDistinct(Sps, n);
                else if (t == 8 && !_paramsFrozen) AddDistinct(Pps, n);
            }
        }

        void CompleteBl(Au a)
        {
            _bl = null;
            if (Sps.Count > 0) _paramsFrozen = true;
            if (_dual) { _blq.Enqueue(a); Pair(); }
            else EmitAu(a, null);
        }

        void CompleteEl(Au a)
        {
            _el = null;
            ElAus++;
            if (!_dual) { Fail("EL ricevuto ma la traccia non e' dual layer"); return; }
            _elq.Enqueue(a); Pair();
        }

        void Pair()
        {
            while (_blq.Count > 0 && _elq.Count > 0)
            {
                Au b = _blq.Dequeue(), e = _elq.Dequeue();
                if (b.Pts != e.Pts) { Fail("Enhancement Layer non allineato al Base Layer (PTS BL " + b.Pts + ", EL " + e.Pts + ")"); return; }
                EmitAu(b, e);
            }
            if (_blq.Count > 2000 || _elq.Count > 2000) Fail("Enhancement Layer e Base Layer non accoppiabili (coda > 2000 access unit)");
        }

        bool IsKey(Au a)
        {
            foreach (byte[] n in a.Nals)
            {
                int t = Type(n);
                if (_hevc) { if (t >= 16 && t <= 21) return true; }
                else
                {
                    if (t == 5) return true;
                    if (t == 6 && n.Length > 1)
                    {
                        byte[] r = Rbsp.Unescape(n, 1, n.Length - 1);
                        int q = 0;
                        while (q + 1 < r.Length)
                        {
                            int pt = 0; while (q < r.Length && r[q] == 0xFF) { pt += 255; q++; }
                            if (q >= r.Length) break; pt += r[q++];
                            int ps = 0; while (q < r.Length && r[q] == 0xFF) { ps += 255; q++; }
                            if (q >= r.Length) break; ps += r[q++];
                            if (pt == 6) return true;
                            q += ps;
                        }
                    }
                }
            }
            return false;
        }

        static void W32(MemoryStream m, int v) { m.WriteByte((byte)(v >> 24)); m.WriteByte((byte)(v >> 16)); m.WriteByte((byte)(v >> 8)); m.WriteByte((byte)v); }

        void EmitAu(Au b, Au e)
        {
            int size = 0;
            foreach (byte[] n in b.Nals) size += 4 + n.Length;
            if (e != null) foreach (byte[] n in e.Nals) size += 6 + n.Length;
            MemoryStream m = new MemoryStream(size);
            foreach (byte[] n in b.Nals) { W32(m, n.Length); m.Write(n, 0, n.Length); if (_hevc && Type(n) == 62) RpuNals++; }
            if (e != null)
            {
                List<byte[]> rpu = new List<byte[]>();
                foreach (byte[] n in e.Nals)
                {
                    int t = Type(n);
                    if (t == 35) { ElAudDropped++; continue; }
                    if (t == 38) { ElFillerDropped++; continue; }
                    if (t == 62) { rpu.Add(n); continue; }
                    W32(m, n.Length + 2); m.WriteByte(0x7E); m.WriteByte(0x01); m.Write(n, 0, n.Length);
                }
                foreach (byte[] n in rpu) { W32(m, n.Length); m.Write(n, 0, n.Length); RpuNals++; }
            }
            bool key = IsKey(b);
            if (key) KeyFrames++;
            Out(b.Pts, b.Dts, key, m.ToArray(), b.HasDts);
        }

        public override void EndClip()
        {
            if (Fatal) return;
            if (_blPes != null) _blPes.End(this, false);
            if (!Fatal && _elPes != null) _elPes.End(this, true);
            if (Fatal) return;
            if (_bl != null) CompleteBl(_bl);
            if (_el != null) CompleteEl(_el);
            if (_dual && (_blq.Count > 0 || _elq.Count > 0) && !ProbeOnly)
                Fail("a fine clip restano access unit non accoppiate (BL " + _blq.Count + ", EL " + _elq.Count + ")");
            _blq.Clear(); _elq.Clear();
        }
    }

    // ---------------------------------------------------------------- audio a frame
    public abstract class FramedAudio : Packetizer
    {
        byte[] _buf = new byte[1 << 16];
        int _len, _pos;
        readonly List<long[]> _marks = new List<long[]>(); // {offset nel buffer, pts}
        long _lastTs, _lastDur;
        bool _haveLast;   // un frame con tempo ancorato a un PTS e' gia' stato emesso in questa clip (il tempo puo' essere negativo)
        long _consumedBase;
        public int SampleRate, Channels;
        protected bool Seen;

        public override bool Ready { get { return Seen && !Fatal; } }

        // >0 dimensione del frame, 0 servono altri byte, <0 sincronismo non valido
        protected abstract int FrameSize(byte[] b, int pos, int avail);
        protected abstract long FrameDuration(byte[] b, int pos, int size);
        protected virtual void OnFrame(byte[] b, int pos, int size, long ts) { byte[] f = new byte[size]; Buffer.BlockCopy(b, pos, f, 0, size); Out(ts, -1, true, f); }
        protected virtual void FlushPending() { }

        public override void Push(Pes p)
        {
            if (Fatal) return;
            if (_pos > 0) { Buffer.BlockCopy(_buf, _pos, _buf, 0, _len - _pos); _len -= _pos; foreach (long[] m in _marks) m[0] -= _pos; _pos = 0; _marks.RemoveAll(x => x[0] < 0); }
            if (_len + p.Length > _buf.Length) { byte[] nb = new byte[Math.Max(_buf.Length * 2, _len + p.Length)]; Buffer.BlockCopy(_buf, 0, nb, 0, _len); _buf = nb; }
            // PTS presente anche se negativo sulla timeline della playlist (frame che inizia poco prima dell'In_time)
            if (p.HasPts) _marks.Add(new long[] { _len, p.Pts });
            Buffer.BlockCopy(p.Data, 0, _buf, _len, p.Length);
            _len += p.Length;
            while (_len - _pos > 0)
            {
                int sz = FrameSize(_buf, _pos, _len - _pos);
                if (sz == 0) break;
                if (sz < 0) { Fail("sincronismo audio perso (byte non riconosciuti a offset " + (_consumedBase + _pos) + ")"); _len = _pos = 0; return; }
                if (sz > _len - _pos) break;
                long ts = 0; bool marked = false;
                foreach (long[] m in _marks) if (m[0] == _pos) { ts = m[1]; marked = true; break; }
                if (!marked)
                {
                    if (!_haveLast) { Fail("primo frame audio senza PTS"); return; }
                    ts = _lastTs + _lastDur;
                }
                long dur = FrameDuration(_buf, _pos, sz);
                Seen = true;
                OnFrame(_buf, _pos, sz, ts);
                _lastTs = ts; _lastDur = dur; _haveLast = true;
                _pos += sz; _consumedBase += sz;
            }
        }

        public override void EndClip()
        {
            if (Fatal) return;
            FlushPending();
            if (_len - _pos > 0 && !ProbeOnly) Fail("frame audio incompleto a fine clip (" + (_len - _pos) + " byte)");
            _len = _pos = 0; _marks.Clear(); _haveLast = false;
        }
    }

    public static class Ac3Info
    {
        static readonly int[] Words48 = { 64, 64, 80, 80, 96, 96, 112, 112, 128, 128, 160, 160, 192, 192, 224, 224, 256, 256, 320, 320, 384, 384, 448, 448, 512, 512, 640, 640, 768, 768, 896, 896, 1024, 1024, 1152, 1152, 1280, 1280 };
        static readonly int[] Words32 = { 96, 96, 120, 120, 144, 144, 168, 168, 192, 192, 240, 240, 288, 288, 336, 336, 384, 384, 480, 480, 576, 576, 672, 672, 768, 768, 960, 960, 1152, 1152, 1344, 1344, 1536, 1536, 1728, 1728, 1920, 1920 };
        static readonly int[] Words44 = { 69, 70, 87, 88, 104, 105, 121, 122, 139, 140, 174, 175, 208, 209, 243, 244, 278, 279, 348, 349, 417, 418, 487, 488, 557, 558, 696, 697, 835, 836, 975, 976, 1114, 1115, 1253, 1254, 1393, 1394 };
        static readonly int[] AcmodCh = { 2, 1, 2, 3, 3, 4, 4, 5 };

        public static int Size(byte[] b, int pos, int avail)
        {
            if (avail < 6) return 0;
            if (b[pos] != 0x0B || b[pos + 1] != 0x77) return -1;
            int bsid = b[pos + 5] >> 3;
            if (bsid <= 10)
            {
                int fscod = b[pos + 4] >> 6, fc = b[pos + 4] & 0x3F;
                if (fc >= 38 || fscod == 3) return -1;
                int[] t = fscod == 0 ? Words48 : fscod == 1 ? Words44 : Words32;
                return t[fc] * 2;
            }
            if (bsid <= 16) return ((((b[pos + 2] & 0x07) << 8) | b[pos + 3]) + 1) * 2;
            return -1;
        }

        public static bool IsEac3(byte[] b, int pos) { return (b[pos + 5] >> 3) > 10; }
        public static int StreamType(byte[] b, int pos) { return b[pos + 2] >> 6; } // E-AC-3: 0 indip., 1 dipendente, 2 AC-3 convertito

        public static void Params(byte[] b, int pos, out int rate, out int channels, out int samples)
        {
            if (!IsEac3(b, pos))
            {
                int fscod = b[pos + 4] >> 6;
                rate = fscod == 0 ? 48000 : fscod == 1 ? 44100 : 32000;
                BitReader r = new BitReader(new byte[] { b[pos + 6], b[pos + 7] });
                int acmod = (int)r.U(3);
                if ((acmod & 1) != 0 && acmod != 1) r.Skip(2);
                if ((acmod & 4) != 0) r.Skip(2);
                if (acmod == 2) r.Skip(2);
                channels = AcmodCh[acmod] + r.U1();
                samples = 1536;
            }
            else
            {
                int fscod = b[pos + 4] >> 6;
                int nb = 6;
                if (fscod == 3) { int f2 = (b[pos + 4] >> 4) & 3; rate = f2 == 0 ? 24000 : f2 == 1 ? 22050 : 16000; }
                else { rate = fscod == 0 ? 48000 : fscod == 1 ? 44100 : 32000; int nbc = (b[pos + 4] >> 4) & 3; nb = nbc == 0 ? 1 : nbc == 1 ? 2 : nbc == 2 ? 3 : 6; }
                int acmod = (b[pos + 4] >> 1) & 7;
                channels = AcmodCh[acmod] + (b[pos + 4] & 1);
                samples = nb * 256;
            }
        }
    }

    // AC-3 (un frame per blocco) ed E-AC-3 (frame indipendente + dipendenti nello stesso blocco).
    public class Ac3Packetizer : FramedAudio
    {
        readonly bool _group;
        MemoryStream _pend; long _pendTs = -1;
        public Ac3Packetizer(TrackPlan plan, bool eac3) { Plan = plan; _group = eac3; }
        protected override int FrameSize(byte[] b, int pos, int avail) { return Ac3Info.Size(b, pos, avail); }
        protected override long FrameDuration(byte[] b, int pos, int size)
        {
            int rate, ch, smp; Ac3Info.Params(b, pos, out rate, out ch, out smp);
            if (!Seen || SampleRate == 0) { SampleRate = rate; Channels = ch; }
            bool dependent = Ac3Info.IsEac3(b, pos) && Ac3Info.StreamType(b, pos) == 1;
            return dependent ? 0 : 90000L * smp / rate;
        }
        protected override void OnFrame(byte[] b, int pos, int size, long ts)
        {
            if (!_group) { base.OnFrame(b, pos, size, ts); return; }
            bool dependent = Ac3Info.IsEac3(b, pos) && Ac3Info.StreamType(b, pos) == 1;
            if (dependent && _pend == null) { Fail("frame E-AC-3 dipendente senza frame indipendente"); return; }
            if (!dependent) { FlushPending(); _pend = new MemoryStream(); _pendTs = ts; }
            _pend.Write(b, pos, size);
        }
        protected override void FlushPending()
        {
            if (_pend == null) return;
            Out(_pendTs, -1, true, _pend.ToArray());
            _pend = null;
        }
    }

    // Dolby TrueHD: una access unit per blocco. Il core AC-3 incorporato arriva come PES separati.
    public class TrueHdPacketizer : FramedAudio
    {
        static readonly int[] ChCount = { 2, 1, 1, 2, 2, 2, 2, 1, 1, 2, 2, 1, 1 };
        public TrueHdPacketizer(TrackPlan plan) { Plan = plan; }
        public bool MajorSyncSeen;
        public override bool Ready { get { return MajorSyncSeen && !Fatal; } }
        protected override int FrameSize(byte[] b, int pos, int avail)
        {
            if (avail < 4) return 0;
            int sz = (((b[pos] & 0x0F) << 8) | b[pos + 1]) * 2;
            if (sz < 4) return -1;
            return sz;
        }
        protected override long FrameDuration(byte[] b, int pos, int size)
        {
            if (size >= 12 && b[pos + 4] == 0xF8 && b[pos + 5] == 0x72 && b[pos + 6] == 0x6F && b[pos + 7] == 0xBA)
            {
                int code = b[pos + 8] >> 4;
                int baseRate = (code & 8) != 0 ? 44100 : 48000;
                SampleRate = baseRate << (code & 7);
                uint fi = ((uint)b[pos + 8] << 24) | ((uint)b[pos + 9] << 16) | ((uint)b[pos + 10] << 8) | b[pos + 11];
                int a8 = (int)(fi & 0x1FFF), a6 = (int)((fi >> 15) & 0x1F);
                int ch = 0, mask = a8 != 0 ? a8 : a6;
                for (int i = 0; i < 13; i++) if ((mask & (1 << i)) != 0) ch += ChCount[i];
                Channels = ch;
                MajorSyncSeen = true;
            }
            int br = (SampleRate == 0 || SampleRate % 44100 != 0) ? 48000 : 44100;
            return br == 48000 ? 75 : (90000L * 40 / 44100);
        }
    }

    // DTS / DTS-HD: core (7FFE8001) + estensione HD (64582025) nello stesso blocco.
    public class DtsPacketizer : FramedAudio
    {
        static readonly int[] Rates = { 0, 8000, 16000, 32000, 0, 0, 11025, 22050, 44100, 0, 0, 12000, 24000, 48000, 0, 0 };
        static readonly int[] AmodeCh = { 1, 2, 2, 2, 2, 3, 3, 4, 4, 5, 6, 6, 6, 7, 8, 8 };
        MemoryStream _pend; long _pendTs = -1;
        public bool HasExtension;
        public DtsPacketizer(TrackPlan plan) { Plan = plan; }

        static bool IsCore(byte[] b, int p) { return b[p] == 0x7F && b[p + 1] == 0xFE && b[p + 2] == 0x80 && b[p + 3] == 0x01; }
        static bool IsExt(byte[] b, int p) { return b[p] == 0x64 && b[p + 1] == 0x58 && b[p + 2] == 0x20 && b[p + 3] == 0x25; }

        protected override int FrameSize(byte[] b, int pos, int avail)
        {
            if (avail < 4) return 0;
            if (IsCore(b, pos))
            {
                if (avail < 11) return 0;
                BitReader r = new BitReader(new byte[] { b[pos + 4], b[pos + 5], b[pos + 6], b[pos + 7] });
                r.Skip(1 + 5 + 1 + 7);
                int fsize = (int)r.U(14) + 1;
                return fsize < 96 ? -1 : fsize;
            }
            if (IsExt(b, pos))
            {
                if (avail < 12) return 0;
                BitReader r = new BitReader(new byte[] { b[pos + 4], b[pos + 5], b[pos + 6], b[pos + 7], b[pos + 8], b[pos + 9], b[pos + 10], b[pos + 11] });
                r.Skip(8 + 2);
                bool big = r.U1() == 1;
                r.Skip(big ? 12 : 8);
                return (int)r.U(big ? 20 : 16) + 1;
            }
            return -1;
        }

        protected override long FrameDuration(byte[] b, int pos, int size)
        {
            if (!IsCore(b, pos)) { HasExtension = true; return 0; }
            BitReader r = new BitReader(new byte[] { b[pos + 4], b[pos + 5], b[pos + 6], b[pos + 7], b[pos + 8], b[pos + 9], b[pos + 10], b[pos + 11], b[pos + 12], b[pos + 13] });
            r.Skip(1 + 5 + 1);
            int nblks = (int)r.U(7) + 1;
            r.Skip(14);
            int amode = (int)r.U(6), sfreq = (int)r.U(4);
            r.Skip(5 + 1 + 1 + 1 + 1 + 1 + 3 + 1 + 1);
            int lff = (int)r.U(2);
            int rate = Rates[sfreq];
            if (rate == 0) { Fail("frequenza DTS non valida"); return 0; }
            SampleRate = rate; Channels = (amode < 16 ? AmodeCh[amode] : 0) + (lff == 1 || lff == 2 ? 1 : 0);
            return 90000L * nblks * 32 / rate;
        }

        protected override void OnFrame(byte[] b, int pos, int size, long ts)
        {
            if (IsCore(b, pos)) { FlushPending(); _pend = new MemoryStream(); _pendTs = ts; }
            else if (_pend == null) { Fail("estensione DTS-HD senza core (flusso solo estensione non supportato)"); return; }
            _pend.Write(b, pos, size);
        }

        protected override void FlushPending()
        {
            if (_pend == null) return;
            Out(_pendTs, -1, true, _pend.ToArray());
            _pend = null;
        }
    }

    // LPCM BD (intestazione 4 byte per PES, campioni big-endian). Solo stereo: per piu' canali
    // servirebbe un riordino dei canali, non implementato (bloccato in analisi).
    public class LpcmPacketizer : Packetizer
    {
        public int SampleRate, Channels, BitDepth, Assignment = -1;
        bool _seen;
        public LpcmPacketizer(TrackPlan plan) { Plan = plan; }
        public override bool Ready { get { return _seen && !Fatal; } }
        public override void Push(Pes p)
        {
            if (Fatal) return;
            if (p.Length < 4) { Fail("PES LPCM troncato"); return; }
            int size = (p.Data[0] << 8) | p.Data[1];
            int asg = p.Data[2] >> 4, fs = p.Data[2] & 0x0F, bits = p.Data[3] >> 6;
            if (size != p.Length - 4) { Fail("dimensione LPCM dichiarata " + size + " diversa dai dati " + (p.Length - 4)); return; }
            if (Assignment >= 0 && asg != Assignment) { Fail("configurazione canali LPCM variabile"); return; }
            Assignment = asg;
            SampleRate = fs == 1 ? 48000 : fs == 4 ? 96000 : fs == 5 ? 192000 : 0;
            BitDepth = bits == 1 ? 16 : bits == 2 ? 24 : bits == 3 ? 24 : 0;
            Channels = asg == 3 ? 2 : 0;
            if (asg != 3) { Fail("LPCM con assegnazione canali " + asg + " (solo stereo supportato)"); return; }
            if (SampleRate == 0 || BitDepth == 0) { Fail("parametri LPCM non validi"); return; }
            if (!p.HasPts) { Fail("PES LPCM senza PTS"); return; }
            // Un pacchetto anteriore a zero e' pertinente solo se contiene campioni dopo l'In_time.
            // La MKV conserva il blocco intero. Se termina prima o esattamente sul taglio, non certificare.
            if (p.Pts < 0 && -p.Pts * SampleRate * Channels * (BitDepth / 8) >= (long)size * 90000)
            { Fail("pacchetto LPCM interamente prima dell'In_time"); return; }
            _seen = true;
            byte[] d = new byte[p.Length - 4];
            Buffer.BlockCopy(p.Data, 4, d, 0, d.Length);
            Out(p.Pts, -1, true, d);
        }
    }

    // PGS: un display set (da PCS 0x16 a END 0x80) per blocco, timestamp del PCS.
    public class PgsPacketizer : Packetizer
    {
        MemoryStream _ds; long _dsPts = -1; bool _dsForced, _dsHasObjects, _leadingDisplay;
        public long DisplaySets, ForcedSets, SetsWithObjects;
        public PgsPacketizer(TrackPlan plan) { Plan = plan; }
        public override bool Ready { get { return !Fatal; } }
        public override void Push(Pes p)
        {
            if (Fatal) return;
            int q = 0;
            while (q < p.Length)
            {
                if (q + 3 > p.Length) { Fail("segmento PGS troncato"); return; }
                int type = p.Data[q], len = (p.Data[q + 1] << 8) | p.Data[q + 2];
                if (q + 3 + len > p.Length) { Fail("segmento PGS oltre la fine del PES"); return; }
                if (type == 0x16)
                {
                    if (_ds != null) { Fail("display set PGS senza segmento END"); return; }
                    if (!p.HasPts) { Fail("PCS senza PTS"); return; }
                    // Un display set resta attivo fino al PCS successivo: non certificare stati esauriti prima del titolo.
                    if (_leadingDisplay && p.Pts <= 0) { Fail("display set PGS interamente prima dell'In_time"); return; }
                    _leadingDisplay = p.Pts < 0;
                    _ds = new MemoryStream(); _dsPts = p.Pts; _dsForced = false; _dsHasObjects = false;
                    if (len >= 11)
                    {
                        int nObj = p.Data[q + 3 + 10];
                        int o = q + 3 + 11;
                        for (int i = 0; i < nObj && o + 8 <= q + 3 + len; i++)
                        {
                            int fl = p.Data[o + 3];
                            _dsHasObjects = true;
                            if ((fl & 0x40) != 0) _dsForced = true;
                            o += 8 + ((fl & 0x80) != 0 ? 8 : 0);
                        }
                    }
                }
                else if (_ds == null) { Fail("segmento PGS 0x" + type.ToString("x2") + " fuori da un display set"); return; }
                else if (type != 0x14 && type != 0x15 && type != 0x17 && type != 0x80) { Fail("tipo di segmento PGS sconosciuto 0x" + type.ToString("x2")); return; }
                _ds.Write(p.Data, q, 3 + len);
                q += 3 + len;
                if (type == 0x80) Close();
            }
        }
        void Close()
        {
            DisplaySets++;
            if (_dsHasObjects) { SetsWithObjects++; if (_dsForced) ForcedSets++; }
            Out(_dsPts, -1, true, _ds.ToArray());
            _ds = null;
        }
        public override void EndClip()
        {
            if (_ds != null && !ProbeOnly) Fail("display set PGS incompleto a fine clip");
            _ds = null; _leadingDisplay = false;
        }
    }
}

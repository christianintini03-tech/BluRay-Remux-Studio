// Traccia italiana Dolby Digital (AC-3) 5.1 di COMPATIBILITA' (opzione esplicita, disattivata di default).
// - Ac3Option: quando e' proponibile (sorgente italiana DTS / DTS-HD 5.1, nessun AC-3 italiano 5.1 gia' presente, una sola clip).
// - Ac3Converter: DTS -> PCM (decodificatore dca) -> AC-3 640 kb/s (codificatore ac3) durante il remux, a flusso.
// - Ac3Verifier: sul file RILETTO decodifica di nuovo sia la traccia DTS sia l'AC-3 scritto e misura ordine dei canali,
//   livelli e sincronismo. Le tracce originali non vengono toccate: la nuova traccia ha il numero successivo all'ultima.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;

namespace Brs
{
    public class Ac3Exception : Exception { public Ac3Exception(string m) : base("Traccia AC-3 italiana di compatibilita': " + m) { } }

    public class Ac3Run
    {
        public int Number;
        public TrackRun Source;
        public MkvTrackHeader Header;
        public Ac3Converter Conv;
        public long Frames, FirstMs = long.MinValue, LastMs = long.MinValue;
    }

    public static class Ac3Option
    {
        public const int Kbps = 640;
        public const string Label = "Aggiungi traccia italiana Dolby Digital 5.1 di compatibilità (AC-3 640 kb/s, conversione con perdita; tracce originali invariate)";

        public static string TrackName(TrackPlan src)
        {
            string from = src.Coding == 0x86 ? "DTS-HD MA" : src.Coding == 0x85 ? "DTS-HD HRA" : "DTS";
            return "Italiano - Dolby Digital 5.1 (compatibilità, compressione con perdita, da " + from + ")";
        }

        static bool IsDts(TrackPlan x) { return x.Coding == 0x82 || x.Coding == 0x85 || x.Coding == 0x86; }

        // Sorgente della conversione per il titolo che verra' effettivamente scritto, oppure null con il motivo.
        public static TrackPlan Source(Title t, out string reason)
        {
            reason = "";
            if (t == null) { reason = "nessun titolo selezionato"; return null; }
            List<TrackPlan> ita = t.Tracks.Where(x => x.Kind == "audio" && x.Lang == "ita").ToList();
            TrackPlan dup = ita.FirstOrDefault(x => (x.Coding == 0x81 && (x.Channels == 6 || x.Channels == 0)) || (x.Coding == 0x83 && x.Role == "core"));
            if (dup != null) { reason = "c'e' gia' un audio italiano Dolby Digital (AC-3) " + (dup.Channels > 0 ? dup.Channels + " canali" : "a canali non determinati") + ": " + dup.Describe() + " - nessun duplicato aggiunto"; return null; }
            if (ita.Count == 0) { reason = "nessuna traccia audio italiana nel titolo" + (t.Excluded.Count > 0 ? " (o esclusa dalla copia)" : ""); return null; }
            List<TrackPlan> ok = ita.Where(x => x.Supported && IsDts(x) && x.Channels == 6).ToList();
            if (ok.Count == 0)
            {
                reason = "nessuna sorgente italiana 5.1 supportata (servono DTS o DTS-HD a 6 canali; la conversione non simula il 5.1 da sorgenti con meno canali e non riduce il 7.1). Tracce italiane: " +
                    string.Join("; ", ita.Select(x => x.Describe() + (x.Channels > 0 ? " " + x.Channels + " canali" : "")).ToArray());
                return null;
            }
            if (t.Clips.Count != 1) { reason = "titolo con " + t.Clips.Count + " clip: alle giunzioni il sincronismo della conversione non e' garantito, opzione non disponibile in questa versione"; return null; }
            return ok.FirstOrDefault(x => x.Default) ?? ok[0];
        }

        // Disponibilita' complessiva (sorgente + librerie verificate) per la UI e i pre-controlli.
        public static TrackPlan Available(Title t, out string reason)
        {
            TrackPlan s = Source(t, out reason);
            if (s == null) return null;
            string why;
            if (!FfLib.Present(out why)) { reason = why; return null; }
            return s;
        }
    }

    // Intestazione di un frame AC-3 (ATSC A/52): sync, frequenza, bitrate, modo dei canali, LFE, CRC.
    public static class Ac3Frame
    {
        static readonly int[] KbpsTab = { 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320, 384, 448, 512, 576, 640 };
        public static bool Parse(byte[] d, int off, int len, out int acmod, out int lfeon, out int kbps, out int fscod, out bool crcOk)
        {
            acmod = lfeon = kbps = fscod = -1; crcOk = false;
            if (len < 8 || d[off] != 0x0B || d[off + 1] != 0x77) return false;
            fscod = d[off + 4] >> 6; int frmsizecod = d[off + 4] & 0x3F;
            if (frmsizecod / 2 >= KbpsTab.Length) return false;
            kbps = KbpsTab[frmsizecod / 2];
            int bsid = d[off + 5] >> 3; if (bsid > 8) return false;
            acmod = d[off + 6] >> 5;
            int bit = 3;
            if ((acmod & 1) != 0 && acmod != 1) bit += 2;
            if ((acmod & 4) != 0) bit += 2;
            if (acmod == 2) bit += 2;
            lfeon = (d[off + 6] >> (7 - bit)) & 1;
            if (fscod != 0 || kbps * 4 != len) return false;   // 48 kHz: 2 * kb/s parole da 16 bit
            int crc = 0;
            for (int i = off + 2; i < off + len; i++)
            {
                crc ^= d[i] << 8;
                for (int k = 0; k < 8; k++) crc = (crc & 0x8000) != 0 ? ((crc << 1) ^ 0x8005) & 0xFFFF : (crc << 1) & 0xFFFF;
            }
            crcOk = crc == 0;
            return true;
        }
    }

    // Conversione a flusso durante il remux. Ogni errore e' un'eccezione: il job fallisce e nessun file viene pubblicato.
    public sealed class Ac3Converter : IDisposable
    {
        public const int Rate = 48000, Frame = 1536;
        IntPtr dec, enc, pkt, fr, sf, opk; FfGraph g;
        public string DecFmt = "", DecLayout = "", DecProfile = "", DecBits = "";
        long firstPos = long.MinValue, decoded;
        public long InputFrames, OutputFrames, DroppedHead, TailSamples;
        List<MuxFrame> outq;
        readonly int track;

        public Ac3Converter(int trackNumber)
        {
            track = trackNumber;
            string why;
            if (!FfLib.Ensure(out why)) throw new Ac3Exception(why);
            IntPtr dc = Ff.avcodec_find_decoder_by_name("dca");
            dec = Ff.avcodec_alloc_context3(dc);
            Ok(Ff.av_opt_set(dec, "pkt_timebase", "1/48000", 0), "pkt_timebase");
            Ok(Ff.avcodec_open2(dec, dc, IntPtr.Zero), "apertura del decodificatore DTS");
            pkt = Ff.av_packet_alloc(); fr = Ff.av_frame_alloc(); sf = Ff.av_frame_alloc(); opk = Ff.av_packet_alloc();
        }

        static void Ok(int r, string what) { if (r < 0) throw new Ac3Exception(what + ": " + Ff.Err(r)); }

        // Hook di test: errore simulato al frame indicato (verifica che un guasto non produca un risultato pubblicato).
        public static int TestFailAtFrame = -1;

        public List<MuxFrame> Push(byte[] data, long pts90)
        {
            outq = new List<MuxFrame>();
            if (TestFailAtFrame >= 0 && InputFrames == TestFailAtFrame) throw new Ac3Exception("errore di conversione simulato dal test al frame " + InputFrames);
            long pos = pts90 >= 0 ? (long)Math.Round(pts90 * 8.0 / 15.0) : long.MinValue;
            if (firstPos == long.MinValue)
            {
                if (pos == long.MinValue) throw new Ac3Exception("primo frame DTS senza tempo di presentazione");
                firstPos = pos;
            }
            else if (pos != long.MinValue && Math.Abs(pos - (firstPos + decoded)) > 48)
                throw new Ac3Exception("discontinuita' nella traccia sorgente a " + Remux.Ms(pts90) + " ms (atteso campione " + (firstPos + decoded) + ", trovato " + pos + "): il sincronismo non sarebbe garantito");
            Ok(Ff.av_new_packet(pkt, data.Length), "av_new_packet");
            if (Marshal.ReadInt32(pkt, Ff.PKT_SIZE) != data.Length) throw new Ac3Exception("struttura AVPacket inattesa");
            Marshal.Copy(data, 0, Marshal.ReadIntPtr(pkt, Ff.PKT_DATA), data.Length);
            Marshal.WriteInt64(pkt, Ff.PKT_PTS, firstPos + decoded);
            try { Receive(pkt); } finally { Ff.av_packet_unref(pkt); }
            InputFrames++;
            return outq;
        }

        public List<MuxFrame> Flush()
        {
            outq = new List<MuxFrame>();
            if (firstPos == long.MinValue) throw new Ac3Exception("nessun frame DTS ricevuto dalla traccia sorgente");
            Receive(IntPtr.Zero);
            if (g == null) throw new Ac3Exception("il decodificatore DTS non ha prodotto audio");
            Ok(Ff.av_buffersrc_add_frame(g.Src, IntPtr.Zero), "fine del filtro");
            Pump();
            Encode(IntPtr.Zero);
            if (OutputFrames == 0) throw new Ac3Exception("nessun frame AC-3 prodotto");
            return outq;
        }

        void Receive(IntPtr p)
        {
            int sr = Ff.avcodec_send_packet(dec, p);
            if (sr < 0 && sr != Ff.EOF) Ok(sr, "decodifica DTS (frame " + InputFrames + ")");
            while (true)
            {
                int r = Ff.avcodec_receive_frame(dec, fr);
                if (r == Ff.EAGAIN || r == Ff.EOF) break;
                Ok(r, "decodifica DTS (frame " + InputFrames + ")");
                int n = Marshal.ReadInt32(fr, Ff.FRAME_NB_SAMPLES);
                if (g == null) Setup();
                else if (Ff.OptGet(dec, "ch_layout") != DecLayout) throw new Ac3Exception("la disposizione dei canali della sorgente e' cambiata durante il film (" + DecLayout + " -> " + Ff.OptGet(dec, "ch_layout") + ")");
                decoded += n;
                Ok(Ff.av_buffersrc_add_frame(g.Src, fr), "filtro audio");
                Pump();
            }
        }

        void Setup()
        {
            DecFmt = Ff.Str(Ff.av_get_sample_fmt_name(Marshal.ReadInt32(fr, Ff.FRAME_FORMAT)));
            DecLayout = Ff.OptGet(dec, "ch_layout"); DecProfile = Ff.OptGet(dec, "profile"); DecBits = Ff.OptGet(dec, "bits_per_raw_sample");
            string rate = Ff.OptGet(dec, "ar");
            if (rate != "48000") throw new Ac3Exception("frequenza della sorgente " + rate + " Hz: solo 48 kHz e' supportato (nessun ricampionamento)");
            if (DecLayout != "5.1(side)" && DecLayout != "5.1") throw new Ac3Exception("la sorgente decodificata non e' 5.1 (" + DecLayout + "): nessun 5.1 simulato");
            g = new FfGraph(DecFmt, DecLayout, Rate, Frame);
            IntPtr ec = Ff.avcodec_find_encoder_by_name("ac3");
            enc = Ff.avcodec_alloc_context3(ec);
            Ok(Ff.av_opt_set_int(enc, "ar", Rate, 0), "frequenza del codificatore");
            Ok(Ff.av_opt_set(enc, "ch_layout", DecLayout, 0), "canali del codificatore");
            Ok(Ff.av_opt_set(enc, "time_base", "1/48000", 0), "base dei tempi del codificatore");
            IntPtr par = Ff.avcodec_parameters_alloc();
            try
            {
                Ok(Ff.avcodec_parameters_from_context(par, enc), "parametri del codificatore");
                int fmt0 = Marshal.ReadInt32(par, Ff.PAR_FORMAT), nch = Marshal.ReadInt32(par, Ff.PAR_CH_NB), sr = Marshal.ReadInt32(par, Ff.PAR_SAMPLE_RATE);
                if (fmt0 != -1 || nch != 6 || sr != Rate) throw new Ac3Exception("struttura AVCodecParameters inattesa (format " + fmt0 + ", canali " + nch + ", frequenza " + sr + ")");
                Marshal.WriteInt32(par, Ff.PAR_FORMAT, Ff.FMT_FLTP);
                Ok(Ff.avcodec_parameters_to_context(enc, par), "parametri del codificatore");
            }
            finally { Ff.avcodec_parameters_free(ref par); }
            Ok(Ff.av_opt_set_int(enc, "b", Ac3Option.Kbps * 1000L, 0), "bitrate del codificatore");
            Ok(Ff.avcodec_open2(enc, ec, IntPtr.Zero), "apertura del codificatore AC-3");
        }

        void Pump()
        {
            while (true)
            {
                int r = Ff.av_buffersink_get_frame(g.Sink, sf);
                if (r == Ff.EAGAIN || r == Ff.EOF) break;
                Ok(r, "filtro audio");
                int n = Marshal.ReadInt32(sf, Ff.FRAME_NB_SAMPLES);
                if (n < Frame) TailSamples += n;   // ultimo blocco incompleto (< 32 ms): non codificato
                else Encode(sf);
                Ff.av_frame_unref(sf);
            }
        }

        void Encode(IntPtr frame)
        {
            Ok(Ff.avcodec_send_frame(enc, frame), "codifica AC-3");
            while (true)
            {
                int r = Ff.avcodec_receive_packet(enc, opk);
                if (r == Ff.EAGAIN || r == Ff.EOF) break;
                Ok(r, "codifica AC-3");
                long pts = Marshal.ReadInt64(opk, Ff.PKT_PTS);
                int size = Marshal.ReadInt32(opk, Ff.PKT_SIZE);
                byte[] d = new byte[size]; Marshal.Copy(Marshal.ReadIntPtr(opk, Ff.PKT_DATA), d, 0, size);
                Ff.av_packet_unref(opk);
                if (pts < 0) { DroppedHead++; continue; }   // il ritardo del codificatore precede l'inizio del film
                long p90 = (long)Math.Round(pts * 15.0 / 8.0);
                outq.Add(new MuxFrame { Track = track, Pts = p90, Dts = p90, Key = true, Data = d });
                OutputFrames++;
            }
        }

        public void Dispose()
        {
            if (fr != IntPtr.Zero) Ff.av_frame_free(ref fr);
            if (sf != IntPtr.Zero) Ff.av_frame_free(ref sf);
            if (pkt != IntPtr.Zero) Ff.av_packet_free(ref pkt);
            if (opk != IntPtr.Zero) Ff.av_packet_free(ref opk);
            if (dec != IntPtr.Zero) Ff.avcodec_free_context(ref dec);
            if (enc != IntPtr.Zero) Ff.avcodec_free_context(ref enc);
            if (g != null) { g.Dispose(); g = null; }
        }
    }

    // PCM decodificato da una traccia del file riletto (posizione assoluta in campioni a 48 kHz).
    sealed class DecStream : IDisposable
    {
        IntPtr ctx, pkt, fr;
        public long Base = long.MinValue, Trimmed;
        public List<float>[] Ch = new List<float>[6];
        public string Layout = "", Fmt = "", Problem = "";
        public long Errors;
        public DecStream(string codec)
        {
            for (int i = 0; i < 6; i++) Ch[i] = new List<float>(1 << 18);
            IntPtr c = Ff.avcodec_find_decoder_by_name(codec);
            ctx = Ff.avcodec_alloc_context3(c);
            Ff.av_opt_set(ctx, "pkt_timebase", "1/48000", 0);
            int r = Ff.avcodec_open2(ctx, c, IntPtr.Zero);
            if (r < 0) throw new Ac3Exception("apertura del decodificatore " + codec + " per la verifica: " + Ff.Err(r));
            pkt = Ff.av_packet_alloc(); fr = Ff.av_frame_alloc();
        }
        public long Start { get { return Base + Trimmed; } }
        public long End { get { return Base == long.MinValue ? long.MinValue : Base + Trimmed + Ch[0].Count; } }
        public float At(int c, long abs) { long i = abs - Base - Trimmed; return i < 0 || i >= Ch[c].Count ? 0f : Ch[c][(int)i]; }
        public void Feed(long ms, byte[] d, int off, int len)
        {
            if (Base == long.MinValue) Base = ms * 48;
            if (Ff.av_new_packet(pkt, len) < 0) { Errors++; return; }
            Marshal.Copy(d, off, Marshal.ReadIntPtr(pkt, Ff.PKT_DATA), len);
            Send(pkt);
            Ff.av_packet_unref(pkt);
        }
        public void Finish() { Send(IntPtr.Zero); }
        void Send(IntPtr p)
        {
            int sr = Ff.avcodec_send_packet(ctx, p);
            if (sr < 0 && sr != Ff.EOF) { Errors++; return; }
            while (true)
            {
                int r = Ff.avcodec_receive_frame(ctx, fr);
                if (r == Ff.EAGAIN || r == Ff.EOF) break;
                if (r < 0) { Errors++; break; }
                int n = Marshal.ReadInt32(fr, Ff.FRAME_NB_SAMPLES), fmt = Marshal.ReadInt32(fr, Ff.FRAME_FORMAT);
                string lay = Ff.OptGet(ctx, "ch_layout");
                if (Layout.Length == 0) { Layout = lay; Fmt = Ff.Str(Ff.av_get_sample_fmt_name(fmt)); }
                if (lay != Layout && Problem.Length == 0) Problem = "disposizione dei canali cambiata (" + Layout + " -> " + lay + ")";
                if ((lay != "5.1(side)" && lay != "5.1") || Problem.Length > 0) { if (Problem.Length == 0) Problem = "non 5.1: " + lay; Ff.av_frame_unref(fr); continue; }
                for (int c = 0; c < 6; c++)
                {
                    IntPtr pl = Marshal.ReadIntPtr(fr, Ff.FRAME_DATA + 8 * c);
                    List<float> dst = Ch[c];
                    if (fmt == Ff.FMT_FLTP) { float[] b = new float[n]; Marshal.Copy(pl, b, 0, n); dst.AddRange(b); }
                    else if (fmt == 6) { short[] b = new short[n]; Marshal.Copy(pl, b, 0, n); for (int i = 0; i < n; i++) dst.Add(b[i] / 32768f); }
                    else if (fmt == 7) { int[] b = new int[n]; Marshal.Copy(pl, b, 0, n); for (int i = 0; i < n; i++) dst.Add((float)(b[i] / 2147483648.0)); }
                    else { if (Problem.Length == 0) Problem = "formato di campione non gestito: " + Ff.Str(Ff.av_get_sample_fmt_name(fmt)); break; }
                }
                Ff.av_frame_unref(fr);
            }
        }
        public void TrimBefore(long abs)
        {
            long n = abs - Base - Trimmed;
            if (n < 480000) return;   // a blocchi, per non spostare memoria a ogni frame
            n = Math.Min(n, Ch[0].Count);
            for (int c = 0; c < 6; c++) Ch[c].RemoveRange(0, (int)n);
            Trimmed += n;
        }
        public void Dispose()
        {
            if (fr != IntPtr.Zero) Ff.av_frame_free(ref fr);
            if (pkt != IntPtr.Zero) Ff.av_packet_free(ref pkt);
            if (ctx != IntPtr.Zero) Ff.avcodec_free_context(ref ctx);
        }
    }

    // Verifica indipendente sul file riletto: decodifica DTS (riferimento) e AC-3 (scritto) e li confronta.
    public sealed class Ac3Verifier : IDisposable
    {
        public readonly int SrcTrack, Ac3Track;
        DecStream R, A;
        const int Win = 96000, Search = 2400, Fine = 96;
        long nextT = long.MinValue, lastT = long.MinValue, accPos = long.MinValue;
        bool lagKnown; int lag0;
        public List<int> Lags = new List<int>();
        public int Skipped;
        public double[,] S = new double[6, 6];
        public double[] Rr = new double[6], Aa = new double[6], Err = new double[6];
        public long Acc;
        // controlli di blocco
        public long Blocks, BadHeader, BadCrc, BadTiming;
        public long FirstMs = long.MinValue, LastMs = long.MinValue, SrcFirstMs = long.MinValue, SrcLastMs = long.MinValue;
        public string HeaderDesc = "";
        public string Failure = "";

        public Ac3Verifier(int srcTrack, int ac3Track)
        {
            SrcTrack = srcTrack; Ac3Track = ac3Track;
            string why;
            if (!FfLib.Ensure(out why)) { Failure = why; return; }
            R = new DecStream("dca"); A = new DecStream("ac3");
        }

        public void Block(int track, long ms, byte[] d, int off, int len)
        {
            if (R == null) return;
            if (track == Ac3Track)
            {
                int acmod, lfe, kbps, fs; bool crc;
                bool ok = Ac3Frame.Parse(d, off, len, out acmod, out lfe, out kbps, out fs, out crc);
                if (HeaderDesc.Length == 0) HeaderDesc = ok ? "48 kHz, acmod " + acmod + " (3/2), LFE " + lfe + ", " + kbps + " kb/s" : "intestazione non valida";
                if (!ok || acmod != 7 || lfe != 1 || kbps != Ac3Option.Kbps) BadHeader++;
                else if (!crc) BadCrc++;
                if (LastMs != long.MinValue && (ms - LastMs < 31 || ms - LastMs > 33)) BadTiming++;
                if (FirstMs == long.MinValue) FirstMs = ms;
                LastMs = ms; Blocks++;
                A.Feed(ms, d, off, len);
            }
            else if (track == SrcTrack)
            {
                if (SrcFirstMs == long.MinValue) SrcFirstMs = ms;
                SrcLastMs = ms;
                R.Feed(ms, d, off, len);
            }
            else return;
            Process(false);
        }

        public void Finish()
        {
            if (R == null) return;
            R.Finish(); A.Finish();
            Process(true);
        }

        void Process(bool final)
        {
            if (R.Base == long.MinValue || A.Base == long.MinValue) return;
            if (nextT == long.MinValue) nextT = R.Base + 5 * 48000L;
            while (R.End >= nextT && A.End >= nextT + Search) { Checkpoint(nextT); nextT += 60 * 48000L; }
            if (final)
            {
                long t = Math.Min(R.End, A.End - Search);
                if (t - Win >= Math.Max(R.Start, A.Start + Search) && (lastT == long.MinValue || t - lastT >= 48000)) Checkpoint(t);
            }
            if (lagKnown)
            {
                if (accPos == long.MinValue) accPos = Math.Max(R.Start, A.Start - lag0);
                long end = Math.Min(R.End, A.End - lag0);
                float[] rv = new float[6], av = new float[6];
                for (; accPos < end; accPos++)
                {
                    long ap = accPos + lag0;
                    for (int c = 0; c < 6; c++) { rv[c] = R.At(c, accPos); av[c] = A.At(c, ap); }
                    for (int i = 0; i < 6; i++)
                    {
                        double x = rv[i];
                        Rr[i] += x * x; Aa[i] += (double)av[i] * av[i];
                        double e = x - av[i]; Err[i] += e * e;
                        for (int j = 0; j < 6; j++) S[i, j] += x * av[j];
                    }
                    Acc++;
                }
            }
            // conserva sempre l'ultima finestra (Win + ricerca): serve al punto di misura finale per rilevare una deriva
            long keep = Math.Min(nextT - Win, lagKnown ? accPos - Win - 2 * Search : long.MaxValue) - 4800;
            R.TrimBefore(keep);
            A.TrimBefore(keep + (lagKnown ? lag0 : 0) - Search);
        }

        void Checkpoint(long t)
        {
            lastT = t;
            long from = t - Win;
            double e = 0;
            float[] a = new float[Win];
            for (int i = 0; i < Win; i++) { float s = 0; for (int c = 0; c < 6; c++) s += R.At(c, from + i); a[i] = s; e += (double)s * s; }
            if (Math.Sqrt(e / Win) < 1e-3) { Skipped++; return; }   // tratto quasi muto: scarto non misurabile qui
            int lo = lagKnown ? lag0 - Fine : -Search, hi = lagKnown ? lag0 + Fine : Search;
            float[] b = new float[Win + (hi - lo)];
            for (int i = 0; i < b.Length; i++) { float s = 0; for (int c = 0; c < 6; c++) s += A.At(c, from + lo + i); b[i] = s; }
            int step = lagKnown ? 2 : 4;
            double best = double.MinValue; int bl = 0;
            for (int l = lo; l <= hi; l++)
            {
                double sxy = 0, syy = 0; int o = l - lo;
                for (int i = 0; i < Win; i += step) { sxy += a[i] * b[i + o]; syy += b[i + o] * b[i + o]; }
                double v = syy > 0 ? sxy / Math.Sqrt(syy) : 0;
                if (v > best) { best = v; bl = l; }
            }
            Lags.Add(bl);
            if (!lagKnown) { lagKnown = true; lag0 = bl; }
        }

        public string RefLayout { get { return R == null ? "" : R.Layout; } }
        public string RefFormat { get { return R == null ? "" : R.Fmt; } }
        public string Ac3Layout { get { return A == null ? "" : A.Layout; } }
        public string RefProblem { get { return R == null ? "" : R.Problem + (R.Errors > 0 ? " errori di decodifica: " + R.Errors : ""); } }
        public string Ac3Problem { get { return A == null ? "" : A.Problem + (A.Errors > 0 ? " errori di decodifica: " + A.Errors : ""); } }

        public void Dispose()
        {
            if (R != null) R.Dispose();
            if (A != null) A.Dispose();
        }
    }
}

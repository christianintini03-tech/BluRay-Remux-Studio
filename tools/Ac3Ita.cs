// Prova locale (solo BrsDiagnosi, non l'app): traccia italiana aggiuntiva Dolby Digital AC-3 5.1 ricavata dal DTS-HD MA
// italiano di un estratto Jellyfin GIA' VERIFICATO. Usa le DLL di FFmpeg LGPL integrate (cartella strumenti\ffmpeg),
// senza alcun programma esterno. L'estratto di partenza viene solo letto; il risultato va in una cartella nuova.
// Verifiche: tracce originali identiche (header TrackEntry e blocchi byte per byte), AC-3 a 6 canali (header + CRC),
// ordine dei canali e sincronizzazione misurati confrontando il PCM decodificato con quello del DTS-HD sorgente.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Brs
{
    static class Ac3Ita
    {
        class Blk { public int Track; public long Ts; public bool Key; public byte[] Data; }
        const int RATE = 48000, AC3_FRAME = 1536;
        static readonly List<string> rep = new List<string>();
        static int fails = 0;
        static void Line(string s) { Console.WriteLine(s); rep.Add(s); }
        static void Chk(bool ok, string what, string detail) { if (!ok) fails++; Line((ok ? "[OK] " : "[NON CONFORME] ") + what + (detail.Length > 0 ? " - " + detail : "")); }

        public static int Run(string[] args)
        {
            try { return RunCore(args); }
            catch (Exception ex)
            {
                Line("[NON CONFORME] Errore durante la prova: " + ex.Message); fails++;
                if (curOut != null && Directory.Exists(curOut)) return Finish(curOut, 1);
                Console.WriteLine(ex.ToString()); return 1;
            }
        }
        static string curOut;

        static int RunCore(string[] args)
        {
            if (args.Length < 3) { Console.WriteLine("Uso: BrsDiagnosi.exe ac3ita <cartella estratto Jellyfin verificato> <cartella di collaudo> [--kbps 640]"); return 2; }
            string inDir = Path.GetFullPath(args[1]), baseDir = Path.GetFullPath(args[2]);
            int kbps = 640;
            for (int i = 3; i + 1 < args.Length; i++) if (args[i] == "--kbps") kbps = int.Parse(args[++i]);
            string[] mkvs = Directory.GetFiles(inDir, "*.mkv");
            string ver = Path.Combine(inDir, "verifica.txt");
            if (mkvs.Length != 1 || !File.Exists(ver)) { Console.WriteLine("Serve una cartella di estratto con un solo MKV e verifica.txt."); return 2; }
            if (!File.ReadAllLines(ver, Encoding.UTF8).Any(l => l.StartsWith("ESITO: Verificato"))) { Console.WriteLine("L'estratto di partenza non e' Verificato: prova non eseguita."); return 2; }
            string outDir = Path.Combine(baseDir, "ac3ita-" + Path.GetFileName(inDir) + "-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"));
            if (Directory.Exists(outDir)) { Console.WriteLine("Cartella gia' esistente: " + outDir); return 3; }
            Directory.CreateDirectory(outDir); curOut = outDir;
            string inMkv = mkvs[0], outMkv = Path.Combine(outDir, Path.GetFileNameWithoutExtension(inMkv) + " + ita AC-3 5.1.mkv");
            byte[] inShaBefore = Sha(inMkv);

            // --- DLL integrate: impronte verificate PRIMA del caricamento (FfLib), poi identita' e licenza
            Line("PROVA TRACCIA ITALIANA AGGIUNTIVA DOLBY DIGITAL AC-3 5.1 (collaudo locale, nessuna pubblicazione)");
            Line("Data: " + DateTime.Now.ToString("s"));
            Line("Estratto di partenza (solo lettura): " + inMkv);
            Line("Risultato: " + outMkv);
            string why;
            bool loaded = FfLib.Ensure(out why);
            Chk(loaded, "DLL FFmpeg uguali a quelle verificate (SHA-256) e caricate per percorso completo", loaded ? FfLib.Dir : why);
            if (!loaded) return Finish(outDir, 1);
            string version = FfLib.Version, lic = FfLib.License;
            Line("FFmpeg (DLL integrate in " + FfLib.Dir + "): versione " + version + ", licenza libavcodec: " + lic);
            Line("  configurazione: " + FfLib.Configuration);
            Chk(version.StartsWith("n9.1-53-gc00b149001"), "Revisione delle DLL", "attesa n9.1-53-gc00b149001, letta " + version);
            Chk(lic.StartsWith("LGPL"), "Licenza delle DLL (LGPL, nessuna parte GPL o non libera)", lic);

            // --- lettura dell'estratto di partenza
            List<Blk> blocks = new List<Blk>();
            MkvReader rd = new MkvReader(inMkv, null);
            rd.OnBlock = (tr, ms, key, data, off, len) => { byte[] b = new byte[len]; Buffer.BlockCopy(data, off, b, 0, len); blocks.Add(new Blk { Track = tr, Ts = ms, Key = key, Data = b }); };
            MkvFile f1 = rd.Read();
            Chk(f1.Problems.Count == 0, "Estratto di partenza leggibile", string.Join("; ", f1.Problems.ToArray()));
            MkvTrackInfo dts = f1.Tracks.FirstOrDefault(t => t.CodecId == "A_DTS" && t.Lang == "ita");
            MkvTrackInfo vid = f1.Tracks.FirstOrDefault(t => t.Type == 1);
            if (dts == null || vid == null) { Line("Traccia DTS italiana o video assente: prova non eseguibile."); return Finish(outDir, 1); }
            Line("Traccia sorgente: n. " + dts.Number + " " + dts.CodecId + " [" + dts.Lang + "] " + dts.Channels + " canali, " + dts.SampleRate + " Hz");
            List<Blk> dtsBlocks = blocks.Where(b => b.Track == dts.Number).ToList();

            // --- decodifica DTS-HD -> PCM float -> codifica AC-3
            Pcm refPcm = null; string decFmt = "", decLayout = "", decRate = "", decProfile = "", decBits = "";
            List<long> encPts = new List<long>(); List<byte[]> encData = new List<byte[]>();
            long droppedTail = 0;
            IntPtr dcodec = Ff.avcodec_find_decoder_by_name("dca"), ecodec = Ff.avcodec_find_encoder_by_name("ac3");
            if (dcodec == IntPtr.Zero || ecodec == IntPtr.Zero) throw new InvalidOperationException("decodificatore dca o codificatore ac3 assente nelle DLL");
            IntPtr dec = Ff.avcodec_alloc_context3(dcodec), enc = IntPtr.Zero, pkt = Ff.av_packet_alloc(), fr = Ff.av_frame_alloc(), sf = Ff.av_frame_alloc(), opk = Ff.av_packet_alloc();
            FfGraph g = null;
            try
            {
                Ff.Ok(Ff.av_opt_set(dec, "pkt_timebase", "1/48000", 0), "pkt_timebase");
                Ff.Ok(Ff.avcodec_open2(dec, dcodec, IntPtr.Zero), "apertura decodificatore dca");
                Action<bool> pump = null;
                Action<IntPtr> encodeFrame = frameOrNull =>
                {
                    Ff.Ok(Ff.avcodec_send_frame(enc, frameOrNull), "send_frame ac3");
                    while (true)
                    {
                        int r = Ff.avcodec_receive_packet(enc, opk);
                        if (r == Ff.EAGAIN || r == Ff.EOF) break;
                        Ff.Ok(r, "receive_packet ac3");
                        int size = Marshal.ReadInt32(opk, Ff.PKT_SIZE);
                        byte[] d = new byte[size]; Marshal.Copy(Marshal.ReadIntPtr(opk, Ff.PKT_DATA), d, 0, size);
                        encPts.Add(Marshal.ReadInt64(opk, Ff.PKT_PTS)); encData.Add(d);
                        Ff.av_packet_unref(opk);
                    }
                };
                pump = eof =>
                {
                    while (true)
                    {
                        int r = Ff.av_buffersink_get_frame(g.Sink, sf);
                        if (r == Ff.EAGAIN || r == Ff.EOF) break;
                        Ff.Ok(r, "buffersink");
                        int n = Marshal.ReadInt32(sf, Ff.FRAME_NB_SAMPLES);
                        if (n < AC3_FRAME) { droppedTail += n; Ff.av_frame_unref(sf); continue; }   // ultimo blocco incompleto: non codificato
                        refPcm.Append(sf, 6);
                        encodeFrame(sf);
                        Ff.av_frame_unref(sf);
                    }
                };
                Action<IntPtr> receive = null;
                receive = p =>
                {
                    Ff.Ok(Ff.avcodec_send_packet(dec, p), "send_packet dca");
                    while (true)
                    {
                        int r = Ff.avcodec_receive_frame(dec, fr);
                        if (r == Ff.EAGAIN || r == Ff.EOF) break;
                        Ff.Ok(r, "receive_frame dca");
                        if (g == null)
                        {
                            decFmt = Ff.Str(Ff.av_get_sample_fmt_name(Marshal.ReadInt32(fr, Ff.FRAME_FORMAT)));
                            decLayout = Ff.OptGet(dec, "ch_layout"); decRate = Ff.OptGet(dec, "ar"); decProfile = Ff.OptGet(dec, "profile"); decBits = Ff.OptGet(dec, "bits_per_raw_sample");
                            if (decRate != "48000") throw new InvalidOperationException("frequenza DTS " + decRate + " non prevista");
                            g = new FfGraph(decFmt, decLayout, RATE, AC3_FRAME);
                            enc = Ff.avcodec_alloc_context3(ecodec);
                            Ff.Ok(Ff.av_opt_set_int(enc, "ar", RATE, 0), "enc ar");
                            Ff.Ok(Ff.av_opt_set(enc, "ch_layout", decLayout, 0), "enc ch_layout " + decLayout);
                            Ff.Ok(Ff.av_opt_set(enc, "time_base", "1/48000", 0), "enc time_base");
                            // sample_fmt non e' un AVOption: passa da AVCodecParameters.format (offset controllato sui campi vicini)
                            IntPtr par = Ff.avcodec_parameters_alloc();
                            try
                            {
                                Ff.Ok(Ff.avcodec_parameters_from_context(par, enc), "parameters_from_context");
                                int fmt0 = Marshal.ReadInt32(par, Ff.PAR_FORMAT), nch = Marshal.ReadInt32(par, Ff.PAR_CH_NB), sr = Marshal.ReadInt32(par, Ff.PAR_SAMPLE_RATE);
                                if (fmt0 != -1 || nch != 6 || sr != RATE) throw new InvalidOperationException("layout AVCodecParameters inatteso: format " + fmt0 + ", canali " + nch + ", frequenza " + sr);
                                Marshal.WriteInt32(par, Ff.PAR_FORMAT, Ff.FMT_FLTP);
                                Ff.Ok(Ff.avcodec_parameters_to_context(enc, par), "parameters_to_context");
                            }
                            finally { Ff.avcodec_parameters_free(ref par); }
                            if (Ff.OptGet(enc, "ar") != "48000") throw new InvalidOperationException("frequenza del codificatore non impostata");
                            Ff.Ok(Ff.av_opt_set_int(enc, "b", kbps * 1000L, 0), "enc bitrate");
                            Ff.Ok(Ff.avcodec_open2(enc, ecodec, IntPtr.Zero), "apertura codificatore ac3");
                            refPcm = new Pcm(6); refPcm.Start = dtsBlocks[0].Ts * 48;   // dca non ha ritardo: il primo campione e' al tempo del primo blocco
                        }
                        Ff.Ok(Ff.av_buffersrc_add_frame(g.Src, fr), "buffersrc");
                        pump(false);
                    }
                };
                foreach (Blk b in dtsBlocks)
                {
                    Ff.Ok(Ff.av_new_packet(pkt, b.Data.Length), "av_new_packet");
                    if (Marshal.ReadInt32(pkt, Ff.PKT_SIZE) != b.Data.Length) throw new InvalidOperationException("layout AVPacket inatteso");
                    Marshal.Copy(b.Data, 0, Marshal.ReadIntPtr(pkt, Ff.PKT_DATA), b.Data.Length);
                    Marshal.WriteInt64(pkt, Ff.PKT_PTS, b.Ts * 48);
                    receive(pkt);
                    Ff.av_packet_unref(pkt);
                }
                receive(IntPtr.Zero);
                Ff.Ok(Ff.av_buffersrc_add_frame(g.Src, IntPtr.Zero), "buffersrc EOF");
                pump(true);
                encodeFrame(IntPtr.Zero);
            }
            finally
            {
                Ff.av_frame_free(ref fr); Ff.av_frame_free(ref sf); Ff.av_packet_free(ref pkt); Ff.av_packet_free(ref opk);
                Ff.avcodec_free_context(ref dec); if (enc != IntPtr.Zero) Ff.avcodec_free_context(ref enc);
                if (g != null) g.Dispose();
            }
            Line("Decodifica DTS-HD (decodificatore dca): formato " + decFmt + ", canali " + decLayout + ", " + decRate + " Hz, profilo " + decProfile + ", risoluzione " + decBits + " bit, " + refPcm.Count + " campioni da " + PathUtilMs(refPcm.Start) + " (non codificati in coda: " + droppedTail + " campioni)");
            // nel sorgente di questa revisione (dca_xll.c) solo il percorso XLL (senza perdita) imposta i profili 60/61/62 e i formati s16p (16 bit) / s32p (20-24 bit)
            Chk((decProfile == "60" || decProfile == "61" || decProfile == "62") && (decFmt == "s16p" || decFmt == "s32p"), "DTS-HD Master Audio decodificato senza perdita (estensione XLL, profilo 60-62)", "profilo " + decProfile + ", formato " + decFmt + ", " + decBits + " bit");
            Chk(decLayout == "5.1(side)" || decLayout == "5.1", "Sorgente a 6 canali", decLayout);

            // --- blocchi AC-3: tempo = PTS del codificatore (che sottrae il suo ritardo iniziale), in ms
            List<Blk> ac3 = new List<Blk>();
            long droppedHead = 0;
            for (int i = 0; i < encData.Count; i++)
            {
                long pts = encPts[i];
                if (pts < 0) { droppedHead++; continue; }   // il primo blocco precede l'inizio del file (ritardo del codificatore)
                ac3.Add(new Blk { Track = f1.Tracks.Max(t => t.Number) + 1, Ts = (long)Math.Round(pts / 48.0, MidpointRounding.AwayFromZero), Key = true, Data = encData[i] });
            }
            bool grid = true; for (int i = 1; i < encPts.Count; i++) if (encPts[i] - encPts[i - 1] != AC3_FRAME) grid = false;
            Line("Codifica AC-3 (codificatore ac3, " + kbps + " kb/s): " + encData.Count + " blocchi, PTS del primo " + encPts.FirstOrDefault() + " campioni; blocchi prima dell'inizio del file non scritti: " + droppedHead);
            Chk(grid, "PTS AC-3 contigui (1536 campioni = 32 ms)", "");

            // --- nuovo MKV: TrackEntry originali byte per byte + nuova traccia; blocchi originali copiati invariati
            int ac3No = f1.Tracks.Max(t => t.Number) + 1;
            MkvTrackHeader h = new MkvTrackHeader { Number = ac3No, Type = 2, CodecId = "A_AC3", Lang = "ita", Name = "Italiano - Dolby Digital 5.1 (convertita da DTS-HD MA)", SampleRate = RATE, Channels = 6, Default = false };
            List<Blk> merged = new List<Blk>(blocks.Count + ac3.Count);
            int ai = 0;
            foreach (Blk b in blocks) { while (ai < ac3.Count && ac3[ai].Ts <= b.Ts) merged.Add(ac3[ai++]); merged.Add(b); }
            while (ai < ac3.Count) merged.Add(ac3[ai++]);
            using (MkvWriter w = new MkvWriter(outMkv))
            {
                h.Uid = w.NewUid(); w.VideoTrack = vid.Number;
                w.Begin("estratto di collaudo + traccia italiana AC-3", new List<MkvTrackHeader> { h }, f1.ChaptersMs.Select(x => x / 1000.0).ToList(), f1.RawTrackEntries);
                foreach (Blk b in merged) w.Write(b.Track, b.Ts, b.Key, b.Data, b.Track == ac3No ? 32 : 0);
                w.Finish(f1.DurationMs);
            }

            // --- verifica del nuovo MKV
            Line("");
            Line("VERIFICHE SUL FILE PRODOTTO");
            List<Blk> got = new List<Blk>();
            MkvReader rd2 = new MkvReader(outMkv, null);
            rd2.OnBlock = (tr, ms, key, data, off, len) => { byte[] b = new byte[len]; Buffer.BlockCopy(data, off, b, 0, len); got.Add(new Blk { Track = tr, Ts = ms, Key = key, Data = b }); };
            MkvFile f2 = rd2.Read();
            Chk(f2.Problems.Count == 0, "Struttura MKV (EBML, cluster, cue)", string.Join("; ", f2.Problems.ToArray()));
            Chk(f2.Tracks.Count == f1.Tracks.Count + 1, "Numero di tracce", f1.Tracks.Count + " originali + 1 aggiunta = " + f2.Tracks.Count);
            for (int i = 0; i < f1.RawTrackEntries.Count; i++)
                Chk(i < f2.RawTrackEntries.Count && f2.RawTrackEntries[i].SequenceEqual(f1.RawTrackEntries[i]), "Header della traccia " + f1.Tracks[i].Number + " (" + f1.Tracks[i].CodecId + " [" + f1.Tracks[i].Lang + "]) identico byte per byte", "");
            foreach (MkvTrackInfo t in f1.Tracks)
            {
                string a = SeqHash(blocks, t.Number), b = SeqHash(got, t.Number);
                Chk(a == b, "Traccia " + t.Number + " " + t.CodecId + " [" + t.Lang + "]: blocchi, tempi e flag identici all'estratto verificato", blocks.Count(x => x.Track == t.Number) + " blocchi, impronta " + a.Substring(0, 16));
            }
            Chk(f2.ChaptersMs.SequenceEqual(f1.ChaptersMs), "Capitoli", f1.ChaptersMs.Count + " capitoli");
            MkvTrackInfo na = f2.Track(ac3No);
            Chk(na != null && na.CodecId == "A_AC3" && na.Lang == "ita" && na.Channels == 6 && (int)na.SampleRate == RATE && na.Name.Length > 0, "Traccia aggiunta selezionabile: A_AC3, lingua ita, 6 canali, 48 kHz, con nome", na == null ? "assente" : na.CodecId + " [" + na.Lang + "] \"" + na.Name + "\" " + na.Channels + " canali, default " + (na.Default ? 1 : 0));
            Chk(na != null && !na.Default && dts.Default == f2.Track(dts.Number).Default, "Flag predefinita invariata (DTS italiano resta com'era; AC-3 non predefinita, scelta dal lettore)", "DTS default " + (dts.Default ? 1 : 0));

            List<Blk> a3 = got.Where(x => x.Track == ac3No).ToList();
            int badSync = 0, badCrc = 0, badHdr = 0; string hdrs = "";
            foreach (Blk b in a3)
            {
                byte[] d = b.Data;
                if (d.Length < 8 || d[0] != 0x0B || d[1] != 0x77) { badSync++; continue; }
                int fscod = d[4] >> 6, frmsizecod = d[4] & 0x3F, bsid = d[5] >> 3, acmod = d[6] >> 5;
                int bitpos = 3; // dopo acmod
                if ((acmod & 1) != 0 && acmod != 1) bitpos += 2;   // cmixlev
                if ((acmod & 4) != 0) bitpos += 2;                // surmixlev
                if (acmod == 2) bitpos += 2;                      // dsurmod
                int lfeon = (d[6] >> (7 - bitpos)) & 1;
                int words = Ac3FrameWords(fscod, frmsizecod);
                string hh = "fscod " + fscod + ", " + Ac3Kbps(frmsizecod) + " kb/s, bsid " + bsid + ", acmod " + acmod + ", lfeon " + lfeon;
                if (hdrs.Length == 0) hdrs = hh;
                if (fscod != 0 || acmod != 7 || lfeon != 1 || bsid > 8 || words * 2 != d.Length || Ac3Kbps(frmsizecod) != kbps) badHdr++;
                if (Crc16(d, 2, d.Length - 2) != 0) badCrc++;
            }
            Chk(a3.Count > 0 && badSync == 0, "Sync AC-3 0x0B77 in ogni blocco", a3.Count + " blocchi");
            Chk(badHdr == 0, "Header AC-3: 48 kHz, 3/2 canali + LFE (acmod 7, lfeon 1), " + kbps + " kb/s, dimensione coerente", hdrs + (badHdr > 0 ? "; difformi: " + badHdr : ""));
            Chk(badCrc == 0, "CRC AC-3 di ogni blocco", badCrc + " errati");
            bool contig = true; for (int i = 1; i < a3.Count; i++) if (Math.Abs(a3[i].Ts - a3[i - 1].Ts - 32) > 1) contig = false;
            Chk(contig, "Tempi AC-3 contigui (32 ms +/- 1 per l'arrotondamento al ms)", "da " + (a3.Count > 0 ? a3[0].Ts : -1) + " ms a " + (a3.Count > 0 ? a3[a3.Count - 1].Ts + 32 : -1) + " ms; DTS da " + dtsBlocks[0].Ts + " a " + dtsBlocks[dtsBlocks.Count - 1].Ts + " ms");

            // --- decodifica dell'AC-3 scritto e confronto col PCM del DTS-HD
            string acLayout; Pcm decPcm = DecodeAc3(a3, out acLayout);
            Chk(acLayout == decLayout, "Disposizione dei canali dell'AC-3 decodificato uguale alla sorgente", "AC-3 " + acLayout + ", DTS " + decLayout);
            string[] names = decLayout == "5.1(side)" ? new[] { "FL", "FR", "FC", "LFE", "SL", "SR" } : new[] { "FL", "FR", "FC", "LFE", "BL", "BR" };
            long mid = refPcm.Start + refPcm.Count / 2;
            int lag = BestLag(refPcm, decPcm, mid - 120000, 240000, 2400);
            int lagA = BestLag(refPcm, decPcm, refPcm.Start + 96000, 96000, 2400), lagB = BestLag(refPcm, decPcm, refPcm.Start + refPcm.Count - 192000, 96000, 2400);
            Line("Scarto di sincronizzazione misurato (correlazione, somma dei canali): centro " + Ms(lag) + ", inizio " + Ms(lagA) + ", fine " + Ms(lagB));
            Chk(Math.Abs(lag) <= 96 && Math.Abs(lagA) <= 96 && Math.Abs(lagB) <= 96, "Sincronizzazione AC-3 / DTS-HD entro 2 ms (inizio, centro, fine; nessuna deriva)", "");
            Line("Matrice di correlazione (righe: canali DTS-HD; colonne: canali AC-3); per ogni canale la finestra di 5 s in cui quel canale e' piu' forte, con lo scarto misurato:");
            double[,] m = new double[6, 6]; double[] rmsR = new double[6], rmsD = new double[6], snr = new double[6]; long[] wAt = new long[6];
            int wn = 240000;
            for (int i = 0; i < 6; i++)
            {
                double bestRms = -1; long bestAt = refPcm.Start;
                for (long s = refPcm.Start + 4800; s + wn <= refPcm.Start + refPcm.Count - 4800; s += 24000)
                {
                    double r = Rms(refPcm, i, s, wn, 0); if (r > bestRms) { bestRms = r; bestAt = s; }
                }
                wAt[i] = bestAt; rmsR[i] = bestRms; rmsD[i] = Rms(decPcm, i, bestAt, wn, lag);
                double e = 0, nse = 0; for (int k = 0; k < wn; k++) { double x = refPcm.At(i, bestAt + k), y = decPcm.At(i, bestAt + k + lag); e += x * x; nse += (x - y) * (x - y); }
                snr[i] = nse > 0 ? 10 * Math.Log10(e / nse) : 999;
                StringBuilder sb = new StringBuilder("  " + names[i].PadRight(4));
                for (int j = 0; j < 6; j++) { m[i, j] = Corr(refPcm, i, decPcm, j, bestAt, wn, lag); sb.Append(m[i, j].ToString("0.0000").PadLeft(9)); }
                sb.Append("   (finestra da " + PathUtilMs(bestAt) + ")");
                Line(sb.ToString());
            }
            for (int i = 0; i < 6; i++)
            {
                double db = 20 * Math.Log10(Math.Max(rmsR[i], 1e-12));
                if (db < -70) { Line("[NON VERIFICABILE] Canale " + names[i] + ": quasi muto in tutto l'estratto (massimo " + db.ToString("0.0") + " dBFS su 5 s), ordine non verificabile su questo canale"); fails++; continue; }
                int best = 0; for (int j = 1; j < 6; j++) if (m[i, j] > m[i, best]) best = j;
                double diff = 20 * Math.Log10(Math.Max(rmsD[i], 1e-12) / rmsR[i]);
                Chk(best == i && m[i, i] >= 0.9, "Canale " + names[i] + " nella posizione giusta", "correlazione con " + names[i] + " " + m[i, i].ToString("0.0000") + ", massima con " + names[best] + "; livello sorgente " + db.ToString("0.0") + " dBFS, differenza AC-3 " + diff.ToString("+0.00;-0.00") + " dB, rapporto segnale/errore di codifica " + snr[i].ToString("0.0") + " dB");
                Chk(Math.Abs(diff) <= 1.0, "Livello del canale " + names[i] + " entro 1 dB", diff.ToString("+0.00;-0.00") + " dB");
            }
            byte[] inShaAfter = Sha(inMkv);
            Chk(inShaAfter.SequenceEqual(inShaBefore), "Estratto di partenza non modificato (SHA-256 prima e dopo)", Hex.Of(inShaAfter));
            Line("SHA-256 del file prodotto: " + Hex.Of(Sha(outMkv)) + " (" + new FileInfo(outMkv).Length + " byte)");
            Line("");
            Line("LIMITI: prova su un estratto breve; l'AC-3 e' una CONVERSIONE con perdita (non una copia): la verifica misura canali, ordine, livelli e sincronismo, non la qualita' percepita; nessun lettore o TV ha aperto il file; la riproduzione e la selezione della traccia sui dispositivi restano da provare.");
            return Finish(outDir, fails == 0 ? 0 : 1);
        }

        static int Finish(string outDir, int code)
        {
            rep.Insert(0, "ESITO: " + (code == 0 ? "Verificato (prova AC-3 italiana)" : "NON superata (" + fails + " controlli non riusciti)"));
            File.WriteAllLines(Path.Combine(outDir, "verifica-ac3.txt"), rep.ToArray(), new UTF8Encoding(true));
            Console.WriteLine(rep[0]);
            return code;
        }

        static Pcm DecodeAc3(List<Blk> a3, out string layout)
        {
            IntPtr codec = Ff.avcodec_find_decoder_by_name("ac3");
            IntPtr ctx = Ff.avcodec_alloc_context3(codec), pkt = Ff.av_packet_alloc(), fr = Ff.av_frame_alloc(), sf = Ff.av_frame_alloc();
            Pcm p = new Pcm(6); FfGraph g = null; layout = "";
            try
            {
                Ff.Ok(Ff.av_opt_set(ctx, "pkt_timebase", "1/48000", 0), "pkt_timebase ac3");
                Ff.Ok(Ff.avcodec_open2(ctx, codec, IntPtr.Zero), "apertura decodificatore ac3");
                p.Start = a3[0].Ts * 48;
                foreach (Blk b in a3.Concat(new Blk[] { null }))
                {
                    IntPtr pp = IntPtr.Zero;
                    if (b != null) { Ff.Ok(Ff.av_new_packet(pkt, b.Data.Length), "pkt"); Marshal.Copy(b.Data, 0, Marshal.ReadIntPtr(pkt, Ff.PKT_DATA), b.Data.Length); Marshal.WriteInt64(pkt, Ff.PKT_PTS, b.Ts * 48); pp = pkt; }
                    Ff.Ok(Ff.avcodec_send_packet(ctx, pp), "send_packet ac3");
                    while (true)
                    {
                        int r = Ff.avcodec_receive_frame(ctx, fr);
                        if (r == Ff.EAGAIN || r == Ff.EOF) break;
                        Ff.Ok(r, "receive_frame ac3");
                        if (g == null) { layout = Ff.OptGet(ctx, "ch_layout"); g = new FfGraph(Ff.Str(Ff.av_get_sample_fmt_name(Marshal.ReadInt32(fr, Ff.FRAME_FORMAT))), layout, RATE, 0); }
                        Ff.Ok(Ff.av_buffersrc_add_frame(g.Src, fr), "buffersrc ac3");
                        while (Ff.av_buffersink_get_frame(g.Sink, sf) >= 0) { p.Append(sf, 6); Ff.av_frame_unref(sf); }
                    }
                    if (b != null) Ff.av_packet_unref(pkt);
                }
                if (g != null) { Ff.av_buffersrc_add_frame(g.Src, IntPtr.Zero); while (Ff.av_buffersink_get_frame(g.Sink, sf) >= 0) { p.Append(sf, 6); Ff.av_frame_unref(sf); } }
            }
            finally { Ff.av_frame_free(ref fr); Ff.av_frame_free(ref sf); Ff.av_packet_free(ref pkt); Ff.avcodec_free_context(ref ctx); if (g != null) g.Dispose(); }
            return p;
        }

        // scarto (in campioni) che massimizza la correlazione della somma dei canali: dec(t + lag) ~ ref(t)
        static int BestLag(Pcm r, Pcm d, long from, int n, int maxLag)
        {
            float[] a = new float[n], b = new float[n + 2 * maxLag];
            for (int i = 0; i < n; i++) { float s = 0; for (int c = 0; c < 6; c++) s += r.At(c, from + i); a[i] = s; }
            for (int i = 0; i < b.Length; i++) { float s = 0; for (int c = 0; c < 6; c++) s += d.At(c, from - maxLag + i); b[i] = s; }
            double best = double.MinValue; int bl = 0;
            for (int l = -maxLag; l <= maxLag; l++)
            {
                double s = 0, e = 0; int o = l + maxLag;
                for (int i = 0; i < n; i += 2) { s += a[i] * b[i + o]; e += b[i + o] * b[i + o]; }
                double v = e > 0 ? s / Math.Sqrt(e) : 0;
                if (v > best) { best = v; bl = l; }
            }
            return bl;
        }

        static double Corr(Pcm r, int i, Pcm d, int j, long from, int n, int lag)
        {
            double sab = 0, saa = 0, sbb = 0;
            for (int k = 0; k < n; k++) { double x = r.At(i, from + k), y = d.At(j, from + k + lag); sab += x * y; saa += x * x; sbb += y * y; }
            return saa > 0 && sbb > 0 ? sab / Math.Sqrt(saa * sbb) : 0;
        }

        static double Rms(Pcm p, int c, long from, int n, int lag) { double s = 0; for (int k = 0; k < n; k++) { double x = p.At(c, from + k + lag); s += x * x; } return Math.Sqrt(s / n); }

        static string SeqHash(List<Blk> l, int track)
        {
            using (SHA256 h = SHA256.Create())
            {
                foreach (Blk b in l.Where(x => x.Track == track))
                {
                    byte[] meta = BitConverter.GetBytes(b.Ts).Concat(new byte[] { (byte)(b.Key ? 1 : 0) }).Concat(BitConverter.GetBytes(b.Data.Length)).ToArray();
                    h.TransformBlock(meta, 0, meta.Length, null, 0); h.TransformBlock(b.Data, 0, b.Data.Length, null, 0);
                }
                h.TransformFinalBlock(new byte[0], 0, 0);
                return Hex.Of(h.Hash);
            }
        }

        // CRC-16 AC-3 (polinomio 0x8005, MSB first, valore iniziale 0): sui byte 2..fine di un frame valido vale 0.
        static int Crc16(byte[] d, int off, int len)
        {
            int crc = 0;
            for (int i = off; i < off + len; i++)
            {
                crc ^= d[i] << 8;
                for (int k = 0; k < 8; k++) crc = (crc & 0x8000) != 0 ? ((crc << 1) ^ 0x8005) & 0xFFFF : (crc << 1) & 0xFFFF;
            }
            return crc;
        }

        static readonly int[] Kbps = { 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320, 384, 448, 512, 576, 640 };
        static int Ac3Kbps(int frmsizecod) { return frmsizecod / 2 < Kbps.Length ? Kbps[frmsizecod / 2] : -1; }
        static int Ac3FrameWords(int fscod, int frmsizecod) { int k = Ac3Kbps(frmsizecod); return fscod == 0 && k > 0 ? k * 2 : -1; }   // 48 kHz: parole da 16 bit = 2 x kb/s

        static string Ms(int samples) { return (samples / 48.0).ToString("+0.000;-0.000") + " ms (" + samples + " campioni)"; }
        static string PathUtilMs(long samples) { return (samples / 48.0).ToString("0.000") + " ms"; }
        static byte[] Sha(string f) { using (SHA256 h = SHA256.Create()) using (FileStream s = File.OpenRead(f)) return h.ComputeHash(s); }
    }
}

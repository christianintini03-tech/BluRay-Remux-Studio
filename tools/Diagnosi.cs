// Strumento di diagnosi in SOLA LETTURA (BrsDiagnosi.exe), separato dall'app: analizza una sorgente BDMV e,
// a richiesta, legge la prima clip di un titolo per N GB con i packetizer in modalita' solo-lettura
// (nessun MKV scritto). Comando "estratto": breve estratto di collaudo senza ricodifica in una cartella NUOVA; la sorgente resta in sola lettura.
// Uso: BrsDiagnosi.exe <cartella BDMV o padre> [playlist.mpls] [GB da leggere, default 2]
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Brs;

namespace BrsDiag
{
    static class Program
    {
        static int Main(string[] args)
        {
            Console.OutputEncoding = System.Text.Encoding.UTF8;
            // DLL FFmpeg sostituite: solo da percorso esplicito (--ffmpeg-utente <cartella>), mai dal PATH
            int fu = Array.IndexOf(args, "--ffmpeg-utente");
            if (fu >= 0 && fu + 1 < args.Length) { FfLib.UserDir = args[fu + 1]; System.Collections.Generic.List<string> a2 = new System.Collections.Generic.List<string>(args); a2.RemoveRange(fu, 2); args = a2.ToArray(); }
            if (args.Length >= 1 && args[0] == "genera-dts-prova") return DtsProva.Run(args);   // DTS di prova per la suite (serve un FFmpeg completo)
            if (args.Length >= 1 && args[0] == "estratto") return Estratto(args);
            if (args.Length >= 1 && args[0] == "pgs") return Pgs(args);
            if (args.Length >= 1 && args[0] == "ac3ita") return Ac3Ita.Run(args);   // prova AC-3 su un estratto gia' esistente
            if (args.Length >= 1 && args[0] == "confronta") return Confronta.Run(args);   // confronto tra due MKV (senza/con opzione)
            if (args.Length < 1) { Console.WriteLine("Uso: BrsDiagnosi.exe <sorgente> [playlist.mpls] [GB]\n     BrsDiagnosi.exe estratto <sorgente> <playlist.mpls> <secondi> <cartella base di collaudo>"); return 2; }
            Settings s = new Settings();
            CancelFlag c = new CancelFlag();
            DateTime t0 = DateTime.Now;
            AnalysisResult a = Analyzer.Analyze(s, args[0], c, new JobState());
            Console.WriteLine("ANALISI di " + a.Path + " (" + (DateTime.Now - t0).TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture) + " s)");
            foreach (string w in a.Warnings) Console.WriteLine("  avviso: " + w);
            foreach (SourceInfo src in a.Sources)
            {
                Console.WriteLine("SORGENTE " + src.Path);
                foreach (string n in src.Notes) Console.WriteLine("  nota: " + n);
                foreach (string p in src.Problems) Console.WriteLine("  problema: " + p);
                foreach (Title t in src.Titles.OrderBy(x => x.Name))
                {
                    List<string> fl = new List<string>();
                    if (t.Flags.ProbableExtra) fl.Add("extra"); if (t.Flags.Ambiguous) fl.Add("ambiguo con " + string.Join("/", t.Flags.AmbiguousWith.ToArray()));
                    if (t.Flags.Duplicate) fl.Add("duplicato di " + t.Flags.DuplicateOf); if (t.Flags.MultiAngle) fl.Add("multi-angolo");
                    if (t.Flags.PartialClips) fl.Add("clip parziali"); if (t.Flags.MissingClips) fl.Add("clip mancanti"); if (t.Flags.Encrypted) fl.Add("protetto");
                    Console.WriteLine();
                    Console.WriteLine("TITOLO " + t.Name + "  durata " + PathUtil.Duration(t.Duration) + "  clip " + t.Clips.Count + "  capitoli " + t.Chapters.Count
                        + "  " + PathUtil.Bytes(t.Clips.Sum(x => x.Size)) + (fl.Count > 0 ? "  [" + string.Join(", ", fl.ToArray()) + "]" : ""));
                    if (t.Clips.Count <= 12) Console.WriteLine("  clip: " + string.Join(" ", t.Clips.Select(x => x.Name + (x.FullCoverage ? "" : "(parz.)")).ToArray()));
                    if (!t.Scanned && t.Duration < 600) continue;
                    foreach (TrackPlan tp in t.Tracks) Console.WriteLine("  traccia: " + tp.Describe() + (tp.Supported ? "" : "  NON SUPPORTATA: " + tp.Reason));
                    foreach (string n in t.Notes) Console.WriteLine("  nota: " + n);
                    foreach (string b in t.Blockers) Console.WriteLine("  BLOCCO: " + b);
                }
            }
            if (args.Length < 2) return 0;

            Title sel = a.Sources.SelectMany(x => x.Titles).FirstOrDefault(x => string.Equals(x.Name, args[1], StringComparison.OrdinalIgnoreCase));
            if (sel == null) { Console.WriteLine("Playlist " + args[1] + " non trovata."); return 3; }
            double gb = args.Length >= 3 ? double.Parse(args[2], CultureInfo.InvariantCulture) : 2.0;
            long bytes = (long)(gb * 1024 * 1024 * 1024);
            Console.WriteLine();
            Console.WriteLine("LETTURA ESTESA (solo lettura, nessun file scritto) di " + sel.Name + ", prima clip " + sel.Clips[0].Name + ", " + PathUtil.Bytes(bytes));
            Console.WriteLine("  STN: " + sel.StnSummary);
            try
            {
                Mpls m = Disc.ReadMpls(sel.MplsPath);
                foreach (MplsStream d in m.PlayItems[0].Stn.DV)
                    Console.WriteLine("  STN voce DV: PID 0x" + d.Pid.ToString("x4") + " codifica 0x" + d.Coding.ToString("x2") + " formato " + d.Format + " frequenza " + d.Rate + " dynamic_range " + d.DynamicRange);
                foreach (MplsStream v in m.PlayItems[0].Stn.Video)
                    Console.WriteLine("  STN video: PID 0x" + v.Pid.ToString("x4") + " codifica 0x" + v.Coding.ToString("x2") + " formato " + v.Format + " frequenza " + v.Rate + " dynamic_range " + v.DynamicRange);
            }
            catch (Exception ex) { Console.WriteLine("  STN non riletto: " + ex.Message); }
            t0 = DateTime.Now;
            ProbeResult pr = Remux.Probe(sel, bytes, c, true);
            double sec = (DateTime.Now - t0).TotalSeconds;
            Console.WriteLine("  letti " + PathUtil.Bytes(pr.BytesRead) + " in " + sec.ToString("0.0", CultureInfo.InvariantCulture) + " s ("
                + (pr.BytesRead / 1048576.0 / Math.Max(sec, 0.001)).ToString("0", CultureInfo.InvariantCulture) + " MB/s)");
            Console.WriteLine("  sezioni PSI con CRC errato: " + pr.PsiCrcErrors + "   PES non assegnati: " + pr.Unrouted + "   core AC-3 visto: " + pr.CoreSeen);
            foreach (PmtStream ps in pr.Pmt)
                Console.WriteLine("  PMT 0x" + ps.Pid.ToString("x4") + " tipo 0x" + ps.StreamType.ToString("x2") + " desc[" + string.Join(",", ps.DescriptorTags.Select(d => "0x" + d.ToString("x2")).ToArray()) + "]"
                    + (ps.Registration != "" ? " reg=" + ps.Registration : "") + (ps.Dovi.Found ? " DOVI " + ps.Dovi.Describe() : ""));
            foreach (KeyValuePair<int, PidStats> kv in pr.Stats.OrderBy(x => x.Key))
            {
                PidStats p = kv.Value;
                if (p.Pes == 0 && p.CcErrors == 0) continue;
                Console.WriteLine("  PID 0x" + kv.Key.ToString("x4") + ": pacchetti " + p.Packets + " PES " + p.Pes + " byte " + p.PesBytes + " CC-err " + p.CcErrors + " dup " + p.Duplicates
                    + " troncati " + p.TruncatedPes + " header-err " + p.BadPesHeaders + " orfani " + p.OrphanPayload + " TEI " + p.TeiErrors);
            }
            foreach (KeyValuePair<string, Packetizer> kv in pr.Packetizers)
            {
                Packetizer pk = kv.Value;
                Console.WriteLine("  packetizer " + pk.Plan.Describe() + ": pronto=" + pk.Ready + " frame=" + pk.Frames + " byte=" + pk.OutBytes + " errori=" + pk.Errors.Count + " avvisi=" + pk.Warnings.Count);
                foreach (string e in pk.Errors.Take(10)) Console.WriteLine("     errore: " + e);
                foreach (string w in pk.Warnings.Take(5)) Console.WriteLine("     avviso: " + w);
                VideoPacketizer vp = pk as VideoPacketizer;
                if (vp != null)
                {
                    Console.WriteLine("     VPS " + vp.Vps.Count + " SPS " + vp.Sps.Count + " PPS " + vp.Pps.Count + "  SPS: " + (vp.SpsInfo == null ? "n/d" : vp.SpsInfo.Width + "x" + vp.SpsInfo.Height
                        + " bit " + vp.SpsInfo.BitDepthLuma + " prim " + vp.SpsInfo.Primaries + " trc " + vp.SpsInfo.Transfer + " mat " + vp.SpsInfo.Matrix + (!string.IsNullOrEmpty(vp.SpsInfo.VuiError) ? " VUI-ERR " + vp.SpsInfo.VuiError : "")));
                    Console.WriteLine("     keyframe " + vp.KeyFrames + "  NAL RPU " + vp.RpuNals + "  AU EL " + vp.ElAus + "  AUD EL scartati " + vp.ElAudDropped + "  filler EL scartati " + vp.ElFillerDropped);
                    Console.WriteLine("     RPU visto=" + pk.Plan.HasRpu + " HDR10+=" + pk.Plan.HasHdr10Plus + " mastering=" + pk.Plan.HasMastering + " CLL=" + pk.Plan.HasCll);
                }
            }
            foreach (string p in pr.Problems) Console.WriteLine("  PROBLEMA: " + p);
            Analyzer.ApplyScan(sel, pr);
            Console.WriteLine("  blocchi dopo la lettura estesa: " + (sel.Blockers.Count == 0 ? "nessuno" : string.Join(" | ", sel.Blockers.ToArray())));
            return 0;
        }

        // Estratto di collaudo senza ricodifica: sorgente solo in lettura, uscita in una cartella NUOVA (mai sovrascritta).
        // L'estratto non viene "pubblicato" ne' certificato: esito e controlli vanno nel report accanto al file.

        // Elenco dei display set PGS (PCS) nei primi N GB della prima clip: per scegliere un estratto con sottotitoli effettivi.
        static int Pgs(string[] args)
        {
            if (args.Length < 3) { Console.WriteLine("Uso: BrsDiagnosi.exe pgs <sorgente> <playlist.mpls> [GB, default 2]"); return 2; }
            double gb = args.Length > 3 ? double.Parse(args[3], CultureInfo.InvariantCulture) : 2;
            if (gb <= 0 || gb > 8) { Console.WriteLine("GB fuori dall'intervallo (0, 8]."); return 2; }
            CancelFlag c = new CancelFlag();
            AnalysisResult a = Analyzer.Analyze(new Settings(), args[1], c, new JobState());
            Title t = a.Sources.SelectMany(x => x.Titles).FirstOrDefault(x => string.Equals(x.Name, args[2], StringComparison.OrdinalIgnoreCase));
            if (t == null) { Console.WriteLine("Playlist non trovata."); return 3; }
            List<TrackPlan> subs = t.Tracks.Where(x => x.Kind == "subtitle").ToList();
            ClipRef clip = t.Clips[0];
            long in90 = clip.In * 2;
            BdavDemuxer dm = new BdavDemuxer(clip.Path, c);
            dm.WantTable = new bool[8192];
            foreach (TrackPlan p in subs) dm.WantTable[p.Pid] = true;
            dm.MaxBytes = (long)(gb * (1L << 30));
            Dictionary<int, List<string>> ev = subs.ToDictionary(x => x.Pid, x => new List<string>());
            dm.OnPes = p =>
            {
                if (p.Length < 11 || p.Data[0] != 0x16 || p.Pts < 0) return;
                long pts = p.Pts - in90; if (pts < -(1L << 32)) pts += 1L << 33;
                int state = p.Data[10] & 0xC0, nObj = p.Length > 13 ? p.Data[13] : 0;
                ev[p.Pid].Add((pts / 90000.0).ToString("0.000", CultureInfo.InvariantCulture) + "s " + (state == 0x80 ? "inizio-epoca" : state == 0x40 ? "acquisizione" : "normale") + " ogg=" + nObj);
            };
            dm.Run();
            Console.WriteLine("Letti " + PathUtil.Bytes(dm.BytesRead) + " della clip " + clip.Name);
            foreach (TrackPlan p in subs)
            {
                List<string> l = ev[p.Pid];
                Console.WriteLine(p.Describe() + ": " + l.Count + " display set");
                foreach (string x in l.Take(60)) Console.WriteLine("   " + x);
            }
            return 0;
        }

        static int Estratto(string[] args)
        {
            if (args.Length < 5) { Console.WriteLine("Uso: BrsDiagnosi.exe estratto <sorgente> <playlist.mpls> <secondi> <cartella base di collaudo> [--inizio S] [--jellyfin]"); return 2; }
            string srcPath = args[1], mpls = args[2], baseDir = PathUtil.Full(args[4]);
            double secs = double.Parse(args[3], CultureInfo.InvariantCulture), start = 0;
            bool jelly = false, ac3 = false;
            for (int i = 5; i < args.Length; i++)
            {
                if (args[i] == "--inizio" && i + 1 < args.Length) start = double.Parse(args[++i], CultureInfo.InvariantCulture);
                else if (args[i] == "--jellyfin") jelly = true;
                else if (args[i] == "--ac3ita") ac3 = true;
                else { Console.WriteLine("Opzione sconosciuta: " + args[i]); return 2; }
            }
            if (secs < 1 || secs > 60) { Console.WriteLine("Durata dell'estratto fuori dall'intervallo 1-60 s."); return 2; }
            if (start < 0 || start > 900) { Console.WriteLine("Inizio fuori dall'intervallo 0-900 s (il collaudo non legge il film intero)."); return 2; }
            CancelFlag c = new CancelFlag();
            Settings s = new Settings();
            AnalysisResult a = Analyzer.Analyze(s, srcPath, c, new JobState());
            Title t = a.Sources.SelectMany(x => x.Titles).FirstOrDefault(x => string.Equals(x.Name, mpls, StringComparison.OrdinalIgnoreCase));
            if (t == null) { Console.WriteLine("Playlist non trovata: " + mpls); return 3; }
            if (PathUtil.IsInside(baseDir, PathUtil.Full(t.SourcePath)) || PathUtil.IsInside(baseDir, PathUtil.Full(srcPath))) { Console.WriteLine("La cartella di collaudo non puo' stare dentro la sorgente."); return 3; }
            if (!Directory.Exists(baseDir)) { Console.WriteLine("Cartella base inesistente: " + baseDir); return 3; }
            if (PathUtil.IsReparse(baseDir)) { Console.WriteLine("Cartella base e' un reparse point: rifiutata."); return 3; }
            if (t.Blockers.Count > 0) { Console.WriteLine("Titolo bloccato all'analisi:\n  " + string.Join("\n  ", t.Blockers.ToArray())); return 4; }

            Console.WriteLine("Lettura parametri (prima clip)...");
            ProbeResult pr = Remux.Probe(t, Remux.ProbeBytesJob, c);
            int before = t.Blockers.Count;
            Analyzer.ApplyScan(t, pr);
            if (t.Blockers.Count > before) { Console.WriteLine("Titolo bloccato:\n  " + string.Join("\n  ", t.Blockers.ToArray())); return 4; }

            string planText = "";
            Title src = t;
            if (jelly)
            {
                List<string> cb = new List<string>();
                string defA;
                List<string> keys = Compat.DefaultSelection(t, out defA);
                t = Compat.Build(t, keys, defA, cb);
                planText = Compat.PlanText(src, t, cb);
                Console.WriteLine(planText);
                if (cb.Count > 0) return 4;
            }

            Console.WriteLine("Pianificazione del taglio su keyframe: inizio " + start + " s, durata " + secs + " s...");
            Remux.ExcerptPlan plan = Remux.PlanExcerpt(t, start, secs, c);
            if (plan.Error.Length > 0) { Console.WriteLine("Estratto non eseguibile: " + plan.Error); return 5; }
            Title et = Remux.ExcerptTitle(t, plan);
            et.Ac3SourceKey = "";
            if (ac3)
            {
                string why; TrackPlan a3 = Ac3Option.Source(et, out why);
                if (a3 == null || !FfLib.Ensure(out why)) { Console.WriteLine("Traccia AC-3 italiana di compatibilita' non disponibile: " + why); return 4; }
                et.Ac3SourceKey = a3.Key;
                if (jelly) { planText = Compat.PlanText(src, et, new List<string>()); }
                Console.WriteLine("Traccia AC-3 italiana di compatibilita' da " + a3.Describe() + " (FFmpeg " + FfLib.Version + ", " + FfLib.Dir + ")");
            }
            string span = "da " + (plan.StartPts / 90000.0).ToString("0.000", CultureInfo.InvariantCulture) + " s della clip, durata " + (plan.CutPts / 90000.0).ToString("0.000", CultureInfo.InvariantCulture) + " s";
            Console.WriteLine("  estratto " + span + ", " + plan.VideoPts.Count + " access unit video, " + plan.BytesScanned + " byte della clip letti in sequenza fino al taglio");

            string tag = Path.GetFileNameWithoutExtension(mpls) + (start > 0 ? "-da" + ((int)start) + "s" : "") + (jelly ? "-jellyfin" : "") + (ac3 ? "-ac3ita" : "");
            string dir = Path.Combine(baseDir, "estratto-" + tag + "-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"));
            if (Directory.Exists(dir) || File.Exists(dir)) { Console.WriteLine("La cartella " + dir + " esiste gia': nessuna sovrascrittura."); return 6; }
            Directory.CreateDirectory(dir);
            string outFile = Path.Combine(dir, "estratto-" + tag + ".mkv");
            Console.WriteLine("Remux dell'estratto in " + outFile);
            DateTime t0 = DateTime.Now;
            RemuxResult rr = Remux.Run(et, pr, outFile, c, new JobState(), plan);
            double remuxSec = (DateTime.Now - t0).TotalSeconds;
            List<string> rep = new List<string>();
            rep.Add("BluRay Remux Studio - versione autonoma - ESTRATTO DI COLLAUDO (non un remux completo, non certificato)" + (jelly ? " - MODALITA' COMPATIBILITA' JELLYFIN" : " - MODALITA' ARCHIVIO"));
            rep.Add("Data: " + DateTime.Now.ToString("dd/MM/yyyy HH:mm:ss"));
            rep.Add("Sorgente (sola lettura): " + src.SourcePath + "  playlist " + src.Name + "  clip " + src.Clips[0].Name + ".m2ts");
            rep.Add("Taglio senza ricodifica: " + span + " (inizio sul primo IRAP con PTS >= " + start + " s, fine prima del primo IRAP dopo " + secs + " s), " + plan.VideoPts.Count + " access unit video; " + plan.BytesScanned + " byte della clip letti in sequenza fino al taglio; audio da un frame con sync e PTS nell'intervallo; sottotitoli per display set (PCS) nell'intervallo" + (start > 0 ? ", il primo da inizio epoca o punto di acquisizione" : ""));
            rep.Add("File: " + outFile);
            rep.Add("Remux: " + remuxSec.ToString("0.0", CultureInfo.InvariantCulture) + " s, " + rr.Blocks + " blocchi, " + rr.Clusters + " cluster, " + PathUtil.Bytes(rr.OutputBytes));
            foreach (TrackRun tr in rr.Tracks) rep.Add("Traccia " + tr.Number + ": " + tr.Header.CodecId + " - " + tr.Plan.Describe() + (tr.IsVideo ? " - " + Analyzer.Features(tr.Plan) : ""));
            if (rr.Ac3 != null) rep.Add("Traccia " + rr.Ac3.Number + ": " + rr.Ac3.Header.CodecId + " - \"" + rr.Ac3.Header.Name + "\" [ita], non predefinita, convertita dalla traccia " + rr.Ac3.Source.Number + " (FFmpeg LGPL " + FfLib.Version + ")");
            foreach (string w in rr.Warnings.Distinct()) rep.Add("Avviso: " + w);
            string status;
            List<Check> checks = new List<Check>();
            if (!rr.Ok)
            {
                status = "Errore";
                foreach (string e in rr.Errors.Distinct()) rep.Add("ERRORE: " + e);
            }
            else
            {
                Dictionary<int, OutputTrackDigest> od = new Dictionary<int, OutputTrackDigest>();
                Dictionary<int, bool> hevc = rr.Tracks.Where(x => x.IsVideo).ToDictionary(x => x.Number, x => x.Hevc);
                Ac3Verifier av = rr.Ac3 != null ? new Ac3Verifier(rr.Ac3.Source.Number, rr.Ac3.Number) : null;
                MkvFile mf = Verify.ReadOutput(outFile, od, hevc, c, new JobState(), rr.OutputBytes, av);
                checks = Verify.Compare(et, rr, mf, od, av);
                if (av != null) av.Dispose();
                status = Verify.Overall(checks);
                rep.Add("SHA-256 del file: " + mf.Sha256 + "  (" + mf.FileBytes + " byte)");
            }
            rep.Insert(1, "ESITO: " + status + (status == "Verificato" ? "" : "  -> l'MKV NON e' certificato come conforme"));
            rep.Add("");
            rep.Add("CONTROLLI (" + checks.Count + "):");
            foreach (Check k in checks)
                rep.Add("[" + (k.Status == CheckStatus.OK ? "OK" : k.Status == CheckStatus.NonConforme ? "NON CONFORME" : "NON VERIFICABILE") + "] " + k.Area + " / " + k.Item + "\n      atteso: " + k.Expected + "\n      trovato: " + k.Actual + (k.Note.Length > 0 ? "\n      nota: " + k.Note : ""));
            TrackPlan vt = et.Tracks.FirstOrDefault(x => x.Kind == "video");
            if (vt != null && vt.Dovi.Derived)
            {
                rep.Add("");
                rep.Add("CONFIGURAZIONE DOLBY VISION RICAVATA (Ricavato, non verificabile): " + vt.Dovi.Describe());
                foreach (string b in vt.Dovi.Basis) rep.Add("  - " + b);
            }
            rep.Add("");
            rep.Add("SOTTOTITOLI NELL'ESTRATTO (display set copiati per traccia):");
            foreach (TrackRun tr in rr.Tracks.Where(x => x.Plan.Kind == "subtitle"))
            {
                PgsPacketizer pg = tr.Pk as PgsPacketizer;
                rep.Add("  " + tr.Plan.Describe() + ": " + (pg == null ? "n/d" : pg.DisplaySets + " display set, " + pg.SetsWithObjects + " con immagini, " + pg.ForcedSets + " forzati"));
            }
            if (planText.Length > 0) { rep.Add(""); rep.Add("PIANO DELLA COPIA DI COMPATIBILITA' (mostrato prima dell'avvio):"); rep.Add(planText); rep.Add("La riproduzione diretta (Direct Play) sui TV, sull'iPhone e sul PC NON e' stata provata: richiede una prova sugli apparecchi."); }
            rep.Add("");
            rep.Add("LIMITI: estratto della sola prima clip; nessun programma di terze parti ha aperto il file; i controlli confrontano i dati letti dalla sorgente con quelli riletti dal file dal lettore integrato; il filtro del taglio agisce prima delle impronte (provano la copia identica di cio' che e' selezionato, non la completezza della selezione).");
            File.WriteAllLines(Path.Combine(dir, "verifica.txt"), rep.ToArray(), new System.Text.UTF8Encoding(false));
            foreach (string l in rep) Console.WriteLine(l);
            return status == "Verificato" ? 0 : 1;
        }
    }
}

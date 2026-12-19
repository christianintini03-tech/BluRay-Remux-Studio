// Job di remux in modalita' Archivio con il motore integrato: pre-controlli, temporaneo univoco nella
// destinazione, remux, rilettura e verifica completa, pubblicazione atomica senza sovrascrittura, report.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Brs
{
    public static class Jobs
    {
        public static string DefaultOutputName(Title t)
        {
            string disc = Path.GetFileName(t.SourcePath.TrimEnd('\\'));
            return PathUtil.SafeFileName(disc + " - " + Path.GetFileNameWithoutExtension(t.Name));
        }

        // La selezione e' sempre manuale: playlist ambigue ed extra probabili richiedono conferma esplicita.
        public static JobRequest NewRequest(Title t, string destination, string outputName, bool confirmAmbiguous, bool confirmExtra)
        {
            if (t.Flags.Ambiguous && !confirmAmbiguous) throw new InvalidOperationException("La playlist " + t.Name + " e' ambigua (simile a " + string.Join(", ", t.Flags.AmbiguousWith.ToArray()) + "): serve una conferma esplicita.");
            if (t.Flags.ProbableExtra && !confirmExtra) throw new InvalidOperationException("La playlist " + t.Name + " e' breve (probabile extra/menu): serve una conferma esplicita.");
            if (string.IsNullOrEmpty(destination)) throw new InvalidOperationException("Destinazione non impostata.");
            JobRequest r = new JobRequest();
            r.Title = t; r.Destination = PathUtil.Full(destination);
            r.OutputName = PathUtil.SafeFileName(string.IsNullOrEmpty(outputName) ? DefaultOutputName(t) : outputName);
            return r;
        }

        // Rinomina atomica nello stesso volume; File.Move fallisce se la destinazione esiste (mai sovrascrivere).
        public static string Publish(string tempFile, string destination, string baseName) { return Publish(tempFile, destination, baseName, ".mkv"); }

        // Stessa pubblicazione con estensione scelta (convertitore: .mkv o .mp4).
        public static string Publish(string tempFile, string destination, string baseName, string ext)
        {
            for (int n = 1; n <= 999; n++)
            {
                string name = n == 1 ? baseName + ext : baseName + " (" + n + ")" + ext;
                string final = Path.Combine(destination, name);
                if (File.Exists(final) || Directory.Exists(final)) continue;
                try { File.Move(tempFile, final); return final; }
                catch (IOException) { if (File.Exists(final) || Directory.Exists(final)) continue; throw; }
            }
            throw new IOException("Impossibile trovare un nome libero nella destinazione.");
        }

        // Rimuove solo la cartella temporanea creata dal job (.brs-tmp-<guid> direttamente nella destinazione).
        public static void RemoveOwnTemp(string tempDir, string destination)
        {
            if (string.IsNullOrEmpty(tempDir) || !Directory.Exists(tempDir)) return;
            if (!Regex.IsMatch(Path.GetFileName(tempDir), "^\\.brs-tmp-[0-9a-f]{32}$")) throw new IOException("Rifiuto di rimuovere una cartella non creata dal job: " + tempDir);
            if (!string.Equals(PathUtil.Full(Path.GetDirectoryName(tempDir)).TrimEnd('\\'), PathUtil.Full(destination).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                throw new IOException("Cartella temporanea fuori destinazione: " + tempDir);
            if (PathUtil.IsReparse(tempDir)) throw new IOException("La cartella temporanea e' diventata un reparse point: non rimossa (" + tempDir + ")");
            DeleteTree(tempDir);
        }

        static void DeleteTree(string dir)
        {
            foreach (FileSystemInfo e in new DirectoryInfo(dir).EnumerateFileSystemInfos())
            {
                if (e is DirectoryInfo)
                {
                    if ((e.Attributes & FileAttributes.ReparsePoint) != 0) Directory.Delete(e.FullName, false);
                    else DeleteTree(e.FullName);
                }
                else { if ((e.Attributes & FileAttributes.ReadOnly) != 0) e.Attributes &= ~FileAttributes.ReadOnly; e.Delete(); }
            }
            Directory.Delete(dir, false);
        }

        // Dolby Vision ricavato (descrittore DOVI assente dal disco): l'archivio non sarebbe mai "Verificato".
        public static bool HasDerivedDovi(Title t) { return t.Tracks.Any(x => x.Kind == "video" && x.Dovi.Found && x.Dovi.Derived); }

        public const string DerivedBlock = "Dolby Vision RICAVATO (descrittore DOVI assente dal disco): l'archivio non potrebbe essere certificato. Per default il job si ferma PRIMA del remux. Solo con la scelta esplicita 'copia separata NON VERIFICATA' si produce una copia contrassegnata, con report, in una sottocartella separata; non sostituisce mai l'originale.";
        public const string UnverifiedFolder = "NON VERIFICATI";

        // Conserva l'MKV non certificato SOLO se l'unico controllo non OK e' la configurazione DV ricavata.
        public static bool OnlyDerivedDoviOpen(List<Check> checks)
        {
            List<Check> open = checks.Where(k => k.Status != CheckStatus.OK).ToList();
            return open.Count > 0 && open.All(k => k.Status == CheckStatus.NonVerificabile && k.Item.StartsWith("Configurazione Dolby Vision") && k.Expected.StartsWith("Ricavato, non verificabile"));
        }

        public static string PublishUnverified(string tempFile, string destination, string baseName)
        {
            string dir = Path.Combine(destination, UnverifiedFolder);
            if (File.Exists(dir)) throw new IOException("Esiste un file chiamato " + UnverifiedFolder + " nella destinazione.");
            if (Directory.Exists(dir) && PathUtil.IsReparse(dir)) throw new IOException("La cartella " + dir + " e' un reparse point: non usata.");
            Directory.CreateDirectory(dir);
            return Publish(tempFile, dir, baseName + " [NON VERIFICATO]");
        }

        public static JobResult Run(Settings s, JobRequest req, CancelFlag c, JobState st, long freeSpaceOverride = -1)
        {
            Title t = req.Title;
            bool jelly = req.Mode == "jellyfin";
            string dest = req.Destination;
            JobResult R = new JobResult();
            R.JobId = req.Id; R.Title = t.DisplayName; R.Source = t.SourcePath; R.Playlist = t.Name;
            R.Destination = dest; R.StartedAt = DateTime.Now.ToString("s");
            if (jelly) R.Mode = "Compatibilita' Jellyfin (copia separata senza ricodifica, priorita' Direct Play; non sostituisce l'archivio)";
            else if (req.AllowUnverifiedCopy) R.Mode = "Archivio (remux senza ricodifica) - copia separata NON VERIFICATA consentita esplicitamente";
            string tempDir = null;
            bool keep = false;
            try
            {
                Tools.Phase(st, "Pre-controlli: " + t.DisplayName);
                List<string> block = new List<string>(t.Blockers);
                if (!jelly && HasDerivedDovi(t) && !req.AllowUnverifiedCopy) block.Add(DerivedBlock);
                if (!Directory.Exists(dest)) block.Add("La destinazione non esiste: " + dest);
                else if (PathUtil.IsReparse(dest)) block.Add("La destinazione e' un reparse point/junction: non usata.");
                else if (!PathUtil.CanWrite(dest)) block.Add("La destinazione non e' scrivibile con l'utente attuale (permessi o supporto in sola lettura): " + dest);
                if (PathUtil.IsInside(dest, t.SourcePath)) block.Add("La destinazione e' dentro la struttura del disco sorgente: scegliere una cartella separata.");
                if (req.AddAc3Ita) { string why; if (!FfLib.Present(out why)) block.Add("Traccia italiana Dolby Digital 5.1 di compatibilita' non disponibile: " + why + " Nessun file creato."); }
                if (block.Count == 0)
                {
                    long free = freeSpaceOverride >= 0 ? freeSpaceOverride : Disk.FreeBytes(dest);
                    long need = t.EstimatedBytes + s.SpaceMarginBytes + (req.AddAc3Ita && t.Duration > 0 ? (long)(t.Duration * Ac3Option.Kbps * 1000 / 8) : 0);
                    if (free < 0) block.Add("Spazio libero della destinazione non determinabile.");
                    else if (free < need) block.Add("Spazio insufficiente: servono circa " + PathUtil.Bytes(need) + ", disponibili " + PathUtil.Bytes(free) + ".");
                    string fsn = Disk.FileSystemName(dest);
                    if (t.EstimatedBytes > 0xFFFFFFFFL && fsn.StartsWith("FAT", StringComparison.OrdinalIgnoreCase))
                        block.Add("La destinazione e' su " + fsn + ", che non ammette file oltre 4 GB (stimati " + PathUtil.Bytes(t.EstimatedBytes) + "): usare un volume NTFS o exFAT.");
                }
                if (block.Count > 0) { R.Status = "Bloccato"; R.Reasons.AddRange(block.Distinct()); return R; }

                Tools.Phase(st, "Lettura parametri dei codec (prima clip)");
                ProbeResult pr = Remux.Probe(t, Remux.ProbeBytesJob, c);
                int before = t.Blockers.Count;
                Analyzer.ApplyScan(t, pr);
                List<string> newBlock = t.Blockers.Skip(before).Distinct().ToList();
                if (newBlock.Count > 0) { R.Status = "Bloccato"; R.Reasons.AddRange(newBlock); return R; }
                if (!jelly && HasDerivedDovi(t) && !req.AllowUnverifiedCopy) { R.Status = "Bloccato"; R.Reasons.Add(DerivedBlock); return R; }

                // titolo effettivamente elaborato: l'archivio completo, oppure la copia di compatibilita'
                Title work = t;
                if (jelly)
                {
                    List<string> cb = new List<string>();
                    string defA = req.CompatDefaultAudio ?? "";
                    List<string> keys = req.CompatKeys;
                    if (keys == null) keys = Compat.DefaultSelection(t, out defA);
                    work = Compat.Build(t, keys, defA, cb);
                    R.PlanText = Compat.PlanText(t, work, cb);
                    if (cb.Count > 0) { R.Status = "Bloccato"; R.Reasons.AddRange(cb); return R; }
                }
                else if (HasDerivedDovi(t)) R.Warnings.Add(DerivedBlock);

                // opzione esplicita: traccia italiana Dolby Digital 5.1 di compatibilita' (mai attiva per default)
                work.Ac3SourceKey = "";
                if (req.AddAc3Ita)
                {
                    string why;
                    TrackPlan a3 = Ac3Option.Source(work, out why);
                    if (a3 == null) { R.Status = "Bloccato"; R.Reasons.Add("Traccia italiana Dolby Digital 5.1 di compatibilita' non aggiungibile: " + why + ". Nessun file creato."); return R; }
                    if (!FfLib.Ensure(out why)) { R.Status = "Bloccato"; R.Reasons.Add("Traccia italiana Dolby Digital 5.1 di compatibilita' non disponibile: " + why + ". Nessun file creato."); return R; }
                    work.Ac3SourceKey = a3.Key;
                    if (jelly) R.PlanText = Compat.PlanText(t, work, new List<string>());
                    R.Mode += " + traccia italiana Dolby Digital 5.1 di compatibilita' aggiunta (AC-3 " + Ac3Option.Kbps + " kb/s, conversione con perdita da " + a3.Describe() + "; tracce originali invariate)";
                    Tools.Log(st, "FFmpeg " + FfLib.Version + " (" + FfLib.License + ") da " + FfLib.Dir);
                    if (FfLib.UsingUserDlls) { R.Warnings.Add(FfLib.UserWarning); R.Mode += " - DLL FFmpeg SOSTITUITE DALL'UTENTE"; }
                }

                tempDir = Path.Combine(dest, ".brs-tmp-" + Guid.NewGuid().ToString("N"));
                if (Directory.Exists(tempDir) || File.Exists(tempDir)) { tempDir = null; throw new IOException("Collisione sul nome temporaneo"); }
                Directory.CreateDirectory(tempDir);
                R.TempDir = tempDir;
                string outFile = Path.Combine(tempDir, "remux.mkv");

                RemuxResult rr = Remux.Run(work, pr, outFile, c, st);
                R.Warnings.AddRange(rr.Warnings.Distinct());
                foreach (TrackRun tr in rr.Tracks) R.TrackSummary.Add("Traccia " + tr.Number + ": " + tr.Header.CodecId + " - " + tr.Plan.Describe() + (tr.IsVideo ? " - " + Analyzer.Features(tr.Plan) : ""));
                if (rr.Ac3 != null) R.TrackSummary.Add("Traccia " + rr.Ac3.Number + ": " + rr.Ac3.Header.CodecId + " - \"" + rr.Ac3.Header.Name + "\" - 6 canali, 48 kHz, non predefinita (convertita dalla traccia " + rr.Ac3.Source.Number + ")");
                if (rr.Cancelled || (c != null && c.IsCancelled)) { R.Status = "Annullato"; return R; }
                if (!rr.Ok) { R.Status = "Errore"; R.Reasons.AddRange(rr.Errors.Distinct()); R.Reasons.Add("Remux non completato: nessun file pubblicato."); return R; }

                Tools.Phase(st, "Rilettura e verifica del file MKV");
                Dictionary<int, OutputTrackDigest> od = new Dictionary<int, OutputTrackDigest>();
                Dictionary<int, bool> hevc = rr.Tracks.Where(x => x.IsVideo).ToDictionary(x => x.Number, x => x.Hevc);
                MkvFile mf;
                Ac3Verifier av = rr.Ac3 != null ? new Ac3Verifier(rr.Ac3.Source.Number, rr.Ac3.Number) : null;
                try { mf = Verify.ReadOutput(outFile, od, hevc, c, st, rr.OutputBytes, av); }
                catch (OperationCancelled) { R.Status = "Annullato"; return R; }
                catch (Exception ex)
                {
                    R.Status = "Non verificabile";
                    R.Reasons.Add("Il file prodotto non e' rileggibile dal lettore di verifica: " + ex.Message);
                    return R;
                }
                R.OutputSha256 = mf.Sha256; R.OutputBytes = mf.FileBytes;
                R.Checks = Verify.Compare(work, rr, mf, od, av);
                if (av != null) av.Dispose();
                R.Status = Verify.Overall(R.Checks);
                if (R.Status == "Verificato")
                {
                    Tools.Phase(st, "Pubblicazione atomica");
                    R.FinalPath = Publish(outFile, dest, jelly ? req.OutputName + " - Jellyfin" : req.OutputName);
                    R.Published = true;
                    Tools.Log(st, "Pubblicato: " + R.FinalPath);
                }
                else if (!jelly && req.AllowUnverifiedCopy && OnlyDerivedDoviOpen(R.Checks))
                {
                    // scelta esplicita dell'utente: copia separata contrassegnata, MAI pubblicata come conforme
                    Tools.Phase(st, "Copia separata NON VERIFICATA");
                    R.UnverifiedPath = PublishUnverified(outFile, dest, req.OutputName);
                    R.Reasons.Add("Esito Non verificabile: configurazione Dolby Vision ricavata. Su scelta esplicita il file e' stato conservato come copia NON VERIFICATA in: " + R.UnverifiedPath + " (non e' un archivio certificato e non sostituisce l'originale).");
                    Tools.Log(st, "Copia NON VERIFICATA: " + R.UnverifiedPath);
                }
                else
                {
                    R.Reasons.Add("Esito " + R.Status + ": il file MKV NON e' stato pubblicato come conforme.");
                    foreach (Check k in R.Checks)
                        if (k.Status != CheckStatus.OK) R.Reasons.Add(k.Area + " - " + k.Item + ": atteso '" + k.Expected + "', trovato '" + k.Actual + "'" + (k.Note.Length > 0 ? " (" + k.Note + ")" : ""));
                    if (s.KeepRejectedTemp) { keep = true; R.KeptTemp = tempDir; R.Reasons.Add("File non pubblicato conservato per diagnosi in: " + tempDir); }
                }
            }
            catch (OperationCancelled) { R.Status = "Annullato"; }
            catch (Exception ex)
            {
                R.Status = "Errore";
                R.Reasons.Add("Errore: " + PathUtil.DescribeIo(ex));
                Tools.Log(st, "ERRORE: " + ex);
            }
            finally
            {
                if (tempDir != null && !keep)
                {
                    try { RemoveOwnTemp(tempDir, dest); } catch (Exception ex) { R.Warnings.Add("Pulizia temporaneo non riuscita: " + ex.Message); }
                }
                R.EndedAt = DateTime.Now.ToString("s");
                try { WriteReport(s, R); } catch (Exception ex) { R.Warnings.Add("Report non scritto: " + ex.Message); }
                if (R.UnverifiedPath.Length > 0 && File.Exists(R.ReportTxt))
                {
                    try { File.Copy(R.ReportTxt, Path.ChangeExtension(R.UnverifiedPath, ".report.txt"), false); } catch (Exception ex) { R.Warnings.Add("Report accanto alla copia NON VERIFICATA non scritto: " + ex.Message); }
                }
                if (st != null) { st.Phase = "Esito: " + R.Status; st.AddLog("Esito job: " + R.Status); }
            }
            return R;
        }

        static string StatusName(CheckStatus c) { return c == CheckStatus.OK ? "OK" : c == CheckStatus.NonConforme ? "NonConforme" : "NonVerificabile"; }

        public static void WriteReport(Settings s, JobResult R)
        {
            string dir = s.GetReportsDir();
            // Non troncare il suffisso univoco: due titoli lunghi non devono sovrascrivere il report usato per la verifica copia.
            string stem = DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + PathUtil.SafeFileName(R.Title);
            string suffix = "-" + R.JobId.Substring(0, 8);
            // .NET Framework puo' ancora imporre MAX_PATH. Riservare lo spazio per la cartella, l'estensione e l'ID.
            int prefixChars = Path.Combine(Path.GetFullPath(dir), "x").Length - 1;
            int maxName = Math.Min(150, 259 - prefixChars - ".json".Length);
            if (maxName <= suffix.Length) throw new PathTooLongException("Il percorso dei report e' troppo lungo: scegliere una cartella piu' corta.");
            int take = Math.Min(stem.Length, maxName - suffix.Length);
            if (take > 0 && char.IsHighSurrogate(stem[take - 1])) take--;
            string b = stem.Substring(0, take) + suffix;
            R.ReportJson = Path.Combine(dir, b + ".json");
            R.ReportTxt = Path.Combine(dir, b + ".txt");
            Dictionary<string, object> d = new Dictionary<string, object>();
            d["Applicazione"] = "BluRay Remux Studio (autonomo, motore integrato)";
            d["JobId"] = R.JobId; d["Title"] = R.Title; d["Source"] = R.Source; d["Playlist"] = R.Playlist; d["Engine"] = R.Engine;
            d["Destination"] = R.Destination; d["Mode"] = R.Mode; d["Status"] = R.Status; d["Published"] = R.Published; d["FinalPath"] = R.FinalPath;
            d["OutputSha256"] = R.OutputSha256; d["OutputBytes"] = R.OutputBytes; d["Tracks"] = R.TrackSummary;
            d["Reasons"] = R.Reasons; d["Warnings"] = R.Warnings; d["TempDir"] = R.TempDir; d["KeptTemp"] = R.KeptTemp;
            d["StartedAt"] = R.StartedAt; d["EndedAt"] = R.EndedAt; d["UnverifiedCopy"] = R.UnverifiedPath; d["Plan"] = R.PlanText;
            d["Checks"] = R.Checks.Select(k => (object)new Dictionary<string, object> { { "Area", k.Area }, { "Item", k.Item }, { "Status", StatusName(k.Status) }, { "Expected", k.Expected }, { "Actual", k.Actual }, { "Note", k.Note } }).ToList();
            UTF8Encoding enc = new UTF8Encoding(true);
            File.WriteAllText(R.ReportJson, Json.Write(d), enc);
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("BluRay Remux Studio (autonomo) - Report di verifica");
            sb.AppendLine("Data: " + R.EndedAt);
            sb.AppendLine("Sorgente: " + R.Source);
            sb.AppendLine("Titolo: " + R.Title + (R.Playlist.Length > 0 ? " (playlist " + R.Playlist + ")" : ""));
            sb.AppendLine("Motore: " + R.Engine);
            sb.AppendLine("Modalita': " + R.Mode);
            sb.AppendLine();
            sb.AppendLine("ESITO: " + R.Status);
            sb.AppendLine(R.Published ? "File pubblicato: " + R.FinalPath : (R.UnverifiedPath.Length > 0 ? "Nessun file pubblicato come conforme. Copia separata NON VERIFICATA (scelta esplicita): " + R.UnverifiedPath : "Nessun file pubblicato."));
            if (R.OutputSha256.Length > 0) sb.AppendLine("SHA-256 del file MKV: " + R.OutputSha256 + " (" + R.OutputBytes + " byte)");
            sb.AppendLine();
            if (R.PlanText.Length > 0) { sb.AppendLine("PIANO MOSTRATO PRIMA DELL'AVVIO:"); sb.AppendLine(R.PlanText); }
            if (R.TrackSummary.Count > 0) { sb.AppendLine("Tracce:"); foreach (string x in R.TrackSummary) sb.AppendLine(" - " + x); sb.AppendLine(); }
            if (R.Reasons.Count > 0) { sb.AppendLine("Motivi:"); foreach (string x in R.Reasons) sb.AppendLine(" - " + x); sb.AppendLine(); }
            if (R.Warnings.Count > 0) { sb.AppendLine("Avvisi:"); foreach (string x in R.Warnings) sb.AppendLine(" - " + x); sb.AppendLine(); }
            if (R.Checks.Count > 0)
            {
                sb.AppendLine("Controlli:");
                foreach (Check k in R.Checks)
                {
                    string tag = k.Status == CheckStatus.OK ? "[OK]              " : k.Status == CheckStatus.NonConforme ? "[NON CONFORME]    " : "[NON VERIFICABILE]";
                    sb.AppendLine(tag + " " + k.Area + " - " + k.Item + ": atteso '" + k.Expected + "', trovato '" + k.Actual + "'" + (k.Note.Length > 0 ? " (" + k.Note + ")" : ""));
                }
                sb.AppendLine();
            }
            sb.AppendLine("Legenda: Verificato = ogni dato confrontato e identico; Non verificabile = almeno un dato non dimostrabile;");
            sb.AppendLine("Non conforme = almeno un dato mancante o cambiato. Solo i file Verificati vengono pubblicati.");
            sb.AppendLine("La verifica confronta i payload sorgente con il file riletto da un lettore separato dello stesso programma:");
            sb.AppendLine("non sostituisce una validazione Matroska di terze parti e non garantisce la riproduzione diretta su ogni TV.");
            File.WriteAllText(R.ReportTxt, sb.ToString(), enc);
        }
    }
}

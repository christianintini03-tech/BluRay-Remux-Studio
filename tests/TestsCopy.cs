// Fonti sintetiche, nessun accesso al NAS e nessun film reale.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using Brs;

namespace BrsTest
{
    public static partial class Program
    {
        static JobResult SimulatedReport(string d, byte[] bytes)
        {
            JobResult r = new JobResult {
                JobId = Guid.NewGuid().ToString("N"), Title = "Fixture", OutputBytes = bytes.LongLength,
                OutputSha256 = Sha(bytes), Status = "Verificato", Published = true,
                // Questo percorso di fantasia non deve mai essere usato dal verificatore per aprire un file.
                FinalPath = Path.Combine(d, "archivio-originale-non-presente.mkv")
            };
            Jobs.WriteReport(NewSettings(d), r); return r;
        }

        static void T_CopyArchive(string name)
        {
            string d = Dir(name), root = Path.Combine(d, "disco"), dest = Path.Combine(d, "uscita");
            Directory.CreateDirectory(dest);
            Fx.Disc(root, new FxOptions { Kind = "avc", TwoClips = false }, false);
            Settings s = NewSettings(d);
            JobResult r = RunJob(s, FindTitle(Analyzer.Analyze(s, root, new CancelFlag(), new JobState()), "00001.mpls"), dest);
            Ok(r.Published, "remux sintetico verificato: " + Reasons(r));
            string copy = Path.Combine(d, "copia rinominata (è).mkv"); File.Copy(r.FinalPath, copy);
            Dictionary<string, string> before = Snapshot(d);
            foreach (string report in new string[] { r.ReportJson, r.ReportTxt })
            {
                JobState st = new JobState();
                CopyResult v = CopyCheck.Run(report, copy, null, st);
                Eq(CopyStatus.Identical, v.Status, "report del motore " + Path.GetExtension(report) + ": " + v.Message);
                Eq(100.0, st.Progress, "controllo completato");
                Ok(v.Details.Contains(Sha(File.ReadAllBytes(copy))) && v.Message.Contains("Non è un test di riproduzione"), "impronta calcolata sui byte e limiti espliciti");
            }
            Dictionary<string, string> after = Snapshot(d);
            Ok(before.Count == after.Count && before.All(kv => after.ContainsKey(kv.Key) && after[kv.Key] == kv.Value), "nessun file creato, alterato o riscritto");
        }

        static void T_CopyMismatch(string name)
        {
            string d = Dir(name), copy = Path.Combine(d, "file.mkv");
            byte[] data = new byte[] {1, 2, 3, 4};
            JobResult r = SimulatedReport(d, data);
            File.WriteAllBytes(copy, new byte[] {1, 2, 3, 5});
            CopyResult changed = CopyCheck.Run(r.ReportJson, copy, null, null);
            Eq(CopyStatus.DifferentContent, changed.Status, "un byte differente a parita' di lunghezza");
            Ok(changed.Details.Contains(r.OutputSha256) && changed.Details.Contains(Sha(File.ReadAllBytes(copy))), "entrambe le impronte nel dettaglio");
            foreach (int len in new int[] {0, 3, 5})
            {
                File.WriteAllBytes(copy, new byte[len]);
                bool touched = false;
                CopyResult v = CopyCheck.Compare(r.ReportTxt, copy, null, (done, total) => touched = true);
                Eq(CopyStatus.DifferentSize, v.Status, "lunghezza diversa " + len);
                Ok(!touched && v.Details.Contains("Byte nel report: 4; nel file selezionato: " + len), "prima controlla la dimensione senza rileggere il film");
            }
            r.OutputBytes = 88000000000L; Jobs.WriteReport(NewSettings(d), r);
            Ok(CopyCheck.Run(r.ReportJson, copy, null, null).Details.Contains("88000000000"), "dimensioni a 64 bit, non arrotondate");
        }

        static void T_CopyReportsRejected(string name)
        {
            string d = Dir(name), copy = Path.Combine(d, "sintetico.mkv"), junk = Path.Combine(d, "invalido.json");
            byte[] b = new byte[] {4, 3, 2}; File.WriteAllBytes(copy, b);
            JobResult r = SimulatedReport(d, b);
            foreach (string status in new string[] { "Annullato", "Non conforme", "Non verificabile", "Errore" })
            {
                r.Published = false; r.FinalPath = ""; r.Status = status;
                Jobs.WriteReport(NewSettings(d), r);
                Eq(CopyStatus.Unavailable, CopyCheck.Run(r.ReportJson, copy, null, null).Status, "rifiuta JSON senza uscita salvata: " + status);
                Eq(CopyStatus.Unavailable, CopyCheck.Run(r.ReportTxt, copy, null, null).Status, "rifiuta TXT senza uscita salvata: " + status);
            }
            File.WriteAllText(junk, "{not-json");
            Eq(CopyStatus.Unavailable, CopyCheck.Run(junk, copy, null, null).Status, "JSON malformato");
            File.WriteAllText(junk, "{}");
            Eq(CopyStatus.Unavailable, CopyCheck.Run(junk, copy, null, null).Status, "altro JSON");
            File.WriteAllBytes(junk, new byte[4 * 1024 * 1024 + 1]);
            Eq(CopyStatus.Unavailable, CopyCheck.Run(junk, copy, null, null).Status, "report oltre limite");
            r.Published = true; r.FinalPath = "film.mkv"; r.Status = "Verificato"; r.OutputSha256 = "0123";
            Jobs.WriteReport(NewSettings(d), r);
            foreach (string report in new string[] {r.ReportJson, r.ReportTxt})
                Eq(CopyStatus.Unavailable, CopyCheck.Run(report, copy, null, null).Status, "impronta incompleta");
            r = SimulatedReport(d, b);
            Eq(CopyStatus.Unavailable, CopyCheck.Run(r.ReportTxt, Path.Combine(d, "inesistente.mkv"), null, null).Status, "file non disponibile, non confuso con contenuto diverso");
        }

        static void T_CopyCancelProgress(string name)
        {
            string d = Dir(name), copy = Path.Combine(d, "blocchi.mkv");
            byte[] b = new byte[3 * 1024 * 1024 + 117]; new Random(11).NextBytes(b);
            File.WriteAllBytes(copy, b); JobResult r = SimulatedReport(d, b);
            long prior = 0; int calls = 0;
            CopyResult full = CopyCheck.Compare(r.ReportJson, copy, null, (n,total) => {
                Ok(n > prior && n - prior <= 1024*1024 && total == b.LongLength, "avanzamento monotono a blocchi");
                prior = n; calls++;
            });
            Ok(full.Status == CopyStatus.Identical && calls > 2 && prior == b.Length, "include il blocco finale parziale");
            CancelFlag c = new CancelFlag(); long last = 0;
            CopyResult stopped = CopyCheck.Compare(r.ReportTxt, copy, c, (n,total) => { last = n; c.Cancel(); });
            Ok(last > 0 && last < b.Length && stopped.Status == CopyStatus.Cancelled && stopped.ExitCode == 3 && stopped.Details.Length == 0, "annullamento durante la lettura, nessuna impronta parziale");
            Eq(CopyStatus.Cancelled, CopyCheck.Run(r.ReportJson, copy, c, null).Status, "richiesta gia' annullata");
        }

        static void T_CopyFromUi(string name)
        {
            string d = Dir(name), root = Path.Combine(d, "disco"), dest = Path.Combine(d, "uscita"), fail = null;
            Directory.CreateDirectory(dest); Fx.Disc(root, new FxOptions { Kind = "p7", NoDovi = true }, false);
            JobResult job = null; CopyResult check = null; bool warned = false, didCancelPick = false, cancelEnabled = false;
            using (MainForm f = new MainForm(NewSettings(d), Path.Combine(d, "settings.json")))
            using (System.Windows.Forms.Timer guard = new System.Windows.Forms.Timer { Interval = 60000 })
            {
                f.SilentMessages = new List<string>(); f.SilentAnswer = q => true;
                f.WorkCompleted += kind =>
                {
                    try
                    {
                        if (kind == "analisi")
                        {
                            Ok(f.SelectTitleByName("00001.mpls"), "playlist sintetica");
                            f.TxtDest.Text = dest; f.ChkUnverified.Checked = true;
                            f.BtnStart.PerformClick(); Ok(f.IsBusy, "avvio dal pulsante");
                        }
                        else if (kind == "job")
                        {
                            job = f.LastResult;
                            Ok(!job.Published && File.Exists(job.UnverifiedPath), "uscita separata effettivamente creata");
                            warned = f.StatusText.Contains("NON VERIFICATA salvata in: " + job.UnverifiedPath) &&
                                f.SilentMessages.Any(m => m.StartsWith("AVVISO:") && m.Contains(job.UnverifiedPath) && !m.Contains("Nessun file pubblicato."));
                            string renamed = Path.Combine(d, "copia con nome diverso.mkv"); File.Copy(job.UnverifiedPath, renamed);
                            // Il TXT storico conservato accanto alla copia non verificata deve bastare.
                            f.PickCopyFiles = () => new string[] {Path.ChangeExtension(job.UnverifiedPath, ".report.txt"), renamed};
                            f.BtnVerifyCopy.PerformClick();
                            cancelEnabled = f.IsBusy && f.BtnCancel.Enabled && !f.BtnVerifyCopy.Enabled;
                        }
                        else if (kind == "verifica-copia")
                        {
                            check = f.LastCopyCheck;
                            Ok(object.ReferenceEquals(job, f.LastResult) && f.BtnReport.Enabled && !f.BtnCancel.Enabled, "il confronto non rimpiazza l'esito del remux");
                            f.Close();
                        }
                    }
                    catch (Exception ex) { fail = ex.ToString(); f.Close(); }
                };
                guard.Tick += delegate { fail = "timeout UI"; f.Close(); };
                f.Shown += delegate {
                    guard.Start();
                    f.PickCopyFiles = () => null; f.BtnVerifyCopy.PerformClick();
                    didCancelPick = !f.IsBusy && f.LastCopyCheck == null;
                    f.TxtSource.Text = root; f.BtnAnalyze.PerformClick();
                };
                Application.Run(f); guard.Stop();
            }
            Ok(fail == null, fail ?? "");
            Ok(warned && didCancelPick && cancelEnabled && check != null && check.Status == CopyStatus.Identical && check.Message.Contains("resta NON VERIFICATO"), "esito della copia distinto dalla certificazione del Dolby Vision e dalla riproduzione");
        }

        static void T_CopyExe(string name)
        {
            string d = Dir(name), e = Path.Combine(BuildDir, "BluRayRemuxStudio.exe"), copy = Path.Combine(d, "copia in rete simulata.mkv");
            byte[] b = new byte[] {1,2,3}; File.WriteAllBytes(copy, b); JobResult r = SimulatedReport(d,b);
            string ok = RunChild(e, new[] {"--verifica-copia",r.ReportTxt,copy}, 60000);
            Ok(ok.Contains("Copia identica") && ok.Contains("exit=0"), "exe: file identico: " + ok);
            b[1]++; File.WriteAllBytes(copy,b);
            string mismatch = RunChild(e, new[] {"--verifica-copia",r.ReportJson,copy}, 60000);
            Ok(mismatch.Contains("Stessa dimensione") && mismatch.Contains("exit=1"), "exe: contenuto diverso: " + mismatch);
            string miss = RunChild(e, new[] {"--verifica-copia",r.ReportJson,Path.Combine(d,"manca.mkv")}, 60000);
            Ok(miss.Contains("Verifica non completata") && miss.Contains("exit=2"), "exe: non verificabile: " + miss);
            string usage = RunChild(e, new[] {"--verifica-copia"}, 60000);
            Ok(usage.Contains("Uso:") && usage.Contains("exit=2"), "exe: parametri mancanti");
        }

        static void T_CopyReportName(string name)
        {
            string d = Dir(name); Settings s = NewSettings(d);
            JobResult x = SimulatedReport(d, new byte[] {1}); x.Title = new string('A', 180);
            string id1 = x.JobId.Substring(0,8); Jobs.WriteReport(s,x); string p1 = x.ReportJson;
            x.JobId = Guid.NewGuid().ToString("N"); string id2 = x.JobId.Substring(0,8); Jobs.WriteReport(s,x);
            Ok(p1 != x.ReportJson && Path.GetFileNameWithoutExtension(p1).EndsWith(id1) &&
                Path.GetFileNameWithoutExtension(x.ReportJson).EndsWith(id2) && File.Exists(p1), "i titoli lunghi conservano il suffisso univoco e i due report separati");
        }
    }
}
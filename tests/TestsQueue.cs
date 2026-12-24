// Test della coda di conversione. Solo dischi e file sintetici; il motore e' quello vero (nessuna simulazione degli esiti),
// salvo i ritardi e i guasti provocati apposta. Il test di crash uccide davvero un processo a meta' scrittura.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Brs;

namespace BrsTest
{
    public static partial class Program
    {
        static List<KeyValuePair<string, Action<string>>> QueueTests()
        {
            return new List<KeyValuePair<string, Action<string>>>
            {
                Kv("coda-due-riusciti-uno-fallito-successivo", T_QSequence),
                Kv("coda-eccezione-del-motore", T_QThrow),
                Kv("coda-hevc-pes-ed-eos", T_QHevcPes),
                Kv("coda-film-principale-dimostrato", T_QMain),
                Kv("coda-ambigua-saltata-poi-scelta", T_QAmbiguous),
                Kv("coda-spazio-insufficiente", T_QSpace),
                Kv("coda-disco-pieno-in-scrittura", T_QDiskFull),
                Kv("coda-duplicati-e-sovrascritture", T_QDuplicates),
                Kv("coda-annulla-e-riprendi", T_QCancelResume),
                Kv("coda-pausa-dopo-job-corrente", T_QPause),
                Kv("coda-crash-processo-ucciso", T_QCrash),
                Kv("coda-prove-mancanti-mai-successo", T_QProof),
                Kv("coda-salvataggio-atomico-e-blocco", T_QStore),
                Kv("coda-import-export", T_QFormats),
                Kv("coda-ricerca-ricorsiva", T_QScan),
                Kv("coda-cifrata-iso-mancante", T_QRefused),
                Kv("coda-dv-ricavato-solo-non-verificati", T_QDerived),
                Kv("coda-jellyfin-tracce-e-ac3", T_QTracks),
                Kv("coda-file-video-ed-esclusioni", T_QFiles),
                Kv("coda-destinazione-unc", T_QUnc),
                Kv("coda-finestra", T_QUi),
                Kv("coda-exe-riprende-da-solo", T_QExe),
            };
        }

        // Motore vero con contatore di concorrenza e punto d'innesto prima/dopo ogni job.
        class SpyEngine : BuiltInEngine
        {
            public int Now, Max, Runs; public Action<string> Before, After;
            void In(string s) { int n = Interlocked.Increment(ref Now); if (n > Max) Max = n; Interlocked.Increment(ref Runs); if (Before != null) Before(s); }
            void Out(string s) { if (After != null) After(s); Interlocked.Decrement(ref Now); }
            public override JobResult RunDisc(Settings s, JobRequest r, CancelFlag c, JobState st) { try { In(r.Title.SourcePath); return base.RunDisc(s, r, c, st); } finally { Out(r.Title.SourcePath); } }
            public override ConvResult RunFile(Settings s, ConvRequest r, CancelFlag c, JobState st) { try { In(r.Source); return base.RunFile(s, r, c, st); } finally { Out(r.Source); } }
        }

        class Q : IDisposable
        {
            public string Dir, Dest; public Settings S; public QueueStore Store; public QueueRunner Run; public SpyEngine Eng = new SpyEngine();
            public Q(string dir)
            {
                Dir = dir; Dest = Path.Combine(dir, "uscita"); Directory.CreateDirectory(Dest);
                S = NewSettings(dir); Open();
            }
            public void Open() { Store = new QueueStore(Path.Combine(Dir, "config", "coda.json")); Run = new QueueRunner(Store, S, Eng); Run.FreeBytes = x => 1L << 50; }
            public void Reopen() { Store.Dispose(); Open(); }
            public string Disc(string name, FxOptions o, bool extras = false) { string r = Path.Combine(Dir, "sorgenti", name); Fx.Disc(r, o, extras); return r; }
            public string Add(string source, string profile = QProfiles.Archive, string kind = QueueJob.Disc)
            {
                List<string> skip = new List<string>();
                int n = Store.Add(new[] { new QueueJob { Kind = kind, Source = source, Destination = Dest, Profile = profile } }, skip);
                Eq(1, n, "job aggiunto: " + string.Join(";", skip.ToArray()));
                return Store.Snapshot().Last().Id;
            }
            public void Go() { Run.Start(); Ok(Run.Wait(120000), "la coda deve finire entro 2 minuti"); }
            public QueueJob J(string id) { return Store.Get(id); }
            public void Is(string id, QState s, string contains = null)
            {
                QueueJob j = J(id);
                Ok(j.State == s, j.DisplaySource + ": stato atteso " + s + ", trovato " + j.State + " (" + j.Message + ") " + Run.LastStop);
                if (contains != null) Ok(j.Message.IndexOf(contains, StringComparison.OrdinalIgnoreCase) >= 0, j.DisplaySource + ": messaggio con '" + contains + "', trovato: " + j.Message);
            }
            public void NoTemp() { Eq(0, Directory.GetDirectories(Dest, ".brs-tmp-*").Length, "nessun temporaneo rimasto"); }
            public void Dispose() { Run.Cancel(); Run.Wait(20000); Store.Dispose(); }
        }

        static FxOptions Small() { return new FxOptions { Kind = "avc", TwoClips = false }; }
        static FxOptions Broken() { return new FxOptions { Kind = "p7", SkipLastEl = true }; }   // difetto scoperto solo durante il remux

        static void T_QSequence(string name)
        {
            using (Q q = new Q(Dir(name)))
            {
                string a = q.Disc("Film A", new FxOptions { Kind = "p7" }), b = q.Disc("Film B è", Small()), c = q.Disc("Film rotto", Broken()), d = q.Disc("Film D", new FxOptions { Kind = "p8" });
                Dictionary<string, string> before = Snapshot(Path.Combine(q.Dir, "sorgenti"));
                string[] id = { q.Add(a), q.Add(b), q.Add(c), q.Add(d) };
                q.Go();
                q.Is(id[0], QState.Completo, "Verificato e pubblicato"); q.Is(id[1], QState.Completo); q.Is(id[2], QState.Errore, "non accoppiate"); q.Is(id[3], QState.Completo);
                Eq(1, q.Eng.Max, "mai piu' di un job alla volta"); Eq(4, q.Eng.Runs, "ogni job eseguito una volta");
                Eq("Coda terminata.", q.Run.LastStop, "motivo di fine");
                Eq(3, Directory.GetFiles(q.Dest, "*.mkv").Length, "tre MKV pubblicati"); q.NoTemp();
                foreach (string i in id)
                {
                    QueueJob j = q.J(i);
                    Ok(File.Exists(j.LogPath) && File.ReadAllText(j.LogPath).Contains("Job della coda"), "log individuale: " + j.LogPath);
                    Ok(File.Exists(j.ReportTxt) && File.Exists(j.ReportJson), "report individuale, anche per il job fallito");
                    Ok(j.State != QState.Completo || (File.Exists(j.OutputPath) && new FileInfo(j.OutputPath).Length == j.OutputBytes), "file dichiarato presente");
                }
                Eq(4, id.Select(i => q.J(i).ReportJson).Distinct().Count(), "un report distinto per job"); Eq(4, id.Select(i => q.J(i).LogPath).Distinct().Count(), "un log distinto per job");
                MkvFile f; Dictionary<int, OutTrack> ot = OutRead.Read(q.J(id[0]).OutputPath, out f);
                Ok(f.Tracks.Count == 5 && ot[1].El.Count > 0 && ot[1].Rpu.Count > 0, "Archivio: tutte le tracce, EL e RPU Dolby Vision presenti");
                string sum = File.ReadAllText(q.Run.LastSummary);
                Ok(sum.Contains("Completo: 3") && sum.Contains("Errore: 1") && sum.Contains("Film rotto") && sum.Contains(q.J(id[3]).OutputPath), "riepilogo: " + sum);
                Dictionary<string, string> after = Snapshot(Path.Combine(q.Dir, "sorgenti"));
                Ok(before.Count == after.Count && before.All(k => after[k.Key] == k.Value), "sorgenti identiche dopo la coda");
                // rilanciare una coda finita non rifa' nulla
                q.Go(); Eq(4, q.Eng.Runs, "i job conclusi non si ripetono");
            }
        }

        // Il motore che lancia un'eccezione (non un esito) vale come errore di quel job; se invece non si salva la coda, ci si ferma senza righe "in corso".
        static void T_QThrow(string name)
        {
            using (Q q = new Q(Dir(name)))
            {
                string a = q.Add(q.Disc("Eccezione", Small())), b = q.Add(q.Disc("Buono", Small())), c = q.Add(q.Disc("Eccezione finale", Small()));
                q.Eng.Before = s => { if (s.Contains("Eccezione")) throw new InvalidOperationException("guasto simulato"); };
                q.Go(); q.Is(a, QState.Errore, "guasto simulato"); q.Is(b, QState.Completo); q.Is(c, QState.Errore, "guasto simulato"); Eq("Coda terminata.", q.Run.LastStop, "la coda arriva in fondo");
                Ok(File.ReadAllText(q.J(a).LogPath).Contains("guasto simulato"), "motivo nel log del job");
                // eccezione DOPO la pubblicazione: contano report e file su disco
                q.Eng.Before = null; q.Eng.After = s => { throw new InvalidOperationException("guasto tardivo"); };
                string d = q.Add(q.Disc("Tardivo", Small())); q.Go(); q.Is(d, QState.Completo); q.Eng.After = null;
                // salvataggio della coda che fallisce una volta a conversione finita
                string e = q.Add(q.Disc("Salvataggio", Small())), f = q.Add(q.Disc("Dopo", Small())); bool armed = false;
                q.Eng.After = s => armed = true; QueueStore.TestBeforeReplace = t => { if (armed) { armed = false; throw new UnauthorizedAccessException("coda non scrivibile"); } };
                try { q.Go(); } finally { QueueStore.TestBeforeReplace = null; q.Eng.After = null; }
                Ok(q.Run.LastStop.Contains("Coda fermata"), q.Run.LastStop); Ok(!q.Store.Snapshot().Any(x => QStates.Active(x.State)), "nessuna riga resta in corso a coda ferma"); q.Is(e, QState.InAttesa, "riletto"); q.Is(f, QState.InAttesa);
                int runs = q.Eng.Runs; q.Go(); q.Is(e, QState.Completo, "identico"); q.Is(f, QState.Completo); Eq(runs + 1, q.Eng.Runs, "il file gia' pubblicato non si rifa'");
            }
        }

        // Dischi HEVC con NAL a cavallo dei PES o marcatore EOS incompleto, dalla coda: riescono interi; un vero troncamento resta un errore.
        static void T_QHevcPes(string name)
        {
            using (Q q = new Q(Dir(name)))
            {
                string[] names = { "PES spezzati P7", "PES spezzati P8", "PES seconda clip", "EOS a fine film", "EOS a meta film", "Film troncato", "Disco normale", "DV ricavato" };
                FxOptions[] opt = { new FxOptions { Kind = "p7", SplitHevcPes = true }, new FxOptions { Kind = "p8", SplitHevcPes = true }, new FxOptions { Kind = "p7", SplitHevcLate = true }, new FxOptions { Kind = "p8", TerminalEos = true, TwoClips = false },
                    new FxOptions { Kind = "p8", TerminalEos = true }, new FxOptions { Kind = "p8", TruncatedHevcTail = true, TwoClips = false }, new FxOptions { Kind = "p7" }, new FxOptions { Kind = "p7", NoDovi = true, SplitHevcPes = true } };
                FxExpect[] ex = new FxExpect[names.Length]; string[] id = new string[names.Length];
                for (int i = 0; i < names.Length; i++) { string root = Path.Combine(q.Dir, "sorgenti", names[i]); ex[i] = Fx.Disc(root, opt[i], false); id[i] = q.Add(root); }
                q.Go();
                foreach (int i in new[] { 0, 1, 2, 3, 6, 7 })
                {
                    q.Is(id[i], i == 7 ? QState.NonVerificato : QState.Completo); MkvFile f; Dictionary<int, OutTrack> ot = OutRead.Read(q.J(id[i]).OutputPath, out f);
                    CheckVideoHashes(ex[i], ot[1]);   // ogni NAL e ogni tempo dei fotogrammi, contro cio' che il generatore ha scritto
                    bool eos = File.ReadAllText(q.J(id[i]).ReportTxt).Contains("Marcatore HEVC di fine sequenza");
                    Eq(i == 3, eos, names[i] + ": il report dichiara il marcatore omesso solo dove serve");
                }
                q.Is(id[4], QState.Errore, "NAL troncato"); q.Is(id[5], QState.Errore, "NAL troncato");
                Eq(5, Directory.GetFiles(q.Dest, "*.mkv").Length, "nessun file per i dischi difettosi"); q.NoTemp(); Eq("Coda terminata.", q.Run.LastStop, "la coda arriva in fondo");
            }
        }

        static void PatchChapter(string mpls, int index, long delta45)
        {
            byte[] b = File.ReadAllBytes(mpls);
            int mk = (b[12] << 24) | (b[13] << 16) | (b[14] << 8) | b[15], p = mk + 6 + 14 * index + 4;
            long v = (((long)b[p] << 24) | ((long)b[p + 1] << 16) | ((long)b[p + 2] << 8) | b[p + 3]) + delta45;
            b[p] = (byte)(v >> 24); b[p + 1] = (byte)(v >> 16); b[p + 2] = (byte)(v >> 8); b[p + 3] = (byte)v;
            File.WriteAllBytes(mpls, b);
        }

        static void T_QMain(string name)
        {
            string d = Dir(name); Settings s = NewSettings(d);
            Func<string, List<Title>> titles = root => Analyzer.Analyze(s, root, new CancelFlag(), new JobState()).Sources[0].Titles;
            string origin, why;
            string one = Path.Combine(d, "uno"); Fx.Disc(one, Small(), false);
            Title t = QueueMain.Choose(s, titles(one), out origin, out why);
            Ok(t != null && t.Name == "00001.mpls" && origin == "unico", "titolo unico proposto: " + why);
            string pl = Path.Combine(one, "BDMV", "PLAYLIST");
            File.Copy(Path.Combine(pl, "00001.mpls"), Path.Combine(pl, "00800.mpls"));
            t = QueueMain.Choose(s, titles(one), out origin, out why);
            Ok(t != null && t.Name == "00001.mpls" && origin == "duplicati", "duplicati identici: si propone il primo (" + why + ")");
            // stesse clip e durata, un capitolo spostato: NON e' un duplicato dimostrato
            PatchChapter(Path.Combine(pl, "00800.mpls"), 1, 4500);
            List<Title> l = titles(one);
            Ok(l.Any(x => x.Flags.Duplicate), "il controllo delle sole clip li considererebbe duplicati");
            Ok(QueueMain.Choose(s, l, out origin, out why) == null && why.Contains("ambigue"), "capitoli diversi: nessuna proposta (" + why + ")");
            File.Delete(Path.Combine(pl, "00800.mpls"));
            // stesse clip, lingua audio diversa nella playlist
            byte[] b = File.ReadAllBytes(Path.Combine(pl, "00001.mpls")); int at = Encoding.GetEncoding(28591).GetString(b).IndexOf("ita", StringComparison.Ordinal);
            Ok(at > 0, "lingua presente nella playlist"); b[at] = (byte)'e'; b[at + 1] = (byte)'n'; b[at + 2] = (byte)'g'; File.WriteAllBytes(Path.Combine(pl, "00801.mpls"), b);
            Ok(QueueMain.Choose(s, titles(one), out origin, out why) == null, "tracce diverse: nessuna proposta"); File.Delete(Path.Combine(pl, "00801.mpls"));
            // playlist illeggibile: potrebbe essere il film
            File.WriteAllBytes(Path.Combine(pl, "00900.mpls"), new byte[] { 1, 2, 3 });
            Ok(QueueMain.Choose(s, titles(one), out origin, out why) == null && why.Contains("non leggibili"), "playlist illeggibile: nessuna proposta (" + why + ")");
            string two = Path.Combine(d, "due"); Fx.Disc(two, new FxOptions { Kind = "avc" });
            Ok(QueueMain.Choose(s, titles(two), out origin, out why) == null && why.Contains("00004.mpls"), "clip in ordine diverso: ambiguo");
            s.ExtraMaxMinutes = 20;
            Ok(QueueMain.Choose(s, titles(two), out origin, out why) == null && why.Contains("extra"), "solo titoli brevi: nessuna proposta");
        }

        static void T_QAmbiguous(string name)
        {
            using (Q q = new Q(Dir(name)))
            {
                string a = q.Add(q.Disc("Ambiguo", new FxOptions { Kind = "avc" }, true)), b = q.Add(q.Disc("Chiaro", Small()));
                // la pre-analisi segnala prima di avviare, senza convertire nulla
                q.Run.StartAnalysis(); Ok(q.Run.Wait(60000), "analisi finita");
                q.Is(a, QState.DaDecidere, "ambigue"); q.Is(b, QState.InAttesa); Ok(q.J(b).Analyzed && q.J(b).Playlist == "00001.mpls", "proposta univoca registrata");
                Eq(0, q.Eng.Runs, "la pre-analisi non converte"); Eq(3, q.J(a).Candidates.Count, "playlist elencate per la scelta");
                q.Go();
                q.Is(a, QState.DaDecidere); q.Is(b, QState.Completo); Eq(1, q.Eng.Runs, "il job ambiguo non parte");
                // scelta anche dopo un riavvio; due playlist = due righe
                q.Reopen();
                q.Store.ChoosePlaylists(a, new[] { "00004.mpls", "00001.mpls" });
                Eq(3, q.Store.Count, "una riga in piu'");
                q.Go();
                QueueJob[] done = q.Store.Snapshot().Where(x => x.DisplaySource == "Ambiguo").ToArray();
                Ok(done.All(x => x.State == QState.Completo) && done.Select(x => x.Playlist).OrderBy(x => x).SequenceEqual(new[] { "00001.mpls", "00004.mpls" }), "entrambe le playlist scelte: " + string.Join(" | ", done.Select(x => x.Playlist + " " + x.Message).ToArray()));
                Ok(done.Select(x => x.OutputPath).Distinct().Count() == 2, "due file distinti");
                // sorgente cambiata dopo la scelta: ci si ferma
                string c = q.Add(q.Disc("Cambiato", Small())); q.Run.StartAnalysis(); q.Run.Wait(60000);
                PatchChapter(Path.Combine(q.J(c).Source, "BDMV", "PLAYLIST", "00001.mpls"), 1, 9000);
                int runs = q.Eng.Runs; q.Go();
                q.Is(c, QState.DaDecidere, "diverso da quello scelto"); Eq(runs, q.Eng.Runs, "non convertito");
            }
        }

        static void T_QSpace(string name)
        {
            using (Q q = new Q(Dir(name)))
            {
                string a = q.Add(q.Disc("Uno", Small())), b = q.Add(q.Disc("Due", Small()));
                long free = 0; q.Run.FreeBytes = x => free;
                q.Run.StartAnalysis(); q.Run.Wait(60000);
                long est = new FileInfo(Path.Combine(q.J(a).Source, "BDMV", "STREAM", "00001.m2ts")).Length;
                q.Store.SetReserve(1000000);
                free = est + 999999;   // un byte in meno di stima + riserva
                q.Go();
                q.Is(a, QState.InAttesa, "spazio insufficiente"); q.Is(b, QState.InAttesa); Eq(0, q.Eng.Runs, "nessuna conversione avviata");
                Ok(q.Run.LastStop.Contains("riserva"), "motivo dell'arresto: " + q.Run.LastStop); Eq(0, Directory.GetFileSystemEntries(q.Dest).Length, "destinazione intatta");
                Ok(File.ReadAllText(q.Run.LastSummary).Contains("spazio insufficiente"), "arresto nel riepilogo");
                free = -1; q.Go(); q.Is(a, QState.InAttesa, "non determinabile"); Eq(0, q.Eng.Runs, "spazio ignoto: non si parte");
                free = est + 1000000; q.Go(); q.Is(a, QState.Completo); q.Is(b, QState.Completo);
                Eq(1000000L, new Func<long>(() => { q.Reopen(); return q.Store.ReserveBytes; })(), "riserva salvata con la coda");
            }
        }

        static void T_QDiskFull(string name)
        {
            using (Q q = new Q(Dir(name)))
            {
                string a = q.Add(q.Disc("Uno", new FxOptions { Kind = "p7" })), b = q.Add(q.Disc("Due", Small())); int n = 0;
                RemuxResult.TestMutation = (tr, seq, data) => { if (++n == 25) throw new IOException("There is not enough space on the disk.", unchecked((int)0x80070070)); return data; };
                try { q.Go(); } finally { RemuxResult.TestMutation = null; }
                q.Is(a, QState.Errore, "Spazio su disco esaurito"); q.Is(b, QState.InAttesa); Eq(1, q.Eng.Runs, "i job successivi non partono a disco pieno");
                Ok(q.Run.LastStop.Contains("disco pieno"), q.Run.LastStop); q.NoTemp(); Eq(0, Directory.GetFiles(q.Dest).Length, "nessun file parziale");
                Eq(1, q.Store.Retry(new[] { a, b }), "si rimette in attesa solo l'errore"); q.Go(); q.Is(a, QState.Completo); q.Is(b, QState.Completo);
            }
        }

        static void T_QDuplicates(string name)
        {
            using (Q q = new Q(Dir(name)))
            {
                string src = q.Disc("Film", Small()), a = q.Add(src); List<string> skip = new List<string>();
                QueueJob same = new QueueJob { Source = src.ToUpperInvariant(), Destination = q.Dest };
                Eq(0, q.Store.Add(new[] { same }, skip), "stessa sorgente (maiuscole diverse): saltata"); Ok(skip[0].Contains("in coda"), skip[0]);
                q.Go(); q.Is(a, QState.Completo); string first = q.J(a).OutputPath, hash = Sha(File.ReadAllBytes(first));
                Eq(0, q.Store.Add(new[] { same }, skip), "gia' completata: saltata");
                q.Store.Remove(new[] { a }); Ok(File.Exists(first) && Directory.Exists(src), "togliere la riga non cancella file");
                string b = q.Add(src); int runs = q.Eng.Runs; q.Go();
                q.Is(b, QState.DaDecidere, "Esiste già"); Eq(runs, q.Eng.Runs, "uscita gia' presente: non si riconverte"); Eq(1, Directory.GetFiles(q.Dest, "*.mkv").Length, "nessun \"(2)\""); Eq(hash, Sha(File.ReadAllBytes(first)), "file esistente intatto");
                // dischi diversi con lo stesso nome di cartella
                string c = q.Add(q.Disc("x\\Film", Small())), e = q.Add(q.Disc("y\\Film", Small()));
                string dest2 = Path.Combine(q.Dir, "uscita2"); Directory.CreateDirectory(dest2);
                q.Store.Edit(c, new QueueEdit { Destination = dest2 }); q.Store.Edit(e, new QueueEdit { Destination = dest2 }); q.Go();
                q.Is(c, QState.Completo); q.Is(e, QState.Completo); Ok(q.J(c).OutputPath != q.J(e).OutputPath && q.J(e).OutputPath.EndsWith("(2).mkv"), "nomi distinti: " + q.J(e).OutputPath);
                bool threw = false; try { q.Store.Edit(b, new QueueEdit { OutputName = "a/b" }); } catch (QueueException) { threw = true; } Ok(threw, "nome non valido rifiutato");
                q.Store.Edit(b, new QueueEdit { OutputName = "Altro nome" }); q.Go(); q.Is(b, QState.Completo); Ok(File.Exists(Path.Combine(q.Dest, "Altro nome.mkv")), "nome scelto rispettato");
            }
        }

        static void T_QCancelResume(string name)
        {
            using (Q q = new Q(Dir(name)))
            {
                string a = q.Add(q.Disc("Uno", new FxOptions { Kind = "p7" })), b = q.Add(q.Disc("Due", Small())); int n = 0;
                RemuxResult.TestMutation = (tr, seq, data) => { if (++n == 30) q.Run.Cancel(); return data; };
                try { q.Go(); } finally { RemuxResult.TestMutation = null; }
                q.Is(a, QState.InAttesa, "Annullato"); q.Is(b, QState.InAttesa); Ok(q.Run.LastStop.StartsWith("Annullata"), q.Run.LastStop); q.NoTemp(); Eq(0, Directory.GetFiles(q.Dest).Length, "nulla pubblicato");
                q.Reopen(); q.Go(); q.Is(a, QState.Completo); q.Is(b, QState.Completo); Eq(2, Directory.GetFiles(q.Dest, "*.mkv").Length, "due file, nessun doppione");
            }
        }

        static void T_QPause(string name)
        {
            using (Q q = new Q(Dir(name)))
            {
                string a = q.Add(q.Disc("Uno", Small())), b = q.Add(q.Disc("Due", Small()));
                q.Eng.Before = s => q.Run.PauseRequested = true; q.Go();
                q.Is(a, QState.Completo); q.Is(b, QState.InAttesa); Ok(q.Run.LastStop.Contains("pausa"), q.Run.LastStop);
                q.Eng.Before = null; q.Go(); q.Is(b, QState.Completo); Eq(2, q.Eng.Runs, "ripresa senza rifare il primo");
                // un secondo avvio durante il lavoro non crea un altro thread; un job aggiunto in corsa viene preso
                string c = q.Add(q.Disc("Tre", Small())); string d4 = q.Disc("Quattro", Small()), added = null;
                q.Eng.Before = s => { if (added == null) { q.Run.Start(); q.Run.StartAnalysis(); added = q.Add(d4); } }; q.Go();
                q.Is(c, QState.Completo); q.Is(added, QState.Completo); Eq(1, q.Eng.Max, "sempre un solo worker");
            }
        }

        // Processo figlio: esegue la coda molto lentamente finche' il padre non lo uccide.
        static int QueueChild(string dir)
        {
            using (Q q = new Q(dir))
            {
                int n = 0;
                RemuxResult.TestMutation = (tr, seq, data) => { if (++n == 40) File.WriteAllText(Path.Combine(dir, "a-meta.txt"), "x"); if (n >= 40) Thread.Sleep(200); return data; };
                q.Run.Start(); q.Run.Wait(120000);
            }
            return 0;
        }

        static void T_QCrash(string name)
        {
            string d = Dir(name), a, b, exe = System.Reflection.Assembly.GetExecutingAssembly().Location;
            using (Q q = new Q(d)) { a = q.Add(q.Disc("Uno", new FxOptions { Kind = "p7" })); b = q.Add(q.Disc("Due", Small())); }
            using (Process p = Process.Start(new ProcessStartInfo(exe, "--coda-figlio \"" + d + "\"") { UseShellExecute = false, CreateNoWindow = true }))
            {
                Stopwatch w = Stopwatch.StartNew();
                while (!File.Exists(Path.Combine(d, "a-meta.txt")) && w.ElapsedMilliseconds < 60000 && !p.HasExited) Thread.Sleep(20);
                Ok(File.Exists(Path.Combine(d, "a-meta.txt")) && !p.HasExited, "il figlio deve essere a meta' scrittura");
                p.Kill(); p.WaitForExit();
            }
            Ok(File.ReadAllText(Path.Combine(d, "config", "coda.json")).Contains("\"conversione\""), "su disco il job risultava in conversione");
            using (Q q = new Q(d))
            {
                q.Is(a, QState.InAttesa, "Interrotto"); q.Is(b, QState.InAttesa); Eq(1, q.J(a).Interruptions, "interruzione contata"); Eq(1, q.J(a).Leftovers.Count, "temporaneo rimasto riconosciuto");
                // un temporaneo di qualcun altro, gia' presente o nato dopo, non e' di questo job
                string other = Path.Combine(q.Dest, ".brs-tmp-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(other);
                List<string> bad = new List<string>(); Eq(1, q.Run.CleanLeftovers(a, bad), "pulizia su richiesta: " + string.Join(";", bad.ToArray())); Ok(Directory.Exists(other), "temporaneo altrui intatto"); Directory.Delete(other);
                q.Go(); q.Is(a, QState.Completo); q.Is(b, QState.Completo); Eq(2, Directory.GetFiles(q.Dest, "*.mkv").Length, "due file dopo la ripresa"); q.NoTemp();
            }
        }

        // Dopo un'interruzione l'esito dipende solo da report e file: ogni prova mancante o alterata impedisce "Completo".
        static void T_QProof(string name)
        {
            using (Q q = new Q(Dir(name)))
            {
                string a = q.Add(q.Disc("Uno", Small())); q.Go(); q.Is(a, QState.Completo);
                QueueJob ok = q.J(a); byte[] film = File.ReadAllBytes(ok.OutputPath); string js = File.ReadAllText(ok.ReportJson), tx = File.ReadAllText(ok.ReportTxt);
                Action crash = () => { q.Store.Update(a, x => { x.State = QState.Verifica; x.OutputPath = ""; x.ReportJson = ""; x.ReportTxt = ""; x.Interruptions = 0; }); q.Reopen(); };
                Action restore = () => { File.WriteAllBytes(ok.OutputPath, film); File.WriteAllText(ok.ReportJson, js); File.WriteAllText(ok.ReportTxt, tx); };
                int runs = q.Eng.Runs;
                crash(); q.Is(a, QState.InAttesa, "riletto"); q.Go(); q.Is(a, QState.Completo, "identico al report"); Eq(runs, q.Eng.Runs, "prove complete: nessuna nuova conversione");
                byte[] alt = (byte[])film.Clone(); alt[alt.Length / 2] ^= 1; File.WriteAllBytes(ok.OutputPath, alt);
                crash(); q.Go(); q.Is(a, QState.DaDecidere, "non coincide"); restore();
                File.WriteAllBytes(ok.OutputPath, film.Take(film.Length - 1).ToArray()); crash(); q.Is(a, QState.Errore, "Dimensione"); restore();
                File.Delete(ok.OutputPath); crash(); q.Is(a, QState.Errore, "non esiste"); restore();
                File.Delete(ok.ReportTxt); crash(); q.Is(a, QState.Errore, "Report di testo mancante"); restore();
                File.WriteAllText(ok.ReportJson, js.Substring(0, js.Length / 2)); crash(); q.Is(a, QState.InAttesa, "nessun esito");
                q.Go(); q.Is(a, QState.DaDecidere, "Esiste già"); Eq(runs, q.Eng.Runs, "file senza report valido: ne' successo ne' doppione"); restore();
                File.Delete(ok.ReportJson); for (int i = 0; i < 2; i++) { crash(); q.Is(a, QState.InAttesa); }
                q.Store.Update(a, x => { x.State = QState.Conversione; x.Interruptions = 2; }); q.Reopen(); q.Is(a, QState.Errore, "3 volte");
                // esito dal vivo: il motore dice "Verificato" ma il report sparisce prima del controllo
                string b = q.Add(q.Disc("Due", Small())); q.Eng.After = s => { foreach (string f in Directory.GetFiles(q.S.ReportsDir, "*Due*.json")) File.Delete(f); };
                q.Go(); q.Eng.After = null; q.Is(b, QState.Errore, "Report del tentativo mancante");
            }
        }

        static void T_QStore(string name)
        {
            string d = Dir(name), p = Path.Combine(d, "config", "coda.json");
            using (QueueStore s = new QueueStore(p))
            {
                Ok(!Directory.Exists(Path.Combine(d, "config")), "una coda mai usata non crea file");
                s.Add(new[] { new QueueJob { Source = "D:\\Uno", Destination = "D:\\U" } }, null); string v1 = File.ReadAllText(p);
                QueueStore.TestBeforeReplace = t => { throw new IOException("interruzione simulata"); };
                bool threw = false; try { s.Add(new[] { new QueueJob { Source = "D:\\Due" } }, null); } catch (IOException) { threw = true; } finally { QueueStore.TestBeforeReplace = null; }
                Ok(threw && File.ReadAllText(p) == v1 && s.Count == 1, "salvataggio interrotto: file precedente intatto e memoria coerente"); Eq(0, Directory.GetFiles(Path.Combine(d, "config"), "*.tmp").Length, "nessun temporaneo");
                s.Add(new[] { new QueueJob { Source = "D:\\Due" } }, null);
                using (QueueStore two = new QueueStore(p))
                {
                    Ok(!two.Owned && two.LockProblem.Length > 0 && two.Count == 2, "seconda istanza: sola lettura"); threw = false;
                    try { two.Remove(new[] { two.Snapshot()[0].Id }); } catch (QueueException) { threw = true; } Ok(threw && s.Count == 2, "seconda istanza: modifica rifiutata");
                }
            }
            // arresto a meta' della sostituzione: coda.json manca per un istante, restano .bak e un temporaneo
            string saved = File.ReadAllText(p), orphan = p + "." + new string('a', 32) + ".tmp", foreign = p + ".mio.tmp"; File.Delete(p); File.WriteAllText(orphan, "x"); File.WriteAllText(foreign, "x");
            using (QueueStore s = new QueueStore(p)) Ok(s.Count == 1 && s.LoadNotes.Any(x => x.Contains(".bak")) && !File.Exists(orphan) && File.Exists(foreign), "ripresa dal .bak, temporaneo orfano rimosso, file altrui intatto");
            File.Delete(foreign); File.WriteAllText(p, saved);
            string good = File.ReadAllText(p); File.WriteAllText(p, good.Substring(0, good.Length / 2));
            using (QueueStore s = new QueueStore(p)) { Eq(1, s.Count, "file troncato: ripresa dalla copia .bak"); Ok(s.LoadNotes.Any(x => x.Contains(".bak")), "avviso"); Eq(1, Directory.GetFiles(Path.Combine(d, "config"), "*.illeggibile-*").Length, "file danneggiato conservato"); }
        }

        static void T_QFormats(string name)
        {
            string d = Dir(name);
            QueueJob j1 = new QueueJob { Source = "\\\\nas\\film\\Uno è", Destination = "\\\\nas\\uscita", OutputName = "Nome (2026)", NameAuto = false, Ac3Ita = true, AllowUnverified = false, Playlist = "00800.mpls", PlaylistOrigin = "utente", Fingerprint = new string('a', 64) };
            QueueJob j2 = new QueueJob { Source = "D:\\Due", Destination = "D:\\u", Profile = QProfiles.Jellyfin, TrackKeys = new List<string> { "audio:1100:core", "subtitle:1200" }, DefaultAudio = "audio:1100:core", Playlist = "00001.mpls", PlaylistOrigin = "unico" };
            QueueJob j3 = new QueueJob { Kind = QueueJob.File, Source = "D:\\v\\clip.mkv", Destination = "D:\\u", Profile = QProfiles.CopyMp4, AcceptedExclusions = new List<string> { "Titolo" }, State = QState.Errore, Message = "non deve viaggiare" };
            foreach (string ext in new[] { ".json", ".txt" })
            {
                string p = Path.Combine(d, "coda" + ext), text = ext == ".json" ? QueueFormat.ExportJson(new[] { j1, j2, j3 }) : QueueFormat.ExportTxt(new[] { j1, j2, j3 });
                File.WriteAllText(p, text, new UTF8Encoding(true)); Ok(!text.Contains("non deve viaggiare"), "lo stato locale non si esporta");
                QueueImport r = QueueFormat.ImportFile(p, "E:\\predefinita"); Eq(0, r.Errors.Count, ext + ": " + string.Join(" ", r.Errors.ToArray())); Eq(3, r.Jobs.Count, ext + ": job");
                QueueJob a = r.Jobs[0], b = r.Jobs[1], c = r.Jobs[2];
                Ok(a.Source == j1.Source && a.Destination == j1.Destination && a.OutputName == j1.OutputName && !a.NameAuto && a.Ac3Ita && !a.AllowUnverified && a.Playlist == j1.Playlist && a.PlaylistOrigin == "utente", ext + ": primo job identico");
                Ok(b.Profile == QProfiles.Jellyfin && b.TrackKeys.SequenceEqual(j2.TrackKeys) && b.DefaultAudio == j2.DefaultAudio && b.Playlist == "", ext + ": tracce conservate, playlist automatica da ridimostrare");
                Ok(c.Kind == QueueJob.File && c.Profile == QProfiles.CopyMp4 && c.State == QState.InAttesa && c.AcceptedExclusions.Count == (ext == ".json" ? 1 : 0), ext + ": file video");
                if (ext == ".json") Eq(j1.Fingerprint, a.Fingerprint, "impronta della playlist scelta");
            }
            QueueImport min = QueueFormat.ImportTxt("# commento\r\n\r\nD:\\Film\\BDMV\r\nD:\\v\\a.mp4\r\nD:\\img\\b.iso", "E:\\u");
            Ok(min.Errors.Count == 0 && min.Jobs[0].Source == "D:\\Film" && min.Jobs[0].Profile == QProfiles.Archive && min.Jobs[0].Destination == "E:\\u" && min.Jobs[1].Profile == QProfiles.CopyMkv && min.Jobs[2].Kind == QueueJob.Iso, "TXT minimo: solo percorsi, Archivio predefinito");
            string h = "{\"Formato\":\"brs-coda\",\"Versione\":1,\"Job\":[";
            foreach (string bad in new[] { "non json", "[]", "{\"Formato\":\"altro\"}", "{\"Formato\":\"brs-coda\",\"Versione\":2,\"Job\":[]}", h + "{\"Sorgente\":\"relativo\\\\x\"}]}", h + "{\"Sorgente\":\"D:\\\\a\"},{\"Sorgente\":\"D:\\\\b\",\"Profilo\":\"mp4-compatibile\"}]}", h + "{\"Sorgente\":\"D:\\\\a\",\"Playlist\":\"..\\\\x.mpls\"}]}", h + "{\"Sorgente\":\"D:\\\\a\",\"Nome\":\"a\\\\b\"}]}", h + "{\"Sorgente\":\"D:\\\\a\",\"Ac3Italiano\":\"si\"}]}", h + "{\"Sorgente\":\"D:\\\\a\",\"Tracce\":[\"audio:1100\"]}]}", h + "{\"Sorgente\":\"\\\\\\\\.\\\\PhysicalDrive0\\\\x\"}]}", h + "{\"Sorgente\":5}]}" })
                Ok(QueueFormat.ImportJson(bad, "").Errors.Count > 0, "importazione da rifiutare: " + bad);
            QueueImport tb = QueueFormat.ImportTxt("D:\\ok\r\nD:\\a | D:\\u | | inventato\r\nfilm", ""); Ok(tb.Errors.Count == 2 && tb.Errors[0].StartsWith("Riga 2") && tb.Errors[1].StartsWith("Riga 3"), "errori con il numero di riga: " + string.Join(" ", tb.Errors.ToArray()));
        }

        static void T_QScan(string name)
        {
            string d = Dir(name), root = Path.Combine(d, "raccolta"); Fx.Disc(Path.Combine(root, "saga", "Uno"), Small(), false); Fx.Disc(Path.Combine(root, "Due"), Small(), false);
            foreach (string f in new[] { "clip.mkv", "sub\\b.MP4", "sub\\disco.iso", "sub\\note.txt", ".brs-tmp-00000000000000000000000000000000\\remux.mkv", "NON VERIFICATI\\x.mkv", "dvd\\VIDEO_TS\\a.mkv", "guasto\\BDMV\\STREAM\\00001.m2ts" }) { string p = Path.Combine(root, f); Directory.CreateDirectory(Path.GetDirectoryName(p)); File.WriteAllText(p, "x"); }
            List<string> w = new List<string>(); List<QueueFound> r = QueueScan.Find(new[] { root, Path.Combine(root, "Due", "BDMV"), Path.Combine(d, "manca") }, true, w, null);
            string got = string.Join(";", r.Select(x => x.Kind + ":" + x.Path.Substring(root.Length + 1)).OrderBy(x => x, StringComparer.Ordinal).ToArray());
            Eq("bdmv:Due;bdmv:saga\\Uno;file:clip.mkv;file:sub\\b.MP4;iso:sub\\disco.iso", got, "sorgenti trovate una sola volta, senza flussi interni ne' uscite del programma");
            Ok(w.Any(x => x.Contains("DVD-Video")) && w.Any(x => x.Contains("incompleta")) && w.Any(x => x.Contains("inesistente")), "avvisi: " + string.Join(" | ", w.ToArray()));
            Eq(2, QueueScan.Find(new[] { root }, false, w, null).Count, "senza sottocartelle: solo primo livello (un file e un disco)");
            CancelFlag c = new CancelFlag(); c.Cancel(); bool threw = false; try { QueueScan.Find(new[] { root }, true, w, c); } catch (OperationCancelled) { threw = true; } Ok(threw, "ricerca annullabile");
        }

        static void T_QRefused(string name)
        {
            using (Q q = new Q(Dir(name)))
            {
                string enc = q.Add(q.Disc("Cifrato", new FxOptions { Kind = "p7", Encrypted = true })); string iso = Path.Combine(q.Dir, "disco.iso"); File.WriteAllBytes(iso, new byte[4096]);
                string i = q.Add(iso, QProfiles.Archive, QueueJob.Iso), m = q.Add(Path.Combine(q.Dir, "scollegato")), vc1 = q.Add(q.Disc("VC1", new FxOptions { Kind = "avc", Vc1 = true, TwoClips = false })), ok = q.Add(q.Disc("Buono", Small())), nd = q.Add(q.Disc("Senza destinazione", Small()));
                q.Store.Update(nd, x => x.Destination = ""); q.Go();
                q.Is(enc, QState.Errore, "cifrata"); q.Is(i, QState.DaPreparare, "ISO"); q.Is(m, QState.Errore, "non raggiungibile"); q.Is(vc1, QState.Errore, "VC-1"); q.Is(nd, QState.DaDecidere, "Destinazione"); q.Is(ok, QState.Completo);
                Eq(1, q.Eng.Runs, "solo la sorgente leggibile arriva al motore"); Eq(1, Directory.GetFileSystemEntries(q.Dest).Length, "un solo file prodotto");
            }
        }

        static void T_QDerived(string name)
        {
            using (Q q = new Q(Dir(name)))
            {
                FxOptions o = new FxOptions { Kind = "p7", NoDovi = true }; string a = q.Add(q.Disc("Ricavato", o)), b = q.Add(q.Disc("Non consentito", o)); q.Store.Edit(b, new QueueEdit { AllowUnverified = false }); q.Go();
                q.Is(a, QState.NonVerificato, "non certificabile"); QueueJob j = q.J(a);
                Ok(Path.GetDirectoryName(j.OutputPath) == Path.Combine(q.Dest, Jobs.UnverifiedFolder) && j.OutputPath.Contains("[NON VERIFICATO]") && File.Exists(Path.ChangeExtension(j.OutputPath, ".report.txt")), "copia solo in NON VERIFICATI, con report: " + j.OutputPath);
                Eq(0, Directory.GetFiles(q.Dest, "*.mkv").Length, "nessun file nella cartella dei verificati"); q.Is(b, QState.DaDecidere, "consentire"); Eq(1, q.Eng.Runs, "il job non consentito non parte");
                string sum = File.ReadAllText(q.Run.LastSummary); Ok(sum.Contains("NON verificato: 1") && !sum.Contains("Completo: "), "riepilogo senza falsi successi");
                // stesso esito onesto dopo un'interruzione a lavoro finito
                q.Store.Update(a, x => x.State = QState.Verifica); q.Reopen(); q.Go(); q.Is(a, QState.NonVerificato, "identico al report");
            }
        }

        static void T_QTracks(string name)
        {
            using (Q q = new Q(Dir(name)))
            {
                string a = q.Add(q.Disc("Jelly", new FxOptions { Kind = "p7" }), QProfiles.Jellyfin); q.Run.StartAnalysis(); q.Run.Wait(60000);
                List<QueueTrack> tr = q.J(a).Candidates[0].Tracks; Ok(tr.Count == 5, "tracce elencate dopo l'analisi");
                // il dialogo mostra la proposta del profilo (un audio per lingua), non tutte le tracce; toccarne una salva solo le spunte visibili
                string def; List<string> prop = Compat.DefaultSelection(Analyzer.Analyze(q.S, q.J(a).Source, new CancelFlag(), new JobState()).Sources[0].Titles[0], out def); q.Reopen();
                using (QueueEditDialog e = new QueueEditDialog(q.J(a)))
                {
                    IntPtr h = e.Handle; e.Collect(); Ok(e.Result.TrackKeys == null && e.Result.SetTracks, "senza modifiche resta la proposta del profilo");
                    Eq(prop.Count, e.Tracks.CheckedItems.Count, "spunte = proposta del profilo"); Ok(e.Tracks.Items.Count > prop.Count, "alcune tracce non sono proposte");
                    e.Tracks.SetItemChecked(e.Tracks.Items.Count - 1, false); e.Collect(); Eq(prop.Count - 1, e.Result.TrackKeys.Count, "tolta una sola traccia"); Eq(def, e.Result.DefaultAudio, "audio predefinito invariato");
                }
                q.Store.Edit(a, new QueueEdit { SetTracks = true, TrackKeys = new List<string> { "audio:1101" }, DefaultAudio = "audio:1101" });
                string miss = q.Add(q.Disc("Jelly2", new FxOptions { Kind = "p7" }), QProfiles.Jellyfin); q.Store.Edit(miss, new QueueEdit { SetTracks = true, TrackKeys = new List<string> { "audio:1fff" } });
                string noAc3 = q.Add(q.Disc("Senza DTS italiano", Small())); q.Store.Edit(noAc3, new QueueEdit { Ac3Ita = true });
                string dts = q.Add(q.Disc("DTS italiano", Ac3Fx())); q.Store.Edit(dts, new QueueEdit { Ac3Ita = true }); q.Go();
                q.Is(a, QState.Completo); MkvFile f; OutRead.Read(q.J(a).OutputPath, out f); Ok(f.Tracks.Count == 2 && q.J(a).OutputPath.EndsWith(" - Jellyfin.mkv"), "solo video e traccia scelta"); q.Is(miss, QState.DaDecidere, "non presenti");
                q.Is(noAc3, QState.Completo, "AC-3 italiano non aggiunto"); q.Is(dts, QState.Completo); OutRead.Read(q.J(dts).OutputPath, out f); string why;
                if (FfLib.Present(out why)) { Eq(6, f.Tracks.Count, "originali + AC-3 aggiunta"); Ok(f.Tracks.Any(t => t.CodecId.StartsWith("A_DTS")), "DTS originale conservato"); }
                else { Eq(5, f.Tracks.Count, "senza librerie: solo originali"); Ok(q.J(dts).Message.Contains("non aggiunto"), "motivo dichiarato"); Console.WriteLine("     (librerie AC-3 assenti: aggiunta NON provata)"); }
            }
        }

        static void T_QFiles(string name)
        {
            BaseClip b = Base();
            using (Q q = new Q(Dir(name)))
            {
                string src = Path.Combine(q.Dir, "clip.mkv"); SynthMedia.MkvSpec spec = StdSpec(); spec.Pgs = true; SynthMedia.Mkv(src, b, spec);
                string a = q.Add(src, QProfiles.CopyMkv, QueueJob.File), m = q.Add(src, QProfiles.CopyMp4, QueueJob.File), c = q.Add(src, QProfiles.Mp4, QueueJob.File); q.Go();
                q.Is(a, QState.Completo); q.Is(m, QState.DaDecidere, "non verrebbero trasferiti"); q.Is(c, QState.DaDecidere); Eq(1, q.Eng.Runs, "senza conferma non si converte");
                Ok(q.J(m).Exclusions.Any(x => x.Contains("PGS")), "esclusioni elencate");
                q.Store.Edit(m, new QueueEdit { AcceptExclusions = q.J(m).Exclusions }); q.Store.Edit(c, new QueueEdit { AcceptExclusions = new List<string> { q.J(c).Exclusions[0] } }); int need = q.J(c).Exclusions.Count; q.Go();
                q.Is(m, QState.Completo); q.Is(c, need > 1 ? QState.DaDecidere : QState.Completo);
                q.Store.Retry(new[] { c }); if (need > 1) q.Store.Edit(c, new QueueEdit { AcceptExclusions = q.J(c).Exclusions }); q.Go(); q.Is(c, QState.Completo); Ok(q.J(c).OutputPath.EndsWith(".mp4"), q.J(c).OutputPath);
                // report senza impronta: dopo un'interruzione non si dichiara "Completo"
                q.Store.Update(a, x => x.State = QState.Verifica); q.Reopen(); q.Go(); q.Is(a, QState.NonVerificato, "impronta");
                string bad = Path.Combine(q.Dir, "finto.mkv"); File.WriteAllText(bad, "non e' un video"); string e = q.Add(bad, QProfiles.CopyMkv, QueueJob.File); q.Go(); q.Is(e, QState.Errore, "non riconosciuto");
            }
        }

        // Spazio libero e conversione su un percorso UNC reale (condivisione amministrativa di questo PC, sola cartella di test).
        static void T_QUnc(string name)
        {
            string d = Dir(name), unc = "\\\\localhost\\" + d.Substring(0, 1) + "$" + d.Substring(2); bool there; try { there = Directory.Exists(unc); } catch (Exception) { there = false; }
            if (!there) Skip("condivisione locale " + unc.Substring(0, 14) + " non accessibile: percorso UNC reale NON provato");
            using (Q q = new Q(d))
            {
                q.Run.FreeBytes = Disk.FreeBytes; long f = Disk.FreeBytes(unc); Ok(f > 0 && Math.Abs(f - Disk.FreeBytes(d)) < (1L << 30), "spazio libero letto via UNC: " + f); q.Store.SetReserve(1 << 20);
                string a = q.Add(q.Disc("Uno", Small())); q.Store.Edit(a, new QueueEdit { Destination = Path.Combine(unc, "uscita") }); q.Go(); q.Is(a, QState.Completo); Ok(q.J(a).OutputPath.StartsWith("\\\\localhost\\") && File.Exists(q.J(a).OutputPath), "pubblicato via UNC");
                string b = q.Add(q.Disc("Due", Small())); q.Store.Edit(b, new QueueEdit { Destination = Path.Combine(unc, "uscita") }); q.Store.SetReserve(1L << 60); q.Go(); q.Is(b, QState.InAttesa, "spazio insufficiente");
            }
        }

        static void T_QUi(string name)
        {
            string d = Dir(name), src = Path.Combine(d, "sorgenti"), dest = Path.Combine(d, "uscita"); Directory.CreateDirectory(dest);
            Fx.Disc(Path.Combine(src, "Uno"), Small(), false); Fx.Disc(Path.Combine(src, "Rotto"), Broken(), false); Fx.Disc(Path.Combine(src, "Tre"), Small(), false); Fx.Disc(Path.Combine(src, "Ambiguo"), new FxOptions { Kind = "avc" });
            List<string> msgs = new List<string>(); string fail = null; int phase = 0, dialogs = -1; List<QueueJob> end = null; bool blocked = false, active = false; string exported = Path.Combine(d, "esporta.json"), shot = Path.Combine(d, "finestra.png");
            using (MainForm f = new MainForm(NewSettings(d), Path.Combine(d, "config", "settings.json")))
            {
                f.SilentMessages = msgs; f.SilentAnswer = x => true; QueuePanel p = f.Queue;
                Action<string> photo = file => { f.Refresh(); using (System.Drawing.Bitmap bmp = new System.Drawing.Bitmap(f.Width, f.Height)) { f.DrawToBitmap(bmp, new System.Drawing.Rectangle(0, 0, f.Width, f.Height)); bmp.Save(file, System.Drawing.Imaging.ImageFormat.Png); } };
                p.Idle += () =>
                {
                    try
                    {
                        phase++;
                        if (phase == 1)
                        {
                            Eq(4, p.List.Items.Count, "righe dopo l'importazione ricorsiva"); Ok(p.Store.Snapshot().Single(x => x.DisplaySource == "Ambiguo").State == QState.DaDecidere, "ambiguo segnalato prima di avviare"); Eq(0, Directory.GetFiles(dest).Length, "nulla parte da solo");
                            Ok(p.ExportQueue(exported, false) && p.ImportQueue(exported), "esporta e reimporta"); Eq(4, p.Store.Count, "la reimportazione non crea doppioni");
                            // rallentato: i job sintetici durano meno dell'aggiornamento della finestra
                            RemuxResult.TestMutation = (tr, seq, data) => { if (!active) Thread.Sleep(4); return data; };
                            dialogs = msgs.Count; p.BtnStart.PerformClick(); Ok(p.IsBusy, "coda avviata");
                            f.StartAnalysis(Path.Combine(src, "Uno")); blocked = !f.IsBusy && msgs.Count > dialogs && msgs.Last().Contains("coda"); dialogs = msgs.Count;
                        }
                        else if (phase == 2)
                        {
                            Eq(dialogs, msgs.Count, "nessuna finestra durante la coda: " + string.Join(" | ", msgs.Skip(dialogs).ToArray())); Ok(p.LblTotals.Text.Contains("completi 2") && p.LblTotals.Text.Contains("errori 1") && p.LblTotals.Text.Contains("da decidere 1"), p.LblTotals.Text);
                            QueueJob amb = p.Store.Snapshot().Single(x => x.State == QState.DaDecidere);
                            using (QueueEditDialog e = new QueueEditDialog(amb)) { IntPtr h = e.Handle, h2 = e.Titles.Handle; Eq(3, e.Titles.Items.Count, "playlist nel dialogo"); e.Titles.Items.Cast<ListViewItem>().Single(x => x.Text == "00004.mpls").Selected = true; e.TxtName.Text = "Scelto a mano"; e.Collect(); p.ApplyEdit(amb.Id, e.Playlists, e.Result); }
                            if (!p.IsBusy) throw new TestFailed("dopo la scelta deve partire la pre-analisi");
                        }
                        else if (phase == 3) p.BtnStart.PerformClick();
                        else
                        {
                            photo(shot); end = p.Store.Snapshot(); f.Close();
                        }
                    }
                    catch (Exception ex) { fail = ex.Message; f.Close(); }
                };
                System.Windows.Forms.Timer look = new System.Windows.Forms.Timer { Interval = 15 }; look.Tick += delegate
                {
                    ListViewItem it = p.List.Items.Cast<ListViewItem>().FirstOrDefault(x => x.SubItems[1].Text == "Conversione");
                    if (active || it == null || !it.SubItems[2].Text.EndsWith("%") || it.SubItems[2].Text == "0%") return;   // stato e percentuale della riga in lavorazione
                    active = p.Progress.Value > 0 && p.BtnCancel.Enabled && p.ChkPause.Enabled && !p.BtnStart.Enabled; photo(Path.Combine(d, "in-corso.png"));
                };
                System.Windows.Forms.Timer guard = new System.Windows.Forms.Timer { Interval = 60000 }; guard.Tick += delegate { fail = "timeout UI, fase " + phase + ": " + p.LblStatus.Text; f.Close(); };
                f.Shown += delegate { guard.Start(); look.Start(); f.Tabs.SelectedIndex = 2; p.TxtDest.Text = dest; p.AddSources(new[] { src }); };
                try { Application.Run(f); } finally { RemuxResult.TestMutation = null; guard.Stop(); look.Stop(); }
            }
            Ok(fail == null, fail ?? ""); Ok(blocked, "le altre schede non partono mentre la coda lavora: " + string.Join(" | ", msgs.ToArray())); Ok(active, "stato di lavorazione visibile nella riga");
            Ok(end.Count(x => x.State == QState.Completo) == 3 && File.Exists(Path.Combine(dest, "Scelto a mano.mkv")), "tre completi, compreso quello scelto a mano: " + string.Join(" | ", end.Select(x => x.State + " " + x.Message).ToArray()));
        }

        // Eseguibile vero: coda gia' salvata con un job rimasto "in conversione", avvio con --riprendi-coda, chiusura normale.
        static void T_QExe(string name)
        {
            string d = Dir(name), cfg = ConvCfg(d), a, b;
            using (Q q = new Q(d)) { a = q.Add(q.Disc("Uno", Small())); b = q.Add(q.Disc("Due", Small())); q.Store.SetReserve(1 << 20); q.Store.Update(a, x => { x.State = QState.Conversione; x.AttemptId = Guid.NewGuid().ToString("N"); }); }
            ProcessStartInfo psi = new ProcessStartInfo(ConvExe, "--settings \"" + cfg + "\" --riprendi-coda") { UseShellExecute = false }; psi.EnvironmentVariables["PATH"] = "";
            using (Process p = Process.Start(psi))
            {
                string file = Path.Combine(d, "config", "coda.json"), t = ""; Stopwatch w = Stopwatch.StartNew();
                while (w.ElapsedMilliseconds < 60000 && !p.HasExited) { Thread.Sleep(100); try { t = File.ReadAllText(file); } catch (IOException) { continue; } if (t.Split(new[] { "\"Stato\": \"completo\"" }, StringSplitOptions.None).Length == 3) break; }
                Thread.Sleep(600); Ok(!p.HasExited, "l'app resta aperta a coda finita"); p.CloseMainWindow(); bool closed = p.WaitForExit(20000); if (!closed) p.Kill(); Ok(closed, "chiusura normale, nessuna finestra di dialogo in attesa"); Eq(0, p.ExitCode, "codice di uscita");
            }
            using (Q q = new Q(d)) { q.Is(a, QState.Completo); q.Is(b, QState.Completo); Eq(2, Directory.GetFiles(q.Dest, "*.mkv").Length, "due file dall'eseguibile"); Ok(Directory.GetFiles(q.S.ReportsDir, "riepilogo-coda-*.txt").Length == 1, "riepilogo scritto"); }
        }
    }
}

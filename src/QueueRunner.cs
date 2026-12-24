// Esecuzione della coda: UN solo thread di lavoro, un job alla volta, nessuna finestra di dialogo.
// Il motore si raggiunge solo attraverso IQueueEngine (stesse chiamate usate dalle altre schede): una correzione
// del motore non richiede modifiche qui. L'esito non si basa su quanto dichiarato in memoria ma su report e file
// riletti dal disco, e la stessa regola vale quando si riprende dopo una chiusura o un crash.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace Brs
{
    public interface IQueueEngine
    {
        AnalysisResult AnalyzeDisc(Settings s, string root, CancelFlag c, JobState st);
        JobResult RunDisc(Settings s, JobRequest r, CancelFlag c, JobState st);
        MediaInfo ProbeFile(string path, CancelFlag c);
        ConvPlan PlanFile(MediaInfo mi, ConvPreset p);
        ConvResult RunFile(Settings s, ConvRequest r, CancelFlag c, JobState st);
    }

    public class BuiltInEngine : IQueueEngine
    {
        public virtual AnalysisResult AnalyzeDisc(Settings s, string root, CancelFlag c, JobState st) { return Analyzer.Analyze(s, root, c, st); }
        public virtual JobResult RunDisc(Settings s, JobRequest r, CancelFlag c, JobState st) { return Jobs.Run(s, r, c, st); }
        public virtual MediaInfo ProbeFile(string path, CancelFlag c) { return Conv.Probe(path, c); }
        public virtual ConvPlan PlanFile(MediaInfo mi, ConvPreset p) { return Conv.Plan(mi, p); }
        public virtual ConvResult RunFile(Settings s, ConvRequest r, CancelFlag c, JobState st) { return Conv.Run(s, r, c, st); }
    }

    // Prove su disco di un tentativo: report del motore (cercato per identificativo) e file che dichiara di avere prodotto.
    public class QueueProof
    {
        public bool Found, Published;
        public string Status = "", File = "", Json = "", Txt = "", Sha = "";
        public long Bytes;
        public List<string> Reasons = new List<string>();

        public static QueueProof Read(string reportsDir, string attemptId)
        {
            QueueProof p = new QueueProof();
            if (string.IsNullOrEmpty(attemptId) || !Directory.Exists(reportsDir)) return p;
            foreach (string f in Directory.GetFiles(reportsDir, "*-" + attemptId.Substring(0, 8) + ".json"))
            {
                object j;
                try { j = Brs.Json.Parse(System.IO.File.ReadAllText(f, Encoding.UTF8)); }
                catch (Exception ex) { if (!(ex is IOException || ex is ArgumentException || ex is InvalidOperationException || ex is UnauthorizedAccessException)) throw; continue; }   // report troncato: come se non ci fosse
                if (Brs.Json.Str(j, "JobId") != attemptId) continue;
                p.Found = true; p.Json = f; p.Txt = Path.ChangeExtension(f, ".txt");
                p.Status = Brs.Json.Str(j, "Status"); p.Published = object.Equals(Brs.Json.Get(j, "Published"), true);
                p.File = p.Published ? Brs.Json.Str(j, "FinalPath") : Brs.Json.Str(j, "UnverifiedCopy");
                p.Bytes = (long)Brs.Json.Dbl(j, "OutputBytes", 0); p.Sha = Brs.Json.Str(j, "OutputSha256");
                p.Reasons = Brs.Json.Arr(j, "Reasons").Select(x => Convert.ToString(x)).ToList();
                return p;
            }
            return p;
        }

        // Completo / NON verificato solo se report e file ci sono davvero e coincidono; altrimenti Errore con il motivo.
        public QState Verdict(QueueJob job, out string message)
        {
            if (!Found) { message = "Report del tentativo mancante o illeggibile: esito non dimostrabile, il job non è considerato riuscito."; return QState.Errore; }
            bool declared = Published ? Status == "Verificato" : Status == "Non verificabile" && File.Length > 0;
            if (!declared) { message = Status + ": " + (Reasons.Count > 0 ? string.Join(" ", Reasons.Take(3).ToArray()) : "nessun file pubblicato."); return QState.Errore; }
            if (File.Length == 0 || !System.IO.File.Exists(File)) { message = "Il report dichiara un file che non esiste: " + File; return QState.Errore; }
            if (!PathUtil.IsInside(Path.GetDirectoryName(File), job.Destination)) { message = "Il report indica un file fuori dalla destinazione: " + File; return QState.Errore; }
            long len = new FileInfo(File).Length;
            if (Bytes <= 0 || len != Bytes) { message = "Dimensione del file diversa dal report (" + len + " invece di " + Bytes + " byte): " + File; return QState.Errore; }
            if (!System.IO.File.Exists(Txt)) { message = "Report di testo mancante accanto al JSON: esito non considerato completo. File: " + File; return QState.Errore; }
            if (Published) { message = "Verificato e pubblicato: " + File; return QState.Completo; }
            if (!System.IO.File.Exists(Path.ChangeExtension(File, ".report.txt"))) { message = "Copia NON VERIFICATA senza il suo report accanto: " + File; return QState.Errore; }
            message = "Dolby Vision ricavato, non certificabile: copia separata in " + File;
            return QState.NonVerificato;
        }
    }

    public class QueueRunner
    {
        class Decision : Exception   // esito dell'analisi che ferma questo job (non la coda)
        {
            public readonly QState State;
            public Decision(QState s, string m) : base(m) { State = s; }
        }
        class StopQueue : Exception { public StopQueue(string m) : base(m) { } }

        class Prepared
        {
            public Title Title; public MediaInfo Info; public ConvPlan Plan; public ConvPreset Preset;
            public bool Derived, AddAc3; public long Need; public string Note = "";
        }

        public readonly QueueStore Store;
        readonly Settings settings;
        readonly IQueueEngine engine;
        public Func<string, long> FreeBytes = Disk.FreeBytes;   // sostituibile nei test

        readonly object gate = new object();
        Thread worker;
        bool analyzeOnly;
        int wake;   // richiesta arrivata mentre il thread sta finendo: 1 = analisi, 2 = conversioni
        volatile bool pause;
        CancelFlag cancel = new CancelFlag();

        // stato mostrato dalla finestra
        JobState current; string currentId = ""; bool converting;
        readonly Queue<string> uiLog = new Queue<string>();
        StreamWriter jobLog;
        readonly object logLock = new object();
        public string LastStop = "", LastSummary = "";
        readonly List<string> done = new List<string>();

        [DllImport("kernel32.dll")]
        static extern uint SetThreadExecutionState(uint flags);

        public QueueRunner(QueueStore store, Settings s, IQueueEngine e = null)
        {
            Store = store; settings = s; engine = e ?? new BuiltInEngine();
            if (Store.Owned) Recover();
        }

        public bool IsRunning { get { lock (gate) return worker != null; } }
        public bool IsConverting { get { lock (gate) return worker != null && !analyzeOnly; } }
        public bool PauseRequested { get { return pause; } set { pause = value; } }
        public string CurrentId { get { lock (gate) return currentId; } }
        public string CurrentPhase { get { JobState s = current; return s == null ? "" : s.Phase; } }
        public double CurrentProgress { get { JobState s = current; return s == null ? -1 : s.Progress; } }
        public string[] DrainUiLog() { lock (logLock) { string[] r = uiLog.ToArray(); uiLog.Clear(); return r; } }

        // ---------------------------------------------------------------- ripresa dopo chiusura o crash
        void Recover()
        {
            foreach (QueueJob j in Store.Snapshot().Where(x => QStates.Active(x.State)))
            {
                if (j.State == QState.Analisi && j.AttemptId.Length == 0) { Store.Update(j.Id, x => { x.State = QState.InAttesa; x.Message = "Analisi interrotta: verrà ripetuta."; }); continue; }
                QueueProof p = QueueProof.Read(settings.GetReportsDir(), j.AttemptId);
                string msg; QState v = p.Verdict(j, out msg);
                List<string> left = NewTemps(j);
                Store.Update(j.Id, x =>
                {
                    x.Leftovers = left;
                    if (QStates.Finished(v))
                    {
                        // report e file ci sono, ma dopo un'interruzione il contenuto si ricontrolla prima di dichiarare l'esito
                        x.State = QState.InAttesa; x.RecoverCheck = true; x.ReportJson = p.Json; x.ReportTxt = p.Txt; x.OutputPath = p.File; x.OutputBytes = p.Bytes;
                        x.Message = "Interrotto a lavoro finito: il file verrà riletto e confrontato con il report prima di dichiarare l'esito.";
                    }
                    else if (p.Found && p.Status != "Annullato") { x.State = v; x.Message = msg; x.ReportJson = p.Json; x.ReportTxt = p.Txt; }
                    else if (x.Interruptions + 1 >= 3) { x.Interruptions++; x.State = QState.Errore; x.Message = "Interrotto " + x.Interruptions + " volte senza arrivare in fondo: controllare log e sorgente, poi rimettere in attesa."; }
                    else { x.Interruptions++; x.State = QState.InAttesa; x.Analyzed = false; x.Message = "Interrotto prima della fine (chiusura o crash): nessun esito, verrà rifatto dall'inizio."; }
                    if (left.Count > 0) x.Message += " Temporanei rimasti: " + left.Count + " (usare \"Pulisci temporanei\").";
                });
            }
        }

        static IEnumerable<string> Temps(string dest)
        {
            try { return Directory.Exists(dest) ? Directory.GetDirectories(dest, ".brs-tmp-*").Select(Path.GetFileName).ToList() : new List<string>(); }
            catch (Exception ex) { if (!(ex is IOException || ex is UnauthorizedAccessException)) throw; return new List<string>(); }
        }

        static List<string> NewTemps(QueueJob j) { return Temps(j.Destination).Where(x => !j.TempBefore.Contains(x)).Select(x => Path.Combine(j.Destination, x)).ToList(); }

        // Solo su richiesta: rimuove i temporanei nati durante un tentativo interrotto, mai se qualcuno li sta usando.
        public int CleanLeftovers(string id, List<string> problems)
        {
            int n = 0;
            QueueJob j = Store.Get(id);
            if (j == null || QStates.Active(j.State)) return 0;
            List<string> keep = new List<string>();
            foreach (string d in j.Leftovers)
            {
                try
                {
                    if (!Directory.Exists(d)) continue;
                    foreach (string f in Directory.GetFiles(d)) using (new FileStream(f, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
                    Jobs.RemoveOwnTemp(d, j.Destination); n++;
                }
                catch (Exception ex) { if (!(ex is IOException || ex is UnauthorizedAccessException)) throw; keep.Add(d); problems.Add(d + ": " + ex.Message); }
            }
            Store.Update(id, x => { x.Leftovers = keep; if (keep.Count == 0) x.Message = x.Message.Replace(" (usare \"Pulisci temporanei\")", " (rimossi)"); });
            return n;
        }

        // ---------------------------------------------------------------- comandi
        public void StartAnalysis() { Start(true); }
        public void Start() { Start(false); }

        void Start(bool onlyAnalysis)
        {
            lock (gate)
            {
                if (worker != null) { wake = Math.Max(wake, onlyAnalysis ? 1 : 2); if (!onlyAnalysis) { pause = false; analyzeOnly = false; } return; }   // un solo worker: al massimo prosegue con le conversioni
                wake = 0; analyzeOnly = onlyAnalysis; pause = false; cancel = new CancelFlag(); LastStop = ""; done.Clear();
                if (!onlyAnalysis) LastSummary = "";
                worker = new Thread(Loop) { IsBackground = true, Name = "coda" };
                worker.Start();
            }
        }

        public void Cancel() { lock (gate) { wake = 0; if (worker != null) cancel.Cancel(); } }
        public bool Wait(int ms) { Thread w; lock (gate) w = worker; return w == null || w.Join(ms); }

        void Loop()
        {
            string stop = "";
            bool ranConversions = false;
            SetThreadExecutionState(0x80000001);   // il PC non va in sospensione mentre la coda lavora
            try
            {
                Recover();   // qui nessun job puo' essere davvero attivo: se c'e' e' rimasto da un arresto (es. coda non salvabile)
                while (true)
                {
                    bool only;
                    lock (gate) { only = analyzeOnly; wake = 0; }
                    if (!only) ranConversions = true;
                    if (cancel.IsCancelled) { stop = "Annullata: il job interrotto è di nuovo in attesa e la coda può riprendere."; break; }
                    if (pause && !only) { stop = "In pausa dopo il job corrente."; break; }
                    QueueJob j = Store.Take(only);
                    if (j == null)
                    {
                        lock (gate) { if (wake != 0 || analyzeOnly != only) continue; }
                        if (!only) stop = "Coda terminata.";
                        break;
                    }
                    Process(j, only);
                }
            }
            catch (StopQueue ex) { stop = "Coda fermata: " + ex.Message; }
            catch (Exception ex) { stop = "Coda fermata per un errore: " + PathUtil.DescribeIo(ex); }
            finally
            {
                CloseLog();
                SetThreadExecutionState(0x80000000);
                // a coda ferma nessuna riga deve restare "in corso": se il salvataggio non riesce nemmeno ora, ci pensa il prossimo avvio
                try { Recover(); } catch (Exception ex) { stop += " Stato non aggiornato: " + ex.Message; }
                if (ranConversions && done.Count > 0) { try { WriteSummary(stop); } catch (Exception ex) { stop += " Riepilogo non scritto: " + ex.Message; } }
                if (stop.Length > 0) Ui(stop);
                lock (gate) { int again = wake; LastStop = stop; EndWorker(); if (again != 0) Start(again == 1); }
            }
        }

        void EndWorker() { if (worker == Thread.CurrentThread) worker = null; current = null; currentId = ""; }

        void Ui(string l) { lock (logLock) { uiLog.Enqueue(l); while (uiLog.Count > 5000) uiLog.Dequeue(); } }

        // Unico consumatore del registro del motore: alimenta insieme file di log e finestra.
        void Pump(JobState st)
        {
            lock (logLock)
                foreach (string l in st.DrainLog(100000)) { uiLog.Enqueue(l); if (jobLog != null) { try { jobLog.WriteLine(l); } catch (IOException) { } } }
            if (!converting) return;
            string ph = st.Phase;
            if (ph.StartsWith("Rilettura") || ph.StartsWith("Prova di decodifica") || ph.StartsWith("Pubblicazione") || ph.StartsWith("Copia separata")) Store.SetVolatile(currentId, QState.Verifica);
        }

        void CloseLog() { lock (logLock) { if (jobLog != null) { try { jobLog.Dispose(); } catch (IOException) { } jobLog = null; } } }

        string OpenLog(QueueJob j)
        {
            string n = PathUtil.SafeFileName(j.DisplaySource); if (n.Length > 50) n = n.Substring(0, 50).Trim();
            string p = Path.Combine(settings.GetReportsDir(), "coda-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + n + "-" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".log.txt");
            lock (logLock) jobLog = new StreamWriter(new FileStream(p, FileMode.CreateNew, FileAccess.Write, FileShare.Read), new UTF8Encoding(true)) { AutoFlush = true };
            return p;
        }

        // ---------------------------------------------------------------- un job
        void Process(QueueJob j, bool only)
        {
            JobState st = new JobState();
            lock (gate) { current = st; currentId = j.Id; converting = false; }
            string log = "";
            using (Timer pump = new Timer(delegate { Pump(st); }, null, 200, 200))
            {
                try
                {
                    if (!only)
                    {
                        log = OpenLog(j);
                        st.AddLog("Job della coda: " + j.Source); st.AddLog("Profilo: " + QProfiles.Label(j.Profile) + "; destinazione: " + j.Destination);
                        Store.Update(j.Id, x => { x.LogPath = log; x.StartedAt = DateTime.Now.ToString("s"); x.EndedAt = ""; });
                        if (j.RecoverCheck) { Recheck(j, st); return; }
                    }
                    Prepared p;
                    try { p = Prepare(j, st); }
                    catch (OperationCancelled) { throw; }
                    catch (Decision) { throw; }
                    catch (QueueException) { throw; }
                    catch (Exception ex) { throw new Decision(QState.Errore, "Analisi non riuscita: " + ex.Message); }
                    if (only) { Store.Update(j.Id, x => { x.State = QState.InAttesa; x.Analyzed = true; x.Message = p.Note; }); return; }
                    j = Store.Get(j.Id);
                    Execute(j, p, st);
                }
                catch (OperationCancelled) { if (!only) done.Add(j.Id); Store.Update(j.Id, x => { x.State = QState.InAttesa; x.Message = "Annullato dall'utente: verrà rifatto alla ripresa."; }); }
                catch (Decision d)
                {
                    st.AddLog(QStates.Label(d.State) + ": " + d.Message);
                    Finish(j.Id, d.State, d.Message, only);
                }
                finally
                {
                    using (ManualResetEvent idle = new ManualResetEvent(false)) { if (pump.Dispose(idle)) idle.WaitOne(5000); }
                    Pump(st); CloseLog();
                    lock (gate) { current = null; currentId = ""; converting = false; }
                }
            }
        }

        void Finish(string id, QState s, string message, bool only)
        {
            Store.Update(id, x => { x.State = s; x.Message = message; x.EndedAt = DateTime.Now.ToString("s"); if (only) x.Analyzed = true; });
            if (!only) done.Add(id);
            QueueJob j = Store.Get(id);
            Ui(QStates.Label(s) + " - " + (j == null ? "" : j.DisplaySource) + ": " + message);
        }

        Prepared Prepare(QueueJob j, JobState st)
        {
            if (j.Kind == QueueJob.Iso)
                throw new Decision(QState.DaPreparare, "Immagine ISO: il programma non legge le ISO direttamente. Aprirla in Windows (doppio clic) e aggiungere l'unità creata, oppure copiarne la cartella BDMV già leggibile.");
            return j.Kind == QueueJob.File ? PrepareFile(j, st) : PrepareDisc(j, st);
        }

        Prepared PrepareDisc(QueueJob j, JobState st)
        {
            if (!Directory.Exists(j.Source)) throw new Decision(QState.Errore, "Sorgente non raggiungibile: " + j.Source);
            if (!Directory.Exists(Path.Combine(j.Source, "BDMV", "PLAYLIST"))) throw new Decision(QState.Errore, "La cartella non contiene BDMV\\PLAYLIST: " + j.Source);
            AnalysisResult a = engine.AnalyzeDisc(settings, j.Source, cancel, st);
            if (cancel.IsCancelled) throw new OperationCancelled();   // l'analisi annullata ritorna un elenco parziale: non va usato
            SourceInfo src = a.Sources.Count == 1 ? a.Sources[0] : null;
            if (src == null) throw new Decision(QState.Errore, "Struttura del disco non leggibile. " + string.Join(" ", a.Warnings.Take(3).ToArray()));
            if (src.Problems.Count > 0 || src.Titles.Count == 0) throw new Decision(QState.Errore, "Disco non analizzabile: " + (src.Problems.Count > 0 ? string.Join("; ", src.Problems.Take(3).ToArray()) : "nessuna playlist."));
            List<QueueCandidate> cands = src.Titles.Select(QueueMain.Candidate).ToList();
            Store.Update(j.Id, x => { x.Candidates = cands; });
            if (src.Titles.All(t => t.Flags.Encrypted)) throw new Decision(QState.Errore, "Sorgente cifrata: non viene letta né sbloccata. Serve una copia già leggibile.");

            Title title; string origin, why;
            if (j.PlaylistOrigin == "utente")
            {
                title = src.Titles.FirstOrDefault(t => string.Equals(t.Name, j.Playlist, StringComparison.OrdinalIgnoreCase));
                if (title == null) throw new Decision(QState.DaDecidere, "La playlist scelta (" + j.Playlist + ") non esiste in questo disco: sceglierne un'altra.");
                origin = "utente"; why = "scelta dall'utente";
            }
            else
            {
                title = QueueMain.Choose(settings, src.Titles, out origin, out why);
                if (title == null) throw new Decision(QState.DaDecidere, why);
            }
            string sig = QueueMain.Signature(title);
            if (j.Fingerprint.Length > 0 && j.Fingerprint != sig) throw new Decision(QState.DaDecidere, "Il contenuto della playlist " + title.Name + " è diverso da quello scelto in precedenza: scegliere di nuovo la playlist.");
            st.AddLog("Playlist " + title.Name + ": " + why);
            if (title.Flags.Encrypted) throw new Decision(QState.Errore, "Sorgente cifrata: non viene letta né sbloccata. Serve una copia già leggibile.");
            if (title.Blockers.Count > 0) throw new Decision(QState.Errore, "Playlist " + title.Name + " non supportata: " + string.Join("; ", title.Blockers.Distinct().Take(4).ToArray()));

            Prepared p = new Prepared { Title = title, Need = title.EstimatedBytes };
            List<string> notes = new List<string>();
            Title work = title;
            if (j.Profile == QProfiles.Jellyfin)
            {
                string def = j.DefaultAudio; List<string> keys = j.TrackKeys;
                if (keys == null) keys = Compat.DefaultSelection(title, out def);
                else
                {
                    string[] missing = keys.Where(k => !title.Tracks.Any(t => t.Key == k)).ToArray();
                    if (missing.Length > 0) throw new Decision(QState.DaDecidere, "Tracce scelte non presenti nella playlist " + title.Name + ": " + string.Join(", ", missing) + ".");
                }
                List<string> cb = new List<string>();
                work = Compat.Build(title, keys, def, cb);
                if (cb.Count > 0) throw new Decision(QState.Errore, "Profilo Jellyfin non applicabile: " + string.Join("; ", cb.ToArray()));
            }
            else if (Jobs.HasDerivedDovi(title))
            {
                if (!j.AllowUnverified) throw new Decision(QState.DaDecidere, "Dolby Vision ricavato, non certificabile: per procedere consentire la copia separata in \"" + Jobs.UnverifiedFolder + "\".");
                p.Derived = true; notes.Add("Dolby Vision ricavato: uscita solo in \"" + Jobs.UnverifiedFolder + "\"");
            }
            if (j.Ac3Ita)
            {
                string no;
                if (Ac3Option.Available(work, out no) != null) { p.AddAc3 = true; if (title.Duration > 0) p.Need += (long)(title.Duration * Ac3Option.Kbps * 1000 / 8); }
                else notes.Add("AC-3 italiano non aggiunto: " + no);
            }
            string name = j.OutputName;
            if (j.NameAuto) name = Store.UniqueName(j, DiscName(j.Source, title), p.Derived);
            Store.Update(j.Id, x =>
            {
                x.Playlist = title.Name; x.PlaylistOrigin = origin; x.Fingerprint = sig; x.OutputName = name;
                x.Summary = title.Name + ", " + PathUtil.Duration(title.Duration) + ", " + title.Chapters.Count + " capitoli, " + title.Tracks.Count + " tracce, circa " + PathUtil.Bytes(title.EstimatedBytes) + " (" + why + ")";
            });
            p.Note = string.Join(". ", notes.ToArray());
            return p;
        }

        // Come il nome proposto dalla scheda Blu-ray; per un'unita' (es. ISO montata) si usa la lettera.
        static string DiscName(string source, Title t)
        {
            if (Path.GetFileName(source.TrimEnd('\\')).Length > 0) return Jobs.DefaultOutputName(t);
            return PathUtil.SafeFileName("Disco " + source.Substring(0, 1) + " - " + Path.GetFileNameWithoutExtension(t.Name));
        }

        Prepared PrepareFile(QueueJob j, JobState st)
        {
            if (!File.Exists(j.Source)) throw new Decision(QState.Errore, "File sorgente non raggiungibile: " + j.Source);
            ConvPreset preset;
            if (!Conv.TryPreset(j.Profile, out preset)) throw new Decision(QState.Errore, "Profilo non valido per un file video: " + j.Profile);
            Tools.Phase(st, "Analisi: " + j.Source);
            MediaInfo mi = engine.ProbeFile(j.Source, cancel);
            if (cancel.IsCancelled) throw new OperationCancelled();
            if (mi.Encrypted) throw new Decision(QState.Errore, "File cifrato o protetto: non viene letto né sbloccato.");
            ConvPlan plan = engine.PlanFile(mi, preset);
            if (plan.Blockers.Count > 0) throw new Decision(QState.Errore, "Conversione non possibile: " + string.Join("; ", plan.Blockers.Distinct().Take(4).ToArray()));
            string name = j.NameAuto ? Store.UniqueName(j, PathUtil.SafeFileName(Conv.DefaultName(j.Source, preset)), false) : j.OutputName;
            List<string> ex = plan.Exclusions.Distinct().ToList();
            Store.Update(j.Id, x =>
            {
                x.OutputName = name; x.Exclusions = ex;
                x.Summary = Sniff.ContainerName(mi.Container) + (mi.DurationSec > 0 ? ", " + PathUtil.Duration(mi.DurationSec) : "") + ", " + mi.Media.Count() + " tracce, " + PathUtil.Bytes(mi.FileBytes);
            });
            string[] open = ex.Where(x => !j.AcceptedExclusions.Contains(x)).ToArray();
            if (open.Length > 0) throw new Decision(QState.DaDecidere, "Con questo profilo alcuni dati non verrebbero trasferiti: confermarli in \"Modifica\" o cambiare profilo. " + string.Join("; ", open));
            return new Prepared { Info = mi, Plan = plan, Preset = preset, Need = plan.EstimatedBytes };
        }

        void Preflight(QueueJob j, Prepared p)
        {
            if (j.Destination.Length == 0) throw new Decision(QState.DaDecidere, "Destinazione non impostata.");
            if (!Directory.Exists(j.Destination)) throw new Decision(QState.Errore, "Destinazione non raggiungibile: " + j.Destination);
            string outp = QueuePaths.ExpectedOutput(j, p.Derived);
            if (File.Exists(outp) || Directory.Exists(outp))
                throw new Decision(QState.DaDecidere, "Esiste già un file con il nome di uscita: " + outp + ". Non viene sovrascritto né duplicato: cambiare nome o destinazione, oppure rimuovere il job.");
            long free = FreeBytes(j.Destination), need = p.Need + Store.ReserveBytes;
            if (free < 0) throw new StopQueue("spazio libero non determinabile in " + j.Destination + ". Nessun file creato.");
            if (free < need) throw new StopQueue("spazio insufficiente in " + j.Destination + ": servono circa " + PathUtil.Bytes(p.Need) + " più " + PathUtil.Bytes(Store.ReserveBytes) + " di riserva, disponibili " + PathUtil.Bytes(free) + ". Nessun file creato.");
        }

        void Execute(QueueJob j, Prepared p, JobState st)
        {
            // il Dolby Vision ricavato puo' emergere solo con la lettura piu' profonda fatta dal motore: in quel caso si riprova UNA volta
            for (int attempt = 0; ; attempt++)
            {
                try { Preflight(j, p); }
                catch (StopQueue ex)
                {
                    st.AddLog("Coda fermata: " + ex.Message); done.Add(j.Id);
                    Store.Update(j.Id, x => { x.State = QState.InAttesa; x.Message = "In attesa: " + ex.Message; });
                    throw;
                }
                string aid = Guid.NewGuid().ToString("N");
                List<string> before = Temps(j.Destination).ToList();
                // il tentativo si registra PRIMA di partire: dopo un crash si sa quale report cercare
                Store.Update(j.Id, x => { x.State = QState.Conversione; x.AttemptId = aid; x.TempBefore = before; x.Message = p.Note; x.OutputPath = ""; x.OutputBytes = 0; x.ReportJson = ""; x.ReportTxt = ""; x.EngineStatus = ""; });
                converting = true;
                string status; List<string> reasons;
                if (j.Kind == QueueJob.File)
                {
                    ConvRequest q = new ConvRequest { Id = aid, Source = j.Source, Destination = j.Destination, OutputName = j.OutputName, Preset = p.Preset, AcceptExclusions = p.Plan.NeedsConsent };
                    try { ConvResult r = engine.RunFile(settings, q, cancel, st); status = r.Status; reasons = r.Reasons; }
                    catch (Exception ex) { Broken(ex, st, out status, out reasons); }
                }
                else
                {
                    // l'ambiguita' e' gia' risolta: titolo dimostrato unico/duplicato oppure scelto dall'utente
                    JobRequest q = Jobs.NewRequest(p.Title, j.Destination, j.OutputName, true, true);
                    q.Id = aid; q.Mode = j.Profile == QProfiles.Jellyfin ? "jellyfin" : "archivio";
                    q.AllowUnverifiedCopy = p.Derived; q.AddAc3Ita = p.AddAc3;
                    if (j.TrackKeys != null) { q.CompatKeys = new List<string>(j.TrackKeys); q.CompatDefaultAudio = j.DefaultAudio; }
                    try { JobResult r = engine.RunDisc(settings, q, cancel, st); status = r.Status; reasons = r.Reasons; }
                    catch (Exception ex) { Broken(ex, st, out status, out reasons); }
                    if (attempt == 0 && status == "Bloccato" && j.Profile == QProfiles.Archive && !p.Derived && j.AllowUnverified && reasons.Contains(Jobs.DerivedBlock)) { p.Derived = true; converting = false; continue; }
                }
                converting = false;
                Conclude(j, aid, status, reasons, p.Note);
                return;
            }
        }

        // Eccezione uscita dal motore: riguarda questo job, non la coda. L'esito resta affidato a report e file su disco.
        static void Broken(Exception ex, JobState st, out string status, out List<string> reasons)
        {
            status = ex is OperationCancelled ? "Annullato" : "Errore";
            reasons = new List<string> { PathUtil.DescribeIo(ex) };
            st.AddLog("Eccezione del motore: " + ex);
        }

        void Conclude(QueueJob j, string aid, string status, List<string> reasons, string note)
        {
            string why = string.Join(" ", reasons.Take(3).ToArray());
            QueueProof proof = QueueProof.Read(settings.GetReportsDir(), aid);
            Store.Update(j.Id, x => { x.EngineStatus = status; x.ReportJson = proof.Json; x.ReportTxt = proof.Txt; });
            if (status == "Annullato" || (cancel.IsCancelled && !QStates.Finished(Peek(proof, j)))) throw new OperationCancelled();
            if (status == "Da confermare") throw new Decision(QState.DaDecidere, why);
            string msg; QState v = proof.Verdict(j, out msg);
            if (QStates.Finished(v))
            {
                Store.Update(j.Id, x => { x.OutputPath = proof.File; x.OutputBytes = proof.Bytes; x.Interruptions = 0; });
                Finish(j.Id, v, msg + (note.Length > 0 && v == QState.Completo ? ". " + note : ""), false);
                return;
            }
            bool full = reasons.Any(x => x.Contains("Spazio su disco esaurito")), low = status == "Bloccato" && reasons.Any(x => x.StartsWith("Spazio insufficiente") || x.StartsWith("Spazio libero della destinazione"));
            if (low)
            {
                done.Add(j.Id);
                Store.Update(j.Id, x => { x.State = QState.InAttesa; x.Message = "In attesa: " + why; });
                throw new StopQueue(why);
            }
            Finish(j.Id, QState.Errore, proof.Found || why.Length == 0 ? msg : why + " " + msg, false);
            if (full) throw new StopQueue("disco pieno durante la scrittura in " + j.Destination + ". I job successivi non sono stati avviati.");
        }

        static QState Peek(QueueProof p, QueueJob j) { string m; return p.Verdict(j, out m); }

        // Job interrotto dopo la pubblicazione: si rilegge il file intero prima di dichiararne l'esito.
        void Recheck(QueueJob j, JobState st)
        {
            QueueProof p = QueueProof.Read(settings.GetReportsDir(), j.AttemptId);
            string msg; QState v = p.Verdict(j, out msg);
            if (!QStates.Finished(v)) { Store.Update(j.Id, x => { x.RecoverCheck = false; }); Finish(j.Id, QState.DaDecidere, "Dopo l'interruzione le prove non sono più complete. " + msg, false); return; }
            if (p.Sha.Length == 0)
            {
                Store.Update(j.Id, x => { x.RecoverCheck = false; });
                Finish(j.Id, QState.NonVerificato, "Interrotto a lavoro finito: report e dimensione coincidono, ma questo tipo di report non contiene un'impronta con cui ricontrollare il contenuto. File: " + p.File, false);
                return;
            }
            Store.SetVolatile(j.Id, QState.Verifica);
            CopyResult r = CopyCheck.Run(p.Json, p.File, cancel, st);
            if (r.Status == CopyStatus.Cancelled) throw new OperationCancelled();
            Store.Update(j.Id, x => { x.RecoverCheck = false; });
            if (r.Status == CopyStatus.Identical) Finish(j.Id, v, msg + " (riletto dopo l'interruzione: identico al report)", false);
            else Finish(j.Id, QState.DaDecidere, "Il file prodotto prima dell'interruzione non coincide con il report: " + r.Message + " File: " + p.File, false);
        }

        // ---------------------------------------------------------------- riepilogo
        void WriteSummary(string stop)
        {
            List<QueueJob> all = Store.Snapshot();
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("BluRay Remux Studio - Riepilogo della coda");
            sb.AppendLine("Data: " + DateTime.Now.ToString("s"));
            sb.AppendLine("Fine esecuzione: " + stop);
            sb.AppendLine();
            sb.AppendLine("Totale in coda: " + all.Count);
            foreach (IGrouping<QState, QueueJob> g in all.GroupBy(x => x.State).OrderBy(x => (int)x.Key)) sb.AppendLine("  " + QStates.Label(g.Key) + ": " + g.Count());
            sb.AppendLine();
            sb.AppendLine("Job trattati in questa esecuzione:");
            foreach (string id in done.Distinct())
            {
                QueueJob j = all.FirstOrDefault(x => x.Id == id);
                if (j == null) continue;
                sb.AppendLine();
                sb.AppendLine("[" + QStates.Label(j.State).ToUpperInvariant() + "] " + j.Source);
                sb.AppendLine("  Profilo: " + QProfiles.Label(j.Profile) + (j.Playlist.Length > 0 ? "; playlist " + j.Playlist : ""));
                sb.AppendLine("  " + j.Message);
                if (j.OutputPath.Length > 0) sb.AppendLine("  File: " + j.OutputPath + " (" + j.OutputBytes + " byte)");
                if (j.ReportTxt.Length > 0) sb.AppendLine("  Report: " + j.ReportTxt);
                if (j.LogPath.Length > 0) sb.AppendLine("  Log: " + j.LogPath);
            }
            sb.AppendLine();
            sb.AppendLine("\"Completo\" = file riletto e verificato dal programma, con report presente. Non certifica il Dolby Vision né la riproduzione su un apparecchio.");
            string p = Path.Combine(settings.GetReportsDir(), "riepilogo-coda-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N").Substring(0, 6) + ".txt");
            using (StreamWriter w = new StreamWriter(new FileStream(p, FileMode.CreateNew, FileAccess.Write), new UTF8Encoding(true))) w.Write(sb.ToString());
            LastSummary = p;
        }
    }
}

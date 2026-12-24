// Scheda "Coda di conversione": aggiunta di molte sorgenti, impostazioni per riga, avvio in background, pausa,
// annullamento e ripresa. Durante il lavoro non si apre nessuna finestra: stati, motivi e registro stanno nella scheda.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace Brs
{
    public class QueuePanel : UserControl
    {
        readonly MainForm owner;
        public readonly QueueStore Store;
        public readonly QueueRunner Runner;
        public ListView List;
        public TextBox TxtDest, LogBox;
        public ComboBox CmbProfile;
        public CheckBox ChkRecursive, ChkAc3, ChkUnverified, ChkPause;
        public NumericUpDown NumReserve;
        public Button BtnFiles, BtnFolders, BtnImport, BtnExport, BtnDest, BtnApply, BtnStart, BtnCancel, BtnEdit, BtnRetry, BtnRemove, BtnUp, BtnDown, BtnReport, BtnLog, BtnSummary, BtnClean;
        public Label LblStatus, LblTotals;
        public ProgressBar Progress;
        readonly System.Windows.Forms.Timer timer;
        Thread scan; CancelFlag scanCancel; volatile Action scanDone;
        long shown = -1; bool analysisWanted, wasRunning;
        public bool AutoResume;                 // --riprendi-coda
        public event Action Idle;               // coda ferma dopo un'esecuzione (usato dai test)

        static Button Btn(string t, int w) { return new Button { Text = t, Width = w, Height = 28 }; }
        static Label Lbl(string t) { return new Label { Text = t, AutoSize = true, Margin = new Padding(3, 8, 3, 3) }; }
        static FlowLayoutPanel Row(params Control[] c) { FlowLayoutPanel p = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, WrapContents = true }; p.Controls.AddRange(c); return p; }

        public QueuePanel(MainForm owner, string queuePath, IQueueEngine engine = null)
        {
            this.owner = owner;
            Store = new QueueStore(queuePath);
            Runner = new QueueRunner(Store, owner.Settings, engine);
            Dock = DockStyle.Fill;
            TableLayoutPanel root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 7 };
            for (int i = 0; i < 7; i++) root.RowStyles.Add(i == 2 ? new RowStyle(SizeType.Percent, 70) : i == 6 ? new RowStyle(SizeType.Percent, 30) : new RowStyle(SizeType.AutoSize));

            BtnFolders = Btn("Aggiungi cartelle...", 140); BtnFiles = Btn("Aggiungi file...", 120); BtnImport = Btn("Importa coda...", 120); BtnExport = Btn("Esporta coda...", 120);
            ChkRecursive = new CheckBox { Text = "Cerca anche nelle sottocartelle", AutoSize = true, Checked = true, Margin = new Padding(8, 7, 3, 3) };
            root.Controls.Add(Row(BtnFolders, BtnFiles, ChkRecursive, BtnImport, BtnExport, Lbl("oppure trascina qui cartelle e file")));

            TxtDest = new TextBox { Width = 330, Text = owner.Settings.Destination, Margin = new Padding(3, 5, 3, 3) }; BtnDest = Btn("Sfoglia...", 80);
            CmbProfile = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 240, Margin = new Padding(3, 5, 3, 3) };
            foreach (string p in QProfiles.All) CmbProfile.Items.Add(QProfiles.Label(p));
            CmbProfile.SelectedIndex = 0;
            ChkAc3 = new CheckBox { Text = "AC-3 italiano aggiuntivo, se possibile", AutoSize = true, Margin = new Padding(8, 7, 3, 3) };
            ChkUnverified = new CheckBox { Text = "DV ricavato → \"" + Jobs.UnverifiedFolder + "\"", AutoSize = true, Checked = true, Margin = new Padding(8, 7, 3, 3) };
            BtnApply = Btn("Applica alle righe selezionate", 190);
            NumReserve = new NumericUpDown { Minimum = 0, Maximum = 2000, Width = 60, Value = Math.Min(2000, Store.ReserveBytes >> 30), Margin = new Padding(3, 5, 3, 3) };
            root.Controls.Add(Row(Lbl("Destinazione:"), TxtDest, BtnDest, Lbl("Profilo:"), CmbProfile, ChkAc3, ChkUnverified, BtnApply, Lbl("Riserva di spazio (GB):"), NumReserve));

            List = new BufferedList { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, MultiSelect = true, HideSelection = false, AllowDrop = true, ShowItemToolTips = true };
            string[] cols = { "#", "Stato", "Avanz.", "Sorgente", "Playlist", "Profilo", "Nome di uscita", "Destinazione", "Dettagli" };
            int[] w = { 34, 100, 55, 190, 85, 150, 170, 160, 480 };
            for (int i = 0; i < cols.Length; i++) List.Columns.Add(cols[i], w[i]);
            root.Controls.Add(List);

            BtnStart = Btn("Avvia / riprendi coda", 160); BtnCancel = Btn("Annulla", 80);
            ChkPause = new CheckBox { Text = "Pausa dopo il job corrente", Appearance = Appearance.Button, AutoSize = false, Width = 175, Height = 28, TextAlign = ContentAlignment.MiddleCenter };
            BtnEdit = Btn("Modifica / scegli playlist...", 180); BtnRetry = Btn("Rimetti in attesa", 120); BtnRemove = Btn("Togli righe", 90); BtnUp = Btn("▲", 32); BtnDown = Btn("▼", 32);
            BtnReport = Btn("Report", 70); BtnLog = Btn("Log", 55); BtnSummary = Btn("Riepilogo", 85); BtnClean = Btn("Pulisci temporanei", 130);
            root.Controls.Add(Row(BtnStart, ChkPause, BtnCancel, BtnEdit, BtnRetry, BtnRemove, BtnUp, BtnDown, BtnReport, BtnLog, BtnSummary, BtnClean));

            Progress = new ProgressBar { Width = 260, Height = 20, Margin = new Padding(6, 6, 3, 3) };
            LblTotals = Lbl("");
            root.Controls.Add(Row(Progress, LblTotals));
            LblStatus = new Label { AutoSize = true, Margin = new Padding(6, 4, 3, 4), Text = "Aggiungi le sorgenti: verranno analizzate da sole. Le conversioni partono solo con Avvia." };
            root.Controls.Add(LblStatus);
            LogBox = new TextBox { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Font = new Font("Consolas", 8.5f) };
            GroupBox g = new GroupBox { Text = "Registro della coda", Dock = DockStyle.Fill }; g.Controls.Add(LogBox);
            root.Controls.Add(g);
            Controls.Add(root);

            foreach (string n in Store.LoadNotes) LogLine(n);
            if (Store.LockProblem.Length > 0) { LogLine(Store.LockProblem); LblStatus.Text = Store.LockProblem; }

            BtnFolders.Click += delegate { string[] p = FolderPicker.Pick(this); if (p != null) AddSources(p); };
            BtnFiles.Click += delegate
            {
                using (OpenFileDialog d = new OpenFileDialog { Multiselect = true, Title = "Scegli uno o più file video", Filter = "Video e immagini ISO|" + string.Join(";", QueueScan.VideoExtensions.Select(x => "*" + x).ToArray()) + ";*.iso|Tutti i file|*.*" })
                    if (d.ShowDialog(this) == DialogResult.OK) AddSources(d.FileNames);
            };
            BtnImport.Click += delegate { using (OpenFileDialog d = new OpenFileDialog { Title = "Importa una coda", Filter = "Coda JSON o TXT|*.json;*.txt" }) if (d.ShowDialog(this) == DialogResult.OK) ImportQueue(d.FileName); };
            BtnExport.Click += delegate { using (SaveFileDialog d = new SaveFileDialog { Title = "Esporta la coda", Filter = "Coda JSON|*.json|Coda TXT|*.txt", FileName = "coda-conversione" }) if (d.ShowDialog(this) == DialogResult.OK) ExportQueue(d.FileName, true); };
            BtnDest.Click += delegate { using (FolderBrowserDialog d = new FolderBrowserDialog { Description = "Cartella di destinazione" }) if (d.ShowDialog(this) == DialogResult.OK) TxtDest.Text = d.SelectedPath; };
            BtnApply.Click += delegate { ApplyToSelected(); };
            BtnStart.Click += delegate { StartQueue(); };
            BtnCancel.Click += delegate { if (scanCancel != null) scanCancel.Cancel(); Runner.Cancel(); analysisWanted = false; if (Runner.IsRunning) LblStatus.Text = "Annullamento in corso: il file parziale viene rimosso, la riga torna in attesa..."; };
            ChkPause.CheckedChanged += delegate { Runner.PauseRequested = ChkPause.Checked; };
            BtnEdit.Click += delegate { EditSelected(); };
            List.DoubleClick += delegate { EditSelected(); };
            BtnRetry.Click += delegate { Guard(() => { int n = Store.Retry(Selected()); if (n > 0) RequestAnalysis(); LblStatus.Text = n + " righe rimesse in attesa."; }); };
            BtnRemove.Click += delegate { RemoveSelected(); };
            BtnUp.Click += delegate { MoveSelected(-1); };
            BtnDown.Click += delegate { MoveSelected(1); };
            BtnReport.Click += delegate { ShowFile("Report", j => j.ReportTxt, "Questa riga non ha ancora un report."); };
            BtnLog.Click += delegate { ShowFile("Log", j => j.LogPath, "Questa riga non ha ancora un log."); };
            BtnSummary.Click += delegate { if (File.Exists(Runner.LastSummary)) owner.ShowTextPublic("Riepilogo della coda", File.ReadAllText(Runner.LastSummary, Encoding.UTF8)); else owner.InfoPublic("Il riepilogo viene scritto alla fine di ogni esecuzione."); };
            BtnClean.Click += delegate { CleanTemps(); };
            NumReserve.ValueChanged += delegate { Guard(() => Store.SetReserve((long)NumReserve.Value << 30)); };
            List.SelectedIndexChanged += delegate { UpdateButtons(); };
            List.DragEnter += (s, e) => { if (e.Data.GetDataPresent(DataFormats.FileDrop)) e.Effect = DragDropEffects.Copy; };
            List.DragDrop += (s, e) => { string[] f = e.Data.GetData(DataFormats.FileDrop) as string[]; if (f != null) AddSources(f); };

            RefreshList();
            timer = new System.Windows.Forms.Timer { Interval = 250 }; timer.Tick += delegate { OnTick(); }; timer.Start();
        }

        // La lista si aggiorna spesso: senza doppio buffer sfarfalla.
        class BufferedList : ListView { public BufferedList() { DoubleBuffered = true; } }

        public bool IsBusy { get { return Runner.IsRunning; } }
        public string SelectedProfile { get { return QProfiles.All[Math.Max(0, CmbProfile.SelectedIndex)]; } }
        List<string> Selected() { return List.SelectedItems.Cast<ListViewItem>().Select(x => (string)x.Tag).ToList(); }
        void LogLine(string l) { LogBox.AppendText(l + Environment.NewLine); }

        // Errori dell'utente o di salvataggio: riga di stato e registro, senza finestre se la coda sta lavorando.
        bool Guard(Action a)
        {
            try { a(); return true; }
            catch (Exception ex)
            {
                if (!(ex is QueueException || ex is IOException || ex is UnauthorizedAccessException)) throw;
                LblStatus.Text = ex.Message; LogLine(ex.Message);
                if (!Runner.IsRunning) owner.ErrorPublic(ex.Message);
                return false;
            }
            finally { RefreshList(); }
        }

        string DefaultDestination(out string error)
        {
            error = "";
            if (TxtDest.Text.Trim().Length == 0) return "";
            string d = QueuePaths.Normalize(TxtDest.Text, out error);
            return d ?? "";
        }

        // ---------------------------------------------------------------- aggiunta e scambio
        public void AddSources(IEnumerable<string> paths)
        {
            if (scan != null) { LblStatus.Text = "Ricerca già in corso: attendere che finisca."; return; }
            string err, dest = DefaultDestination(out err);
            if (err.Length > 0) { Guard(() => { throw new QueueException("Destinazione: " + err); }); return; }
            string[] list = paths.ToArray(); bool rec = ChkRecursive.Checked, ac3 = ChkAc3.Checked, unv = ChkUnverified.Checked; string prof = SelectedProfile;
            CancelFlag c = scanCancel = new CancelFlag();
            LblStatus.Text = "Ricerca delle sorgenti...";
            // solo elenco di cartelle (puo' essere lento su un NAS): nessuna conversione su questo thread
            scan = new Thread(delegate ()
            {
                List<string> warn = new List<string>(); List<QueueFound> found = null; string problem = "";
                try { found = QueueScan.Find(list, rec, warn, c); }
                catch (OperationCancelled) { problem = "Ricerca annullata: nessuna sorgente aggiunta."; }
                catch (Exception ex) { problem = "Ricerca non riuscita: " + ex.Message; }
                scanDone = delegate { FinishScan(found, warn, problem, dest, prof, ac3, unv); };
            }) { IsBackground = true, Name = "ricerca" };
            scan.Start();
            UpdateButtons();
        }

        void FinishScan(List<QueueFound> found, List<string> warn, string problem, string dest, string prof, bool ac3, bool unv)
        {
            foreach (string w in warn) LogLine("AVVISO: " + w);
            if (found == null) { LblStatus.Text = problem; LogLine(problem); return; }
            List<QueueJob> jobs = new List<QueueJob>(); int other = 0;
            foreach (QueueFound f in found)
            {
                string p = QProfiles.Resolve(f.Kind, prof);
                if (p == null) { p = QProfiles.Resolve(f.Kind, QProfiles.Archive); other++; }
                jobs.Add(new QueueJob { Kind = f.Kind, Source = f.Path, Destination = dest, Profile = p, Ac3Ita = ac3 && f.Kind == QueueJob.Disc, AllowUnverified = unv });
            }
            Guard(() =>
            {
                List<string> skipped = new List<string>();
                int n = Store.Add(jobs, skipped);
                foreach (string s in skipped) LogLine("Saltato: " + s);
                LblStatus.Text = "Aggiunte " + n + " sorgenti" + (skipped.Count > 0 ? ", " + skipped.Count + " già presenti" : "") + (other > 0 ? "; per " + other + " il profilo scelto non è adatto: usato Archivio" : "") + (warn.Count > 0 ? "; " + warn.Count + " avvisi nel registro" : "") + ".";
                LogLine(LblStatus.Text);
                if (n > 0) RequestAnalysis();
            });
        }

        public bool ImportQueue(string path)
        {
            string err, dest = DefaultDestination(out err);
            QueueImport r = QueueFormat.ImportFile(path, dest);
            foreach (string w in r.Warnings) LogLine("AVVISO: " + w);
            if (r.Errors.Count > 0)
            {
                foreach (string e in r.Errors) LogLine("IMPORTAZIONE: " + e);
                return Guard(() => { throw new QueueException("Importazione rifiutata, coda invariata:" + Environment.NewLine + string.Join(Environment.NewLine, r.Errors.Take(10).ToArray())); });
            }
            return Guard(() =>
            {
                List<string> skipped = new List<string>();
                int n = Store.Add(r.Jobs, skipped);
                foreach (string s in skipped) LogLine("Saltato: " + s);
                LblStatus.Text = "Importati " + n + " job" + (skipped.Count > 0 ? ", " + skipped.Count + " già presenti" : "") + ".";
                if (n > 0) RequestAnalysis();
            });
        }

        // Si esportano i job non conclusi. Scrittura su temporaneo e sostituzione solo se l'utente ha confermato il nome.
        public bool ExportQueue(string path, bool replace)
        {
            return Guard(() =>
            {
                List<QueueJob> all = Store.Snapshot(), l = all.Where(x => !QStates.Finished(x.State)).ToList();
                if (l.Count == 0) throw new QueueException("Nessun job da esportare.");
                string text = path.EndsWith(".txt", StringComparison.OrdinalIgnoreCase) ? QueueFormat.ExportTxt(l) : QueueFormat.ExportJson(l);
                string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    File.WriteAllText(tmp, text, new UTF8Encoding(true));
                    if (File.Exists(path)) { if (!replace) throw new QueueException("Il file esiste già: " + path); File.Replace(tmp, path, null); } else File.Move(tmp, path);
                }
                finally { if (File.Exists(tmp)) File.Delete(tmp); }
                int local = l.Count(x => !x.Source.StartsWith("\\\\") || (x.Destination.Length > 0 && !x.Destination.StartsWith("\\\\")));
                LblStatus.Text = "Esportati " + l.Count + " job (" + (all.Count - l.Count) + " conclusi esclusi)." + (local > 0 ? " " + local + " usano percorsi con lettera di unità: sull'altro PC devono esistere uguali." : "");
                LogLine(LblStatus.Text);
            });
        }

        void RequestAnalysis() { analysisWanted = true; TryAnalysis(); }
        void TryAnalysis()
        {
            if (!analysisWanted || owner.OtherWorkBusy) return;
            analysisWanted = false;
            if (Store.Owned && Store.AnyToAnalyze) { Runner.StartAnalysis(); wasRunning = true; }
        }

        // ---------------------------------------------------------------- righe
        public void ApplyToSelected()
        {
            List<string> ids = Selected();
            if (ids.Count == 0) { LblStatus.Text = "Seleziona una o più righe."; return; }
            string err, dest = DefaultDestination(out err);
            List<string> problems = new List<string>(); int n = 0;
            if (err.Length > 0) problems.Add("Destinazione: " + err);
            else foreach (string id in ids)
            {
                QueueJob j = Store.Get(id); if (j == null) continue;
                try { Store.Edit(id, new QueueEdit { Destination = dest.Length > 0 ? dest : null, Profile = SelectedProfile, Ac3Ita = ChkAc3.Checked, AllowUnverified = ChkUnverified.Checked }); n++; }
                catch (QueueException ex) { problems.Add(j.DisplaySource + ": " + ex.Message); }
            }
            foreach (string p in problems) LogLine("Non applicato - " + p);
            RefreshList();
            LblStatus.Text = "Impostazioni applicate a " + n + " righe" + (problems.Count > 0 ? "; " + problems.Count + " non modificate (motivi nel registro)" : "") + ".";
            if (n > 0) RequestAnalysis();
        }

        void EditSelected()
        {
            List<string> ids = Selected();
            if (ids.Count != 1) { LblStatus.Text = "Seleziona una sola riga da modificare."; return; }
            QueueJob j = Store.Get(ids[0]);
            if (j == null) return;
            if (QStates.Active(j.State) || QStates.Finished(j.State)) { LblStatus.Text = "Le righe in lavorazione o concluse non si modificano."; return; }
            using (QueueEditDialog d = new QueueEditDialog(j))
                if (d.ShowDialog(this) == DialogResult.OK) ApplyEdit(j.Id, d.Playlists, d.Result);
        }

        public void ApplyEdit(string id, IList<string> playlists, QueueEdit e)
        {
            if (Guard(() => { if (playlists != null && playlists.Count > 0) Store.ChoosePlaylists(id, playlists); if (e != null) Store.Edit(id, e); })) RequestAnalysis();
        }

        void RemoveSelected()
        {
            List<string> ids = Selected();
            if (ids.Count == 0) return;
            Guard(() => { int n = Store.Remove(ids); LblStatus.Text = "Tolte " + n + " righe dalla coda. Nessun file è stato cancellato."; });
        }

        void MoveSelected(int d) { List<string> ids = Selected(); if (ids.Count == 1) Guard(() => Store.Move(ids[0], d)); }

        void ShowFile(string title, Func<QueueJob, string> f, string none)
        {
            List<string> ids = Selected();
            QueueJob j = ids.Count == 1 ? Store.Get(ids[0]) : null;
            string p = j == null ? "" : f(j);
            if (p.Length == 0 || !File.Exists(p)) { LblStatus.Text = j == null ? "Seleziona una sola riga." : none; return; }
            using (StreamReader r = new StreamReader(new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.ReadWrite), Encoding.UTF8)) owner.ShowTextPublic(title + " - " + j.DisplaySource, r.ReadToEnd());
        }

        void CleanTemps()
        {
            List<QueueJob> l = Store.Snapshot().Where(x => x.Leftovers.Count > 0 && !QStates.Active(x.State)).ToList();
            if (l.Count == 0) { LblStatus.Text = "Nessun temporaneo rimasto da interruzioni della coda."; return; }
            if (!owner.AskPublic("Rimuovere queste cartelle temporanee lasciate da conversioni interrotte?" + Environment.NewLine + string.Join(Environment.NewLine, l.SelectMany(x => x.Leftovers).ToArray()) + Environment.NewLine + Environment.NewLine + "Sorgenti e file pubblicati non vengono toccati.")) return;
            Guard(() => { List<string> bad = new List<string>(); int n = l.Sum(x => Runner.CleanLeftovers(x.Id, bad)); foreach (string b in bad) LogLine("Non rimosso: " + b); LblStatus.Text = "Temporanei rimossi: " + n + (bad.Count > 0 ? ", non rimossi: " + bad.Count : "") + "."; });
        }

        // ---------------------------------------------------------------- avvio e aggiornamento
        public bool StartQueue()
        {
            if (owner.OtherWorkBusy) { LblStatus.Text = "Attendere la fine del lavoro in corso nelle altre schede: si esegue un solo lavoro alla volta."; return false; }
            if (!Store.Owned && Store.LockProblem.Length > 0) { LblStatus.Text = Store.LockProblem; return false; }
            // una riga rimasta "in corso" dopo un arresto viene recuperata dall'avvio
            if (!Store.Snapshot().Any(x => x.State == QState.InAttesa || QStates.Active(x.State))) { LblStatus.Text = "Nessun job in attesa."; return false; }
            ChkPause.Checked = false; analysisWanted = false;
            LblStatus.Text = "Coda avviata."; LogLine("Coda avviata.");
            Runner.Start(); wasRunning = true;
            UpdateButtons();
            return true;
        }

        void OnTick()
        {
            Action f = scanDone;
            if (f != null) { scanDone = null; scan = null; scanCancel = null; f(); UpdateButtons(); }
            string[] lines = Runner.DrainUiLog();
            if (lines.Length > 0) LogLine(string.Join(Environment.NewLine, lines));
            if (LogBox.TextLength > 2000000) LogBox.Text = LogBox.Text.Substring(LogBox.TextLength - 500000);
            bool running = Runner.IsRunning;
            if (running)
            {
                double p = Runner.CurrentProgress; string ph = Runner.CurrentPhase, id = Runner.CurrentId;
                Progress.Value = p >= 0 ? (int)Math.Max(0, Math.Min(100, p)) : 0;
                if (ph.Length > 0) LblStatus.Text = ph + (p >= 0 ? " (" + p.ToString("0") + "%)" : "") + (Runner.PauseRequested ? " - pausa richiesta" : "");
                foreach (ListViewItem it in List.Items) { string v = (string)it.Tag == id && p >= 0 ? p.ToString("0") + "%" : ""; if ((string)it.Tag == id && it.SubItems[2].Text != v) it.SubItems[2].Text = v; }
            }
            if (Store.Revision != shown) RefreshList();
            if (wasRunning && !running)
            {
                wasRunning = false; Progress.Value = 0; ChkPause.Checked = false;
                if (Runner.LastStop.Length > 0) LblStatus.Text = Runner.LastStop;
                else LblStatus.Text = "Analisi terminata. " + (Store.Snapshot().Any(x => x.State == QState.DaDecidere) ? "Alcune righe aspettano una scelta." : "Premi Avvia per convertire.");
                RefreshList();
                if (Idle != null) Idle();
            }
            if (AutoResume && IsHandleCreated && !running) { AutoResume = false; StartQueue(); }
            TryAnalysis();
            UpdateButtons();
        }

        static Color ColorOf(QState s)
        {
            if (SystemInformation.HighContrast) return SystemColors.WindowText;   // con il contrasto elevato i colori fissi non sono leggibili
            switch (s)
            {
                case QState.Completo: return Color.DarkGreen;
                case QState.Errore: return Color.Firebrick;
                case QState.NonVerificato: case QState.DaDecidere: case QState.DaPreparare: return Color.FromArgb(150, 85, 0);
            }
            return SystemColors.WindowText;
        }

        void RefreshList()
        {
            shown = Store.Revision;
            List<QueueJob> jobs = Store.Snapshot();
            List.BeginUpdate();
            // si aggiornano le righe esistenti: selezione e scorrimento restano dove l'utente li ha lasciati
            bool same = List.Items.Count == jobs.Count;
            for (int i = 0; same && i < jobs.Count; i++) same = (string)List.Items[i].Tag == jobs[i].Id;
            if (!same)
            {
                HashSet<string> sel = new HashSet<string>(Selected());
                List.Items.Clear();
                foreach (QueueJob j in jobs) { ListViewItem it = new ListViewItem(new string[9]) { Tag = j.Id }; List.Items.Add(it); if (sel.Contains(j.Id)) it.Selected = true; }
            }
            for (int i = 0; i < jobs.Count; i++)
            {
                QueueJob j = jobs[i]; ListViewItem it = List.Items[i];
                string det = j.Message.Length > 0 && j.Summary.Length > 0 && !QStates.Finished(j.State) ? j.Message + "  [" + j.Summary + "]" : j.Message.Length > 0 ? j.Message : j.Summary;
                string[] v = { (i + 1).ToString(), QStates.Label(j.State), QStates.Active(j.State) ? it.SubItems[2].Text : QStates.Finished(j.State) ? "100%" : "", j.DisplaySource, j.Playlist, QProfiles.Label(j.Profile), j.OutputName.Length > 0 ? j.OutputName : "(automatico)", j.Destination.Length > 0 ? j.Destination : "(da impostare)", det };
                for (int k = 0; k < v.Length; k++) if (it.SubItems[k].Text != v[k]) it.SubItems[k].Text = v[k];
                Color c = ColorOf(j.State); if (it.ForeColor != c) it.ForeColor = c;
                it.ToolTipText = j.Source + Environment.NewLine + (det.Length > 900 ? det.Substring(0, 900) + "..." : det);
            }
            List.EndUpdate();
            Func<QState, int> n = s => jobs.Count(x => x.State == s);
            int closed = jobs.Count(x => !QStates.Active(x.State) && x.State != QState.InAttesa);
            LblTotals.Text = jobs.Count == 0 ? "Coda vuota" : closed + " di " + jobs.Count + " trattati - completi " + n(QState.Completo) + ", non verificati " + n(QState.NonVerificato) + ", errori " + n(QState.Errore) + ", da decidere " + n(QState.DaDecidere) + ", da preparare " + n(QState.DaPreparare) + ", in attesa " + n(QState.InAttesa);
            UpdateButtons();
        }

        void UpdateButtons()
        {
            bool conv = Runner.IsConverting, any = List.SelectedIndices.Count > 0, one = List.SelectedIndices.Count == 1, ro = !Store.Owned && Store.LockProblem.Length > 0;
            BtnStart.Enabled = !conv && !ro && List.Items.Count > 0;
            BtnCancel.Enabled = Runner.IsRunning || scan != null;
            ChkPause.Enabled = conv;
            BtnFiles.Enabled = BtnFolders.Enabled = !ro && scan == null;
            BtnImport.Enabled = !ro; BtnExport.Enabled = List.Items.Count > 0;
            BtnApply.Enabled = BtnRetry.Enabled = BtnRemove.Enabled = any && !ro;
            BtnEdit.Enabled = BtnUp.Enabled = BtnDown.Enabled = one && !ro;
            BtnReport.Enabled = BtnLog.Enabled = one;
            BtnSummary.Enabled = Runner.LastSummary.Length > 0;
            NumReserve.Enabled = !ro;
        }

        public void CancelAndWait(int ms) { if (scanCancel != null) scanCancel.Cancel(); Runner.Cancel(); Runner.Wait(ms); }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { timer.Dispose(); Store.Dispose(); }
            base.Dispose(disposing);
        }
    }

    // Impostazioni di una riga: playlist (anche piu' di una), profilo, tracce, nome, destinazione, esclusioni da confermare.
    public class QueueEditDialog : Form
    {
        readonly QueueJob job;
        public ListView Titles; public CheckedListBox Tracks; public ComboBox CmbProfile, CmbAudio; public TextBox TxtDest, TxtName;
        public CheckBox ChkAc3, ChkUnverified, ChkExclusions;
        public List<string> Playlists = new List<string>(); public QueueEdit Result;
        readonly string[] profiles;

        class Item { public QueueTrack T; public override string ToString() { return T.Text; } }

        public QueueEditDialog(QueueJob j)
        {
            job = j;
            Text = "Modifica: " + j.DisplaySource; Width = 900; Height = 640; MinimumSize = new Size(860, 560); StartPosition = FormStartPosition.CenterParent; Font = new Font("Segoe UI", 9f); MinimizeBox = false; ShowInTaskbar = false;
            profiles = QProfiles.All.Where(p => j.Kind == QueueJob.File ? QProfiles.ForFile(p) : QProfiles.ForDisc(p)).ToArray();
            TableLayoutPanel root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 6 };
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize)); root.RowStyles.Add(new RowStyle(SizeType.Percent, 50)); root.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize)); root.RowStyles.Add(new RowStyle(SizeType.AutoSize)); root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.Controls.Add(new Label { AutoSize = true, MaximumSize = new Size(860, 0), Margin = new Padding(6), Text = j.Source + Environment.NewLine + (j.Message.Length > 700 ? j.Message.Substring(0, 700) + "..." : j.Message) });

            Titles = new ListView { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, MultiSelect = true, HideSelection = false, Enabled = j.Kind == QueueJob.Disc };
            foreach (object[] c in new[] { new object[] { "Playlist", 90 }, new object[] { "Durata", 70 }, new object[] { "Clip", 45 }, new object[] { "Capitoli", 60 }, new object[] { "Note", 560 } }) Titles.Columns.Add((string)c[0], (int)c[1]);
            foreach (QueueCandidate c in j.Candidates.OrderByDescending(x => x.Duration))
                Titles.Items.Add(new ListViewItem(new[] { c.Name, PathUtil.Duration(c.Duration), c.Clips.ToString(), c.Chapters.ToString(), c.Blocked.Length > 0 ? "NON SUPPORTATA: " + c.Blocked : c.Note }) { Tag = c, Selected = c.Name == j.Playlist });
            GroupBox g1 = new GroupBox { Text = "Playlist (con Ctrl se ne scelgono più di una: ognuna diventa una riga). Senza scelta resta la proposta automatica", Dock = DockStyle.Fill }; g1.Controls.Add(Titles); root.Controls.Add(g1);

            Tracks = new CheckedListBox { Dock = DockStyle.Fill, CheckOnClick = true, IntegralHeight = false };
            GroupBox g2 = new GroupBox { Text = "Tracce (l'Archivio le conserva tutte; la scelta vale solo per Jellyfin)", Dock = DockStyle.Fill }; g2.Controls.Add(Tracks); root.Controls.Add(g2);

            FlowLayoutPanel r = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill };
            CmbProfile = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 240 }; foreach (string p in profiles) CmbProfile.Items.Add(QProfiles.Label(p));
            CmbProfile.SelectedIndex = Math.Max(0, Array.IndexOf(profiles, j.Profile));
            CmbAudio = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 330 };
            TxtDest = new TextBox { Width = 330, Text = j.Destination }; TxtName = new TextBox { Width = 300, Text = j.NameAuto ? "" : j.OutputName };
            Button bd = new Button { Text = "Sfoglia...", Width = 80 }; bd.Click += delegate { using (FolderBrowserDialog d = new FolderBrowserDialog()) if (d.ShowDialog(this) == DialogResult.OK) TxtDest.Text = d.SelectedPath; };
            foreach (Control c in new Control[] { L("Profilo:"), CmbProfile, L("Audio predefinito (Jellyfin):"), CmbAudio, L("Destinazione:"), TxtDest, bd, L("Nome (vuoto = automatico):"), TxtName }) r.Controls.Add(c);
            r.SetFlowBreak(CmbAudio, true); r.SetFlowBreak(bd, true);   // ogni etichetta resta accanto al suo campo
            root.Controls.Add(r);

            FlowLayoutPanel o = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill };
            ChkAc3 = new CheckBox { AutoSize = true, Text = "AC-3 italiano aggiuntivo, se possibile", Checked = j.Ac3Ita, Enabled = j.Kind == QueueJob.Disc };
            ChkUnverified = new CheckBox { AutoSize = true, Text = "Dolby Vision ricavato: consenti la copia in \"" + Jobs.UnverifiedFolder + "\"", Checked = j.AllowUnverified, Enabled = j.Kind == QueueJob.Disc };
            ChkExclusions = new CheckBox { AutoSize = true, MaximumSize = new Size(850, 0), Visible = j.Exclusions.Count > 0, Text = "Accetto che questi dati NON vengano trasferiti: " + string.Join("; ", j.Exclusions.ToArray()), Checked = j.Exclusions.Count > 0 && j.Exclusions.All(x => j.AcceptedExclusions.Contains(x)) };
            o.Controls.AddRange(new Control[] { ChkAc3, ChkUnverified, ChkExclusions }); root.Controls.Add(o);

            FlowLayoutPanel b = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft };
            Button ok = new Button { Text = "Salva", Width = 100, Height = 28 }, no = new Button { Text = "Chiudi", Width = 100, Height = 28, DialogResult = DialogResult.Cancel };
            ok.Click += delegate { Collect(); DialogResult = DialogResult.OK; };
            b.Controls.Add(no); b.Controls.Add(ok); root.Controls.Add(b);
            Controls.Add(root); AcceptButton = ok; CancelButton = no;

            Titles.SelectedIndexChanged += delegate { FillTracks(); };
            CmbProfile.SelectedIndexChanged += delegate { FillTracks(); };
            FillTracks();
        }

        static Label L(string t) { return new Label { Text = t, AutoSize = true, Margin = new Padding(3, 7, 3, 3) }; }
        string Profile { get { return profiles[Math.Max(0, CmbProfile.SelectedIndex)]; } }

        QueueCandidate Chosen()
        {
            if (Titles.SelectedItems.Count == 1) return (QueueCandidate)Titles.SelectedItems[0].Tag;
            return Titles.SelectedItems.Count == 0 ? job.Candidates.FirstOrDefault(c => c.Name == job.Playlist) : null;
        }

        void FillTracks()
        {
            QueueCandidate c = Chosen(); bool jelly = Profile == QProfiles.Jellyfin;
            Tracks.Items.Clear(); CmbAudio.Items.Clear(); CmbAudio.Items.Add("(prima traccia audio scelta)"); CmbAudio.SelectedIndex = 0;
            Tracks.Enabled = CmbAudio.Enabled = jelly && c != null;
            if (c == null) return;
            List<string> keys = job.TrackKeys != null && c.Name == job.Playlist ? job.TrackKeys : null;
            foreach (QueueTrack t in c.Tracks)
            {
                if (jelly && t.Kind == "video") continue;   // il video base è sempre incluso
                Tracks.Items.Add(new Item { T = t }, !jelly || (keys != null ? keys.Contains(t.Key) : t.Jelly.Length > 0));
                if (jelly && t.Kind == "audio") { CmbAudio.Items.Add(new Item { T = t }); if (keys != null ? t.Key == job.DefaultAudio : t.Jelly == "predefinito") CmbAudio.SelectedIndex = CmbAudio.Items.Count - 1; }
            }
            touched = keys != null;
            Tracks.ItemCheck -= Touch; Tracks.ItemCheck += Touch; CmbAudio.SelectedIndexChanged -= Touch2; CmbAudio.SelectedIndexChanged += Touch2;
        }
        bool touched;   // finche' l'utente non cambia le spunte vale la selezione proposta dal profilo
        void Touch(object s, ItemCheckEventArgs e) { touched = true; }
        void Touch2(object s, EventArgs e) { touched = true; }

        public void Collect()
        {
            Playlists = Titles.SelectedItems.Cast<ListViewItem>().Select(x => ((QueueCandidate)x.Tag).Name).ToList();
            // una proposta automatica lasciata com'e' resta automatica: diventa scelta dell'utente solo se la cambia
            if (Playlists.Count == 1 && Playlists[0] == job.Playlist && job.State != QState.DaDecidere) Playlists.Clear();
            Result = new QueueEdit { Destination = TxtDest.Text.Trim().Length > 0 ? TxtDest.Text : null, OutputName = TxtName.Text, Profile = Profile, Ac3Ita = ChkAc3.Checked, AllowUnverified = ChkUnverified.Checked };
            if (Profile == QProfiles.Jellyfin && Tracks.Enabled)
            {
                Result.SetTracks = true;
                if (touched)
                {
                    Result.TrackKeys = Tracks.CheckedItems.Cast<Item>().Select(x => x.T.Key).ToList();
                    Item a = CmbAudio.SelectedItem as Item;
                    Result.DefaultAudio = a != null ? a.T.Key : Result.TrackKeys.FirstOrDefault(k => k.StartsWith("audio:")) ?? "";
                }
            }
            if (ChkExclusions.Visible || job.Exclusions.Count > 0) Result.AcceptExclusions = ChkExclusions.Checked && Profile == job.Profile ? new List<string>(job.Exclusions) : new List<string>();
        }
    }

    // Scelta di piu' cartelle con la finestra standard di Windows (interfaccia COM di sistema, nessuna DLL aggiuntiva).
    public static class FolderPicker
    {
        [ComImport, Guid("DC1C5A9C-E88A-4dde-A5A1-60F82A20AEF7")]
        class DialogRcw { }

        [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IShellItem
        {
            void BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppv);
            void GetParent(out IShellItem ppsi);
            void GetDisplayName(uint sigdn, [MarshalAs(UnmanagedType.LPWStr)] out string name);
            void GetAttributes(uint mask, out uint attribs);
            void Compare(IShellItem psi, uint hint, out int order);
        }

        [ComImport, Guid("b63ea76d-1f85-456f-a19c-48159efa858b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IShellItemArray
        {
            void BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppv);
            void GetPropertyStore(int flags, ref Guid riid, out IntPtr ppv);
            void GetPropertyDescriptionList(IntPtr key, ref Guid riid, out IntPtr ppv);
            void GetAttributes(int flags, uint mask, out uint attribs);
            void GetCount(out uint count);
            void GetItemAt(uint index, out IShellItem item);
            void EnumItems(out IntPtr e);
        }

        [ComImport, Guid("d57c7288-d4ad-4768-be02-9d969532d960"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IFileOpenDialog
        {
            [PreserveSig] int Show(IntPtr parent);
            void SetFileTypes(uint n, IntPtr specs);
            void SetFileTypeIndex(uint i);
            void GetFileTypeIndex(out uint i);
            void Advise(IntPtr events, out uint cookie);
            void Unadvise(uint cookie);
            void SetOptions(uint o);
            void GetOptions(out uint o);
            void SetDefaultFolder(IShellItem i);
            void SetFolder(IShellItem i);
            void GetFolder(out IShellItem i);
            void GetCurrentSelection(out IShellItem i);
            void SetFileName([MarshalAs(UnmanagedType.LPWStr)] string s);
            void GetFileName([MarshalAs(UnmanagedType.LPWStr)] out string s);
            void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string s);
            void SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string s);
            void SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string s);
            void GetResult(out IShellItem i);
            void AddPlace(IShellItem i, int where);
            void SetDefaultExtension([MarshalAs(UnmanagedType.LPWStr)] string s);
            void Close(int hr);
            void SetClientGuid(ref Guid g);
            void ClearClientData();
            void SetFilter(IntPtr f);
            void GetResults(out IShellItemArray a);
            void GetSelectedItems(out IShellItemArray a);
        }

        const uint PickFolders = 0x20, FileSystemOnly = 0x40, MultiSelect = 0x200, PathMustExist = 0x800, FileSysPath = 0x80058000;

        public static string[] Pick(Control parent)
        {
            IFileOpenDialog d = null;
            try
            {
                d = (IFileOpenDialog)new DialogRcw();
                uint o; d.GetOptions(out o);
                d.SetOptions(o | PickFolders | FileSystemOnly | MultiSelect | PathMustExist);
                d.SetTitle("Scegli una o più cartelle (dischi BDMV o cartelle che li contengono)");
                Form f = parent.FindForm();
                if (d.Show(f == null ? IntPtr.Zero : f.Handle) != 0) return null;
                IShellItemArray a; d.GetResults(out a);
                uint n; a.GetCount(out n);
                string[] r = new string[n];
                for (uint i = 0; i < n; i++) { IShellItem it; a.GetItemAt(i, out it); it.GetDisplayName(FileSysPath, out r[i]); }
                return r;
            }
            catch (COMException) { }
            finally { if (d != null) Marshal.ReleaseComObject(d); }
            // finestra moderna non disponibile: una cartella alla volta
            using (FolderBrowserDialog b = new FolderBrowserDialog { Description = "Cartella del disco o cartella che contiene più dischi" })
                return b.ShowDialog(parent) == DialogResult.OK ? new[] { b.SelectedPath } : null;
        }
    }
}

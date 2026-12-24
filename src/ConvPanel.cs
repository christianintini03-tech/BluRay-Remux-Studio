// Scheda "Converti file video": file singolo (MKV, MP4, MOV, TS/M2TS, WebM, AVI riconosciuti dal contenuto) ->
// analisi -> piano con esclusioni dichiarate PRIMA di scrivere -> preset scelto dall'utente -> temporaneo, verifica,
// pubblicazione atomica senza sovrascrittura. Nessuna ricodifica se non con il preset "MP4 compatibile".
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace Brs
{
    public class ConvPanel : UserControl
    {
        readonly MainForm owner;
        public TextBox TxtFile, TxtDest, TxtName, Details, LogBox;
        public Button BtnBrowse, BtnAnalyze, BtnDest, BtnStart, BtnCancel, BtnReport;
        public RadioButton RbCopyMkv, RbCopyMp4, RbCompat;
        public Label LblMf, LblStatus;
        public ProgressBar Progress;
        public MediaInfo Info;
        public ConvPlan Plan;
        public ConvResult LastResult;
        public event Action<string> WorkCompleted;

        Thread worker; volatile bool done; object result; Exception error; string kind = "";
        CancelFlag cancel; JobState state;
        System.Windows.Forms.Timer timer;

        public bool IsBusy { get { return worker != null; } }

        static Button Btn(string t, int w = 130) { return new Button { Text = t, Width = w, Height = 30 }; }
        static Label Lbl(string t) { return new Label { Text = t, AutoSize = true, Margin = new Padding(3, 9, 3, 3) }; }

        public ConvPanel(MainForm owner)
        {
            this.owner = owner;
            Dock = DockStyle.Fill;
            TableLayoutPanel root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 7 };
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 60));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 40));

            FlowLayoutPanel r1 = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, WrapContents = true };
            TxtFile = new TextBox { Width = 560 };
            BtnBrowse = Btn("Sfoglia...", 90); BtnAnalyze = Btn("Analizza", 100);
            r1.Controls.Add(Lbl("1. File video (non cifrato):")); r1.Controls.Add(TxtFile); r1.Controls.Add(BtnBrowse); r1.Controls.Add(BtnAnalyze);
            root.Controls.Add(r1);

            FlowLayoutPanel r2 = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, WrapContents = true };
            RbCopyMkv = new RadioButton { Text = "Copia senza perdita → MKV", AutoSize = true, Checked = true, Margin = new Padding(3, 7, 12, 3) };
            RbCopyMp4 = new RadioButton { Text = "Copia senza perdita → MP4 (solo tracce compatibili)", AutoSize = true, Margin = new Padding(3, 7, 12, 3) };
            RbCompat = new RadioButton { Text = "MP4 compatibile (H.264 + AAC, ricodifica)", AutoSize = true, Margin = new Padding(3, 7, 12, 3) };
            string why; bool mf = Mf.Available(out why);
            LblMf = Lbl(mf ? "Componenti multimediali di Windows: presenti" : "MP4 compatibile non disponibile: " + why);
            LblMf.ForeColor = mf ? SystemColors.ControlText : Color.DarkRed;
            RbCompat.Enabled = mf;
            ToolTip tip = new ToolTip();
            tip.SetToolTip(RbCopyMkv, "Cambia solo il contenitore: audio, video e sottotitoli copiati byte per byte, capitoli e lingue mantenuti.");
            tip.SetToolTip(RbCopyMp4, "Cambia solo il contenitore. Tracce che l'MP4 non accoglie (es. PGS, Opus, FLAC) sono elencate prima e servono conferma.");
            tip.SetToolTip(RbCompat, "Ricodifica video H.264 (max 1080p, SDR) e audio AAC stereo con i componenti di Windows. Gli HDR non vengono convertiti in SDR: bloccati.");
            r2.Controls.Add(Lbl("2. Preset:")); r2.Controls.Add(RbCopyMkv); r2.Controls.Add(RbCopyMp4); r2.Controls.Add(RbCompat); r2.Controls.Add(LblMf);
            root.Controls.Add(r2);

            Details = new TextBox { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false, Font = new Font("Consolas", 9f) };
            GroupBox g = new GroupBox { Text = "Tracce trovate e piano (le esclusioni sono mostrate PRIMA di scrivere)", Dock = DockStyle.Fill };
            g.Controls.Add(Details);
            root.Controls.Add(g);

            FlowLayoutPanel r3 = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, WrapContents = true };
            TxtDest = new TextBox { Width = 430 }; BtnDest = Btn("Scegli...", 90); TxtName = new TextBox { Width = 300 };
            r3.Controls.Add(Lbl("3. Destinazione:")); r3.Controls.Add(TxtDest); r3.Controls.Add(BtnDest); r3.Controls.Add(Lbl("Nome file:")); r3.Controls.Add(TxtName);
            root.Controls.Add(r3);

            FlowLayoutPanel r4 = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, WrapContents = true };
            BtnStart = Btn("4. Converti e verifica", 180); BtnCancel = Btn("Annulla", 100); BtnReport = Btn("Mostra report", 120);
            Progress = new ProgressBar { Width = 260, Height = 22, Margin = new Padding(10, 6, 3, 3) };
            r4.Controls.Add(BtnStart); r4.Controls.Add(BtnCancel); r4.Controls.Add(BtnReport); r4.Controls.Add(Progress);
            root.Controls.Add(r4);

            LblStatus = new Label { AutoSize = true, Text = "Scegli un file video e premi Analizza.", Margin = new Padding(6, 4, 3, 4) };
            root.Controls.Add(LblStatus);

            LogBox = new TextBox { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Font = new Font("Consolas", 8.5f) };
            GroupBox g3 = new GroupBox { Text = "Registro conversione", Dock = DockStyle.Fill }; g3.Controls.Add(LogBox);
            root.Controls.Add(g3);
            Controls.Add(root);

            BtnBrowse.Click += delegate
            {
                using (OpenFileDialog d = new OpenFileDialog())
                {
                    d.Filter = "File video|*.mkv;*.mp4;*.m4v;*.mov;*.ts;*.m2ts;*.mts;*.webm;*.avi|Tutti i file|*.*";
                    if (d.ShowDialog(this) == DialogResult.OK) { TxtFile.Text = d.FileName; StartAnalysis(d.FileName); }
                }
            };
            BtnDest.Click += delegate { using (FolderBrowserDialog d = new FolderBrowserDialog()) { d.Description = "Cartella di destinazione"; if (d.ShowDialog(this) == DialogResult.OK) TxtDest.Text = d.SelectedPath; } };
            BtnAnalyze.Click += delegate { StartAnalysis(TxtFile.Text.Trim()); };
            BtnStart.Click += delegate { StartConversion(); };
            BtnCancel.Click += delegate { if (cancel != null) { cancel.Cancel(); LblStatus.Text = "Annullamento in corso..."; } };
            BtnReport.Click += delegate
            {
                if (LastResult != null && File.Exists(LastResult.ReportTxt)) owner.ShowTextPublic("Report conversione", File.ReadAllText(LastResult.ReportTxt, Encoding.UTF8));
                else owner.InfoPublic("Nessun report di conversione disponibile.");
            };
            EventHandler presetChanged = delegate { RefreshPlan(); };
            RbCopyMkv.CheckedChanged += presetChanged; RbCopyMp4.CheckedChanged += presetChanged; RbCompat.CheckedChanged += presetChanged;

            timer = new System.Windows.Forms.Timer { Interval = 200 }; timer.Tick += OnTick; timer.Start();
            UpdateButtons();
        }

        public ConvPreset SelectedPreset { get { return RbCompat.Checked ? ConvPreset.Mp4Compat : RbCopyMp4.Checked ? ConvPreset.CopyMp4 : ConvPreset.CopyMkv; } }

        void UpdateButtons()
        {
            bool busy = IsBusy;
            BtnAnalyze.Enabled = BtnBrowse.Enabled = !busy;
            BtnStart.Enabled = !busy && Info != null && Plan != null && Plan.Blockers.Count == 0;
            BtnCancel.Enabled = busy;
            RbCopyMkv.Enabled = RbCopyMp4.Enabled = !busy;
            string w; RbCompat.Enabled = !busy && Mf.Available(out w);
        }

        public void RefreshPlan()
        {
            if (Info == null) { Plan = null; UpdateButtons(); return; }
            if (IsBusy) return;
            try { Plan = Conv.Plan(Info, SelectedPreset); }
            catch (Exception ex) { Plan = null; Details.Text = Conv.Describe(Info) + Environment.NewLine + "Piano non calcolabile: " + ex.Message; UpdateButtons(); return; }
            Details.Text = (Conv.Describe(Info) + Environment.NewLine + Plan.Text()).Replace("\r\n", "\n").Replace("\n", Environment.NewLine);
            if (TxtName.Tag == null || TxtName.Text == (string)TxtName.Tag)
            {
                TxtName.Text = Conv.DefaultName(Info.Path, SelectedPreset); TxtName.Tag = TxtName.Text;
            }
            if (TxtDest.Text.Length == 0) { try { TxtDest.Text = Path.GetDirectoryName(Info.Path); } catch { } }
            UpdateButtons();
        }

        void StartWorker(string k, Func<CancelFlag, JobState, object> work)
        {
            string why; if (owner.QueueBusy(out why)) { LblStatus.Text = why; owner.ErrorPublic(why); return; }
            cancel = new CancelFlag(); state = new JobState();
            kind = k; done = false; result = null; error = null;
            CancelFlag c = cancel; JobState st = state;
            worker = new Thread(delegate () { try { result = work(c, st); } catch (Exception ex) { error = ex; } finally { done = true; } }) { IsBackground = true };
            worker.Start();
            UpdateButtons();
        }

        public void StartAnalysis(string path)
        {
            if (IsBusy) return;
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) { owner.ErrorPublic("Indica un file video esistente."); return; }
            Info = null; Plan = null; Details.Text = ""; TxtName.Tag = null;
            LblStatus.Text = "Analisi del file...";
            StartWorker("analisi", (c, st) => Conv.Probe(path, c));
        }

        public void StartConversion()
        {
            if (IsBusy || Info == null) return;
            RefreshPlan();
            if (Plan == null) return;
            if (Plan.Blockers.Count > 0) { owner.ErrorPublic("Conversione impossibile:" + Environment.NewLine + string.Join(Environment.NewLine, Plan.Blockers.ToArray())); return; }
            if (TxtDest.Text.Trim().Length == 0) { owner.ErrorPublic("Indica la cartella di destinazione."); return; }
            bool accept = false;
            if (Plan.NeedsConsent)
            {
                string q = "Con il preset \"" + Conv.PresetName(Plan.Preset) + "\" questi dati NON verranno trasferiti:" + Environment.NewLine + Environment.NewLine +
                    string.Join(Environment.NewLine, Plan.Exclusions.Select(x => " - " + x).ToArray()) + Environment.NewLine + Environment.NewLine + "Procedere comunque?";
                if (!owner.AskPublic(q)) { LblStatus.Text = "Conversione non avviata: esclusioni non confermate."; return; }
                accept = true;
            }
            if (Plan.Preset == ConvPreset.Mp4Compat && Plan.Changes.Count > 0)
            {
                // la ricodifica e' implicita nel preset scelto: viene solo ricordata nel registro, non chiesta di nuovo
                LogBox.AppendText("Ricodifica prevista dal preset: " + string.Join("; ", Plan.Changes.ToArray()) + Environment.NewLine);
            }
            ConvRequest req = new ConvRequest { Source = Info.Path, Destination = TxtDest.Text.Trim(), OutputName = TxtName.Text.Trim(), Preset = Plan.Preset, AcceptExclusions = accept };
            Settings s = owner.Settings;
            LastResult = null;
            LblStatus.Text = "Conversione in corso...";
            StartWorker("conversione", (c, st) => Conv.Run(s, req, c, st));
        }

        void OnTick(object sender, EventArgs e)
        {
            if (state != null)
            {
                string[] lines = state.DrainLog(500);
                if (lines.Length > 0) LogBox.AppendText(string.Join(Environment.NewLine, lines) + Environment.NewLine);
                double p = state.Progress;
                Progress.Value = p >= 0 ? (int)Math.Max(0, Math.Min(100, p)) : 0;
                if (worker != null && state.Phase.Length > 0) LblStatus.Text = state.Phase + (p >= 0 ? " (" + p.ToString("0") + "%)" : "");
            }
            if (worker != null && done) Complete();
        }

        void Complete()
        {
            worker = null;
            if (state != null) { string[] lines = state.DrainLog(100000); if (lines.Length > 0) LogBox.AppendText(string.Join(Environment.NewLine, lines) + Environment.NewLine); }
            string k = kind;
            if (error != null) { LblStatus.Text = "Errore: " + error.Message; owner.ErrorPublic(error.Message); }
            else if (k == "analisi")
            {
                Info = result as MediaInfo;
                LblStatus.Text = Info == null ? "Analisi non riuscita" : "Analisi completata: " + Sniff.ContainerName(Info.Container) + ", " + Info.Media.Count() + " tracce. Scegli il preset.";
                RefreshPlan();
            }
            else if (k == "conversione")
            {
                LastResult = result as ConvResult;
                if (LastResult != null)
                {
                    string saved = LastResult.Published ? "File pubblicato: " + LastResult.FinalPath : "Nessun file pubblicato.";
                    LblStatus.Text = "Esito: " + LastResult.Status + " - " + saved;
                    string msg = "Esito: " + LastResult.Status + Environment.NewLine + saved;
                    if (LastResult.Reasons.Count > 0) msg += Environment.NewLine + Environment.NewLine + string.Join(Environment.NewLine, LastResult.Reasons.Take(12).ToArray());
                    if (LastResult.Published) owner.InfoPublic(msg); else owner.ErrorPublic(msg);
                }
            }
            Progress.Value = 0;
            UpdateButtons();
            if (WorkCompleted != null) WorkCompleted(k);
        }

        public void CancelAndWait(int ms)
        {
            if (cancel != null) cancel.Cancel();
            Thread w = worker; if (w != null) w.Join(ms);
        }
    }
}

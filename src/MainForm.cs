// Interfaccia WinForms in italiano: cartella BDMV -> elenco titoli (selezione manuale) -> destinazione -> avvio.
// Analisi, remux e verifica avvengono nell'app (motore integrato); nessun programma esterno.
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
    public class MainForm : Form
    {
        public Settings Settings;
        public string SettingsPath;
        public AnalysisResult Analysis;
        public JobResult LastResult;

        public TextBox TxtSource, TxtDest, TxtName, Details, LogBox;
        public Button BtnBrowseSource, BtnAnalyze, BtnDest, BtnStart, BtnCancel, BtnReport, BtnDiag, BtnVerifyCopy;
        internal Func<string[]> PickCopyFiles;
        internal CopyResult LastCopyCheck;
        public ListView Titles;
        public RadioButton RbArchive, RbJellyfin;
        public CheckBox ChkUnverified, ChkAc3Ita;
        public Button BtnFfUser;
        public Label LblAc3;   // motivo per cui la traccia AC-3 di compatibilita' e' (o non e') disponibile
        public Label LblTvPreset;   // solo informativo: nessun pulsante che finga una conversione non disponibile
        public CheckedListBox CompatTracks;
        bool fillingTracks;
        public ProgressBar Progress;
        Label statusLabel;
        System.Windows.Forms.Timer timer;

        Thread worker;
        volatile bool workerDone;
        object workerResult;
        Exception workerError;
        string workerKind = "";
        CancelFlag cancel;
        JobState state;

        // Hook per i test automatici: messaggi e conferme senza finestre modali.
        public List<string> SilentMessages;
        public Func<string, bool> SilentAnswer;

        public TabControl Tabs;
        public ConvPanel Converter;
        public QueuePanel Queue;
        // Un solo lavoro alla volta tra la coda e le altre schede.
        internal bool OtherWorkBusy { get { return IsBusy || (Converter != null && Converter.IsBusy); } }
        internal bool QueueBusy(out string why) { bool b = Queue != null && Queue.IsBusy; why = b ? "La coda di conversione sta lavorando: attendere la fine, oppure metterla in pausa o annullarla." : ""; return b; }
        internal void InfoPublic(string m) { Info(m); }
        internal void ErrorPublic(string m) { Error(m); }
        internal bool AskPublic(string m) { return Ask(m); }
        internal void ShowTextPublic(string title, string text) { ShowText(title, text); }

        public bool IsBusy { get { return worker != null; } }
        public string StatusText { get { return statusLabel.Text; } }

        static Button NewButton(string text, int w = 130) { Button b = new Button(); b.Text = text; b.Width = w; b.Height = 30; return b; }
        static Label NewLabel(string text) { Label l = new Label(); l.Text = text; l.AutoSize = true; l.Margin = new Padding(3, 9, 3, 3); return l; }

        public MainForm(Settings settings, string settingsPath)
        {
            Settings = settings; SettingsPath = settingsPath;
            Text = "BluRay Remux Studio - Archivio e Compatibilità Jellyfin (versione autonoma)";
            Width = 1180; Height = 800; MinimumSize = new Size(900, 600);
            StartPosition = FormStartPosition.CenterScreen;
            Font = new Font("Segoe UI", 9f);

            TableLayoutPanel root = new TableLayoutPanel(); root.Dock = DockStyle.Fill; root.ColumnCount = 1; root.RowCount = 7;
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 60));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 40));

            FlowLayoutPanel r1 = new FlowLayoutPanel(); r1.AutoSize = true; r1.Dock = DockStyle.Fill; r1.WrapContents = false;
            TxtSource = new TextBox(); TxtSource.Width = 620;
            BtnBrowseSource = NewButton("Sfoglia...", 90); BtnAnalyze = NewButton("Analizza", 100);
            r1.Controls.Add(NewLabel("1. Cartella del disco (BDMV) già leggibile:")); r1.Controls.Add(TxtSource); r1.Controls.Add(BtnBrowseSource); r1.Controls.Add(BtnAnalyze);
            root.Controls.Add(r1);

            SplitContainer split = new SplitContainer(); split.Dock = DockStyle.Fill; split.SplitterDistance = 640;
            Load += delegate { if (split.Width > 700) split.SplitterDistance = split.Width * 55 / 100; };   // Dettagli abbastanza largo da leggere il piano
            Titles = new ListView(); Titles.Dock = DockStyle.Fill; Titles.View = View.Details; Titles.FullRowSelect = true; Titles.MultiSelect = false; Titles.HideSelection = false;
            Titles.Columns.Add("Playlist", 110); Titles.Columns.Add("Durata", 70); Titles.Columns.Add("Clip", 50); Titles.Columns.Add("Capitoli", 60);
            Titles.Columns.Add("Stato", 120); Titles.Columns.Add("Segnalazioni", 220);
            Details = new TextBox(); Details.Dock = DockStyle.Fill; Details.Multiline = true; Details.ReadOnly = true; Details.ScrollBars = ScrollBars.Both; Details.WordWrap = false; Details.Font = new Font("Consolas", 9f);
            GroupBox g1 = new GroupBox(); g1.Text = "2. Titoli trovati (scegli tu il film: nessuna scelta automatica)"; g1.Dock = DockStyle.Fill; g1.Controls.Add(Titles);
            CompatTracks = new CheckedListBox(); CompatTracks.Dock = DockStyle.Fill; CompatTracks.CheckOnClick = true; CompatTracks.IntegralHeight = false;
            GroupBox gct = new GroupBox(); gct.Text = "Tracce per la copia Jellyfin (audio e sottotitoli; il video base è sempre incluso)"; gct.Dock = DockStyle.Fill; gct.Controls.Add(CompatTracks);
            SplitContainer split2 = new SplitContainer(); split2.Dock = DockStyle.Fill; split2.Orientation = Orientation.Horizontal;
            split2.Panel1.Controls.Add(Details); split2.Panel2.Controls.Add(gct);
            GroupBox g2 = new GroupBox(); g2.Text = "Dettagli del titolo selezionato / piano della copia"; g2.Dock = DockStyle.Fill; g2.Controls.Add(split2);
            split.Panel1.Controls.Add(g1); split.Panel2.Controls.Add(g2);
            root.Controls.Add(split);

            FlowLayoutPanel r3 = new FlowLayoutPanel(); r3.AutoSize = true; r3.Dock = DockStyle.Fill; r3.WrapContents = false;
            TxtDest = new TextBox(); TxtDest.Width = 480; TxtDest.Text = settings.Destination;
            BtnDest = NewButton("Sfoglia...", 90);
            TxtName = new TextBox(); TxtName.Width = 300;
            r3.Controls.Add(NewLabel("3. Destinazione:")); r3.Controls.Add(TxtDest); r3.Controls.Add(BtnDest); r3.Controls.Add(NewLabel("Nome file:")); r3.Controls.Add(TxtName);
            root.Controls.Add(r3);

            FlowLayoutPanel rm = new FlowLayoutPanel(); rm.AutoSize = true; rm.Dock = DockStyle.Fill; rm.WrapContents = true;
            RbArchive = new RadioButton(); RbArchive.Text = "Archivio (remux completo senza ricodifica, verificato)"; RbArchive.AutoSize = true; RbArchive.Checked = true;
            RbJellyfin = new RadioButton(); RbJellyfin.Text = "Compatibilità Jellyfin – TV 4K HDR10 (copia separata senza ricodifica, solo su richiesta)"; RbJellyfin.AutoSize = true;
            ChkUnverified = new CheckBox(); ChkUnverified.AutoSize = true; ChkUnverified.Text = "Archivio con Dolby Vision ricavato: consenti una copia separata NON VERIFICATA (cartella \"" + Jobs.UnverifiedFolder + "\")";
            rm.Controls.Add(NewLabel("Modalità:")); rm.Controls.Add(RbArchive); rm.Controls.Add(RbJellyfin); rm.Controls.Add(ChkUnverified);
            rm.SetFlowBreak(ChkUnverified, true);
            ChkAc3Ita = new CheckBox(); ChkAc3Ita.AutoSize = true; ChkAc3Ita.Text = Ac3Option.Label; ChkAc3Ita.Checked = false; ChkAc3Ita.Enabled = false;
            LblAc3 = NewLabel(""); LblAc3.ForeColor = SystemColors.GrayText;
            BtnFfUser = new Button(); BtnFfUser.AutoSize = true; BtnFfUser.Text = "DLL FFmpeg sostituite…";
            BtnFfUser.Click += delegate { ChooseUserDlls(null); };
            rm.Controls.Add(ChkAc3Ita); rm.Controls.Add(LblAc3); rm.Controls.Add(BtnFfUser); rm.SetFlowBreak(BtnFfUser, true);
            LblTvPreset = NewLabel("Massima compatibilità TV da disco Blu-ray (HEVC/HDR → H.264 SDR): NON disponibile. Per file video SDR: scheda \"Converti file video\" → MP4 compatibile"); LblTvPreset.ForeColor = SystemColors.GrayText;
            new ToolTip().SetToolTip(LblTvPreset, Compat.TvPresetUnavailable); rm.Controls.Add(LblTvPreset);
            root.Controls.Add(rm);

            FlowLayoutPanel r4 = new FlowLayoutPanel(); r4.AutoSize = true; r4.Dock = DockStyle.Fill; r4.WrapContents = true;
            BtnStart = NewButton("4. Avvia remux e verifica", 200); BtnCancel = NewButton("Annulla", 100); BtnReport = NewButton("Mostra report", 120); BtnDiag = NewButton("Diagnostica", 110);
            BtnVerifyCopy = NewButton("Verifica copia MKV...", 150);
            PickCopyFiles = ChooseCopyFiles;
            Progress = new ProgressBar(); Progress.Width = 210; Progress.Height = 22; Progress.Margin = new Padding(10, 6, 3, 3);
            r4.Controls.Add(BtnStart); r4.Controls.Add(BtnCancel); r4.Controls.Add(BtnReport); r4.Controls.Add(BtnVerifyCopy); r4.Controls.Add(BtnDiag); r4.Controls.Add(Progress);
            root.Controls.Add(r4);

            statusLabel = new Label(); statusLabel.AutoSize = true; statusLabel.Text = "Pronto. Motore integrato: nessun programma esterno richiesto."; statusLabel.Margin = new Padding(6, 4, 3, 4);
            root.Controls.Add(statusLabel);

            LogBox = new TextBox(); LogBox.Dock = DockStyle.Fill; LogBox.Multiline = true; LogBox.ReadOnly = true; LogBox.ScrollBars = ScrollBars.Vertical; LogBox.Font = new Font("Consolas", 8.5f);
            GroupBox g3 = new GroupBox(); g3.Text = "Registro"; g3.Dock = DockStyle.Fill; g3.Controls.Add(LogBox);
            root.Controls.Add(g3);
            // Due sezioni separate: dischi Blu-ray (flusso originale invariato) e conversione di singoli file video.
            Tabs = new TabControl(); Tabs.Dock = DockStyle.Fill;
            TabPage tpDisc = new TabPage("Blu-ray (BDMV)"); tpDisc.Controls.Add(root);
            TabPage tpConv = new TabPage("Converti file video");
            Converter = new ConvPanel(this); tpConv.Controls.Add(Converter);
            TabPage tpQueue = new TabPage("Coda di conversione");
            Queue = new QueuePanel(this, Path.Combine(Path.GetDirectoryName(Path.GetFullPath(settingsPath)), "coda.json")); tpQueue.Controls.Add(Queue);
            Tabs.TabPages.Add(tpDisc); Tabs.TabPages.Add(tpConv); Tabs.TabPages.Add(tpQueue);
            Controls.Add(Tabs);

            BtnBrowseSource.Click += delegate { using (FolderBrowserDialog d = new FolderBrowserDialog()) { d.Description = "Cartella del disco (che contiene BDMV) o cartella BDMV"; if (d.ShowDialog(this) == DialogResult.OK) TxtSource.Text = d.SelectedPath; } };
            BtnDest.Click += delegate { using (FolderBrowserDialog d = new FolderBrowserDialog()) { d.Description = "Cartella di destinazione del file MKV"; if (d.ShowDialog(this) == DialogResult.OK) TxtDest.Text = d.SelectedPath; } };
            BtnAnalyze.Click += delegate { StartAnalysis(TxtSource.Text.Trim()); };
            BtnStart.Click += delegate { StartJob(); };
            BtnCancel.Click += delegate { if (cancel != null) { cancel.Cancel(); statusLabel.Text = "Annullamento in corso..."; } };
            BtnReport.Click += delegate { if (LastResult != null && File.Exists(LastResult.ReportTxt)) ShowText("Report", File.ReadAllText(LastResult.ReportTxt, Encoding.UTF8)); else Info("Nessun report disponibile."); };
            BtnDiag.Click += delegate { ShowText("Diagnostica", DiagnosticText()); };
            BtnVerifyCopy.Click += delegate
            {
                if (IsBusy) return;
                string[] files = PickCopyFiles();
                if (files != null)
                {
                    LastCopyCheck = null;
                    statusLabel.Text = "Verifica copia MKV...";
                    StartWorker("verifica-copia", (c, st) => CopyCheck.Run(files[0], files[1], c, st));
                }
            };
            Titles.SelectedIndexChanged += delegate { FillCompatTracks(SelectedTitle); RefreshDetails(); UpdateAc3(); UpdateButtons(); };
            ChkAc3Ita.CheckedChanged += delegate { RefreshDetails(); };
            RbJellyfin.CheckedChanged += delegate { RefreshDetails(); UpdateAc3(); UpdateButtons(); };
            CompatTracks.ItemCheck += delegate { if (!fillingTracks && IsHandleCreated) BeginInvoke(new Action(delegate { RefreshDetails(); UpdateAc3(); })); };
            FormClosing += OnClosing;

            timer = new System.Windows.Forms.Timer(); timer.Interval = 200; timer.Tick += OnTick; timer.Start();
            UpdateButtons();
        }

        void Info(string m) { if (SilentMessages != null) { SilentMessages.Add("INFO: " + m); return; } MessageBox.Show(this, m, "BluRay Remux Studio", MessageBoxButtons.OK, MessageBoxIcon.Information); }
        void Error(string m) { if (SilentMessages != null) { SilentMessages.Add("ERRORE: " + m); return; } MessageBox.Show(this, m, "BluRay Remux Studio", MessageBoxButtons.OK, MessageBoxIcon.Error); }
        bool Ask(string m)
        {
            if (SilentMessages != null) { SilentMessages.Add("DOMANDA: " + m); return SilentAnswer != null && SilentAnswer(m); }
            return MessageBox.Show(this, m, "BluRay Remux Studio", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes;
        }

        void ShowText(string title, string text)
        {
            if (SilentMessages != null) { SilentMessages.Add("TESTO " + title + ": " + text); return; }
            Form f = new Form(); f.Text = title; f.Width = 900; f.Height = 650; f.StartPosition = FormStartPosition.CenterParent;
            TextBox t = new TextBox(); t.Dock = DockStyle.Fill; t.Multiline = true; t.ReadOnly = true; t.ScrollBars = ScrollBars.Both; t.WordWrap = false; t.Font = new Font("Consolas", 9f); t.Text = text;
            f.Controls.Add(t);
            f.ShowDialog(this);
        }

        string[] ChooseCopyFiles()
        {
            using (OpenFileDialog report = new OpenFileDialog())
            using (OpenFileDialog file = new OpenFileDialog())
            {
                report.Title = "1 di 2: scegli il report originale della conversione";
                report.Filter = "Report della conversione (*.json;*.txt)|*.json;*.txt";
                report.RestoreDirectory = true;
                string prior = LastResult == null ? "" : LastResult.ReportJson;
                if (!string.IsNullOrEmpty(prior)) { report.InitialDirectory = Path.GetDirectoryName(prior); report.FileName = Path.GetFileName(prior); }
                else report.InitialDirectory = string.IsNullOrEmpty(Settings.ReportsDir) ? Path.Combine(Brs.Settings.DataDir, "reports") : Settings.ReportsDir;
                if (report.ShowDialog(this) != DialogResult.OK) return null;
                file.Title = "2 di 2: scegli la copia MKV da confrontare (locale o sul NAS)";
                file.Filter = "Video Matroska (*.mkv)|*.mkv";
                file.RestoreDirectory = true;
                if (file.ShowDialog(this) != DialogResult.OK) return null;
                return new string[] { report.FileName, file.FileName };
            }
        }

        public string DiagnosticText()
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("BluRay Remux Studio - versione autonoma");
            sb.AppendLine("Eseguibile: " + Application.ExecutablePath);
            sb.AppendLine("Runtime .NET: " + Environment.Version + (Environment.Is64BitProcess ? " (64 bit)" : " (32 bit)"));
            sb.AppendLine("Motore: integrato (demux M2TS, mux Matroska, verifica) - nessun programma esterno, nessuna rete.");
            sb.AppendLine("Impostazioni: " + SettingsPath);
            sb.AppendLine("Report: " + Settings.GetReportsDir());
            sb.AppendLine();
            sb.AppendLine("Codec copiati: video HEVC (con HDR10, HDR10+, Dolby Vision BL/EL/RPU) e AVC; audio AC-3, E-AC-3, TrueHD (+ core AC-3),");
            sb.AppendLine("DTS / DTS-HD (core + estensione), LPCM stereo; sottotitoli PGS; capitoli dalla playlist.");
            sb.AppendLine("Non supportati (il job viene bloccato con il motivo): VC-1, MPEG-2, MVC/3D, LPCM multicanale, sottotitoli testuali,");
            sb.AppendLine("video picture-in-picture, playlist multi-angolo, clip usate solo in parte, sorgenti cifrate.");
            return sb.ToString();
        }

        public Title SelectedTitle { get { return Titles.SelectedItems.Count == 1 ? Titles.SelectedItems[0].Tag as Title : null; } }
        // ---- modalita' Compatibilita' Jellyfin: tracce scelte e piano mostrato prima dell'avvio
        class TrackItem { public TrackPlan P; public override string ToString() { return P.Describe() + (P.Channels > 0 ? " - " + P.Channels + " canali" : ""); } }

        void FillCompatTracks(Title t)
        {
            fillingTracks = true;
            CompatTracks.Items.Clear();
            if (t != null)
            {
                string def;
                List<string> sel = Compat.DefaultSelection(t, out def);
                foreach (TrackPlan p in t.Tracks.Where(x => x.Kind != "video" && x.Supported))
                    CompatTracks.Items.Add(new TrackItem { P = p }, sel.Contains(p.Key));
            }
            fillingTracks = false;
        }

        public List<string> CompatSelection(Title t, out string defaultAudio)
        {
            List<string> keys = new List<string>();
            foreach (object o in CompatTracks.CheckedItems) keys.Add(((TrackItem)o).P.Key);
            string def;
            Compat.DefaultSelection(t, out def);
            TrackPlan d = t.Tracks.FirstOrDefault(x => x.Key == def && keys.Contains(x.Key))
                ?? t.Tracks.FirstOrDefault(x => x.Kind == "audio" && x.Lang == "ita" && keys.Contains(x.Key))
                ?? t.Tracks.FirstOrDefault(x => x.Kind == "audio" && keys.Contains(x.Key));
            defaultAudio = d == null ? "" : d.Key;
            return keys;
        }

        public string CompatPlan(Title t, List<string> blockers)
        {
            string def;
            List<string> keys = CompatSelection(t, out def);
            Title c = Compat.Build(t, keys, def, blockers);
            if (ChkAc3Ita != null && ChkAc3Ita.Checked) { string w; TrackPlan a3 = Ac3Option.Available(c, out w); if (a3 != null) c.Ac3SourceKey = a3.Key; }
            return Compat.PlanText(t, c, blockers);
        }

        void RefreshDetails()
        {
            Title t = SelectedTitle;
            if (t == null) return;
            ShowTitle(t);
            if (RbJellyfin.Checked) Details.Text = CompatPlan(t, new List<string>()).Replace("\r\n", "\n").Replace("\n", Environment.NewLine);
        }


        // Titolo che verrebbe scritto con la modalita' e la selezione attuali (per l'idoneita' della traccia AC-3).
        public Title WorkTitle(Title t)
        {
            if (t == null || !RbJellyfin.Checked) return t;
            string def; List<string> keys = CompatSelection(t, out def);
            return Compat.Build(t, keys, def, new List<string>());
        }

        // Abilita l'opzione AC-3 solo se proponibile; altrimenti la disattiva e mostra il motivo (nessuna opzione finta).
        public void UpdateAc3()
        {
            Title t = SelectedTitle;
            string why = "";
            TrackPlan src = null;
            if (t == null) why = "seleziona un titolo";
            else if (t.Blockers.Count > 0) why = "titolo non supportato";
            else src = Ac3Option.Available(WorkTitle(t), out why);
            bool ok = src != null && !IsBusy;
            if (!ok) ChkAc3Ita.Checked = false;
            ChkAc3Ita.Enabled = ok;
            // il testo di una casella disattivata puo' non essere visibile con alcuni temi: l'etichetta ripete il nome dell'opzione
            LblAc3.Text = (FfLib.UsingUserDlls ? "[DLL FFmpeg SOSTITUITE: " + FfLib.UserDir + "] " : "") + (src != null ? "(sorgente: " + src.Describe() + " " + src.Channels + " canali)" : "Traccia italiana Dolby Digital 5.1 di compatibilità: non disponibile (" + why + ")");
        }

        // Sceglie (o annulla) una cartella ESPLICITA di DLL FFmpeg sostituite dall'utente. Effetto al prossimo avvio:
        // le DLL si caricano una sola volta per processo. Il PATH non viene mai usato. path != null: solo per i test.
        public void ChooseUserDlls(string path)
        {
            if (!string.IsNullOrEmpty(Settings.FfmpegUserDir) && path == null)
            {
                if (!Ask("DLL FFmpeg sostituite impostate:\r\n" + Settings.FfmpegUserDir + "\r\n\r\nTornare alle DLL ufficiali del pacchetto (impronte verificate)? L'effetto si ha al prossimo avvio del programma.")) return;
                Settings.FfmpegUserDir = "";
            }
            else
            {
                if (path == null)
                    using (FolderBrowserDialog d = new FolderBrowserDialog())
                    {
                        d.Description = "Cartella con " + string.Join(", ", FfLib.Dlls.Select(x => x[0]).ToArray()) + " (stessa ABI delle ufficiali)";
                        if (d.ShowDialog(this) != DialogResult.OK) return;
                        path = d.SelectedPath;
                    }
                path = Path.GetFullPath(path);
                if (!Ask("Usare le DLL FFmpeg in\r\n" + path + "\r\nal posto di quelle ufficiali?\r\n\r\nATTENZIONE: le impronte non saranno verificate. Al prossimo avvio il programma controlla nomi, versioni ABI (" + FfLib.AbiText + "), decodificatori dca/ac3, codificatore ac3 e filtri necessari; se qualcosa manca l'opzione AC-3 resta non disponibile. Ogni report segnalera' le DLL sostituite. Le altre tracce non dipendono da FFmpeg.")) return;
                Settings.FfmpegUserDir = path;
            }
            Settings.Save(SettingsPath);
            Info("Impostazione salvata. Riavviare BluRay Remux Studio per caricare le DLL " + (Settings.FfmpegUserDir.Length > 0 ? "sostituite." : "ufficiali."));
        }

        void UpdateButtons()
        {
            bool b = IsBusy;
            BtnAnalyze.Enabled = !b; BtnBrowseSource.Enabled = !b; BtnDest.Enabled = !b;
            BtnStart.Enabled = !b && SelectedTitle != null;
            BtnCancel.Enabled = b;
            BtnVerifyCopy.Enabled = !b;
            BtnReport.Enabled = !b && LastResult != null;
            UpdateAc3();
        }

        public void RefreshTitles()
        {
            Titles.BeginUpdate();
            Titles.Items.Clear();
            if (Analysis != null)
                foreach (SourceInfo s in Analysis.Sources)
                    foreach (Title t in s.Titles)
                    {
                        List<string> fl = new List<string>();
                        if (t.Flags.ProbableExtra) fl.Add("breve/extra");
                        if (t.Flags.Ambiguous) fl.Add("ambigua");
                        if (t.Flags.Duplicate) fl.Add("duplicato di " + t.Flags.DuplicateOf);
                        ListViewItem it = new ListViewItem(new string[] { t.Name, PathUtil.Duration(t.Duration), t.Clips.Count.ToString(), t.Chapters.Count.ToString(),
                            t.Blockers.Count > 0 ? "Non supportato" : (Jobs.HasDerivedDovi(t) ? "DV ricavato: archivio bloccato" : "Remux possibile"), string.Join(", ", fl.ToArray()) });
                        it.Tag = t;
                        if (t.Blockers.Count > 0) it.ForeColor = Color.Firebrick;
                        Titles.Items.Add(it);
                    }
            Titles.EndUpdate();
            Details.Text = Analysis == null ? "" : "Seleziona un titolo per vederne tracce e segnalazioni." + Environment.NewLine + string.Join(Environment.NewLine, Analysis.Warnings.ToArray());
            UpdateButtons();
        }

        public bool SelectTitleByName(string name)
        {
            foreach (ListViewItem it in Titles.Items) if (((Title)it.Tag).Name == name) { it.Selected = true; it.Focused = true; ShowTitle((Title)it.Tag); UpdateButtons(); return true; }
            return false;
        }

        void ShowTitle(Title t)
        {
            if (t == null) return;
            StringBuilder sb = new StringBuilder();
            sb.AppendLine(t.DisplayName);
            sb.AppendLine("Durata " + PathUtil.Duration(t.Duration) + ", " + t.Clips.Count + " clip, " + t.Chapters.Count + " capitoli, circa " + PathUtil.Bytes(t.EstimatedBytes));
            sb.AppendLine("Clip: " + string.Join(" + ", t.Clips.Select(c => c.Name).ToArray()));
            sb.AppendLine();
            if (t.Blockers.Count > 0) { sb.AppendLine("NON SUPPORTATO dal motore integrato:"); foreach (string b in t.Blockers.Distinct()) sb.AppendLine(" - " + b); sb.AppendLine(); }
            sb.AppendLine("Tracce che verranno copiate senza ricodifica:");
            foreach (TrackPlan p in t.Tracks)
            {
                string x = " - " + p.Describe();
                if (p.Kind == "video") { string f = Analyzer.Features(p); if (f.Length > 0) x += " - " + f; }
                else if (p.Channels > 0) x += " - " + p.Channels + " canali, " + p.SampleRate + " Hz";
                if (!p.Supported) x += "  [NON SUPPORTATA: " + p.Reason + "]";
                sb.AppendLine(x);
            }
            if (!t.Scanned && t.Blockers.Count == 0) sb.AppendLine("(parametri dei codec non ancora letti)");
            if (t.Notes.Count > 0) { sb.AppendLine(); sb.AppendLine("Note:"); foreach (string n in t.Notes.Distinct()) sb.AppendLine(" - " + n); }
            Details.Text = sb.ToString();
            TxtName.Text = Jobs.DefaultOutputName(t);
        }

        void StartWorker(string kind, Func<CancelFlag, JobState, object> work)
        {
            string why; if (QueueBusy(out why)) { statusLabel.Text = why; Error(why); return; }
            cancel = new CancelFlag(); state = new JobState();
            workerKind = kind; workerDone = false; workerResult = null; workerError = null;
            CancelFlag c = cancel; JobState st = state;
            worker = new Thread(delegate ()
            {
                try { workerResult = work(c, st); }
                catch (Exception ex) { workerError = ex; }
                finally { workerDone = true; }
            });
            worker.IsBackground = true;
            worker.Start();
            UpdateButtons();
        }

        public void StartAnalysis(string path)
        {
            if (IsBusy) return;
            if (string.IsNullOrEmpty(path)) { Error("Indica la cartella del disco (BDMV)."); return; }
            Analysis = null; RefreshTitles();
            statusLabel.Text = "Analisi in corso...";
            Settings s = Settings;
            StartWorker("analisi", (c, st) => Analyzer.Analyze(s, path, c, st));
        }

        public void StartJob()
        {
            if (IsBusy) return;
            Title t = SelectedTitle;
            if (t == null) { Error("Seleziona un titolo dall'elenco."); return; }
            if (t.Blockers.Count > 0) { Error("Il titolo " + t.Name + " non e' supportato dal motore integrato:\n- " + string.Join("\n- ", t.Blockers.Distinct().ToArray())); return; }
            bool ca = false, ce = false;
            if (t.Flags.Ambiguous) { ca = Ask("La playlist " + t.Name + " ha una durata simile a " + string.Join(", ", t.Flags.AmbiguousWith.ToArray()) + ".\nHai verificato che sia il titolo giusto? Continuare?"); if (!ca) return; }
            if (t.Flags.ProbableExtra) { ce = Ask("La playlist " + t.Name + " e' breve (probabile extra/menu). Continuare comunque?"); if (!ce) return; }
            bool jelly = RbJellyfin.Checked, allowUnverified = false;
            List<string> keys = null; string defAudio = "";
            if (jelly)
            {
                // il piano (copiato / escluso / aggiunto / convertito / limiti) va mostrato e confermato PRIMA dell'avvio
                List<string> cb = new List<string>();
                string plan = CompatPlan(t, cb);
                if (cb.Count > 0) { Error(plan); return; }
                Details.Text = plan.Replace("\r\n", "\n").Replace("\n", Environment.NewLine); Details.SelectionStart = 0; Details.ScrollToCaret();
                if (!Ask("COPIA DI COMPATIBILITA' JELLYFIN: il piano completo (cosa viene copiato, escluso, aggiunto, convertito e i limiti per PGS, HDR e client) e' nel riquadro Dettagli.\nL'archivio non viene toccato; nessun Direct Play e' garantito senza prova sull'apparecchio.\nCreare questa copia separata?")) return;
                keys = CompatSelection(t, out defAudio);
            }
            else if (Jobs.HasDerivedDovi(t))
            {
                if (!ChkUnverified.Checked) { Error(Jobs.DerivedBlock); return; }
                allowUnverified = Ask("ATTENZIONE: Dolby Vision ricavato (non dichiarato dal disco).\nL'MKV NON potra' essere certificato: verra' conservato solo come copia separata NON VERIFICATA, con report, nella sottocartella \"" + Jobs.UnverifiedFolder + "\" della destinazione. Non sostituisce l'originale.\nIl remux completo richiede molto tempo. Continuare?");
                if (!allowUnverified) return;
            }
            JobRequest req;
            try { req = Jobs.NewRequest(t, TxtDest.Text.Trim(), TxtName.Text.Trim(), ca, ce); }
            catch (Exception ex) { Error(ex.Message); return; }
            req.Mode = jelly ? "jellyfin" : "archivio";
            req.AllowUnverifiedCopy = allowUnverified;
            req.CompatKeys = keys; req.CompatDefaultAudio = defAudio;
            if (ChkAc3Ita.Checked && ChkAc3Ita.Enabled)
            {
                string why; TrackPlan a3 = Ac3Option.Available(WorkTitle(t), out why);
                if (a3 == null) { Error("Traccia italiana Dolby Digital 5.1 di compatibilita' non disponibile: " + why); return; }
                if (!Ask("Verra' AGGIUNTA una traccia italiana Dolby Digital (AC-3) 5.1 di compatibilita', convertita con perdita da " + a3.Describe() + ".\nLe tracce originali (video, audio, sottotitoli, capitoli) e il loro predefinito restano invariati; la nuova traccia non e' predefinita.\nContinuare?")) return;
                req.AddAc3Ita = true;
            }
            Settings.Destination = req.Destination;
            try { Settings.Save(SettingsPath); } catch (Exception ex) { LogBox.AppendText("Impostazioni non salvate: " + ex.Message + Environment.NewLine); }
            statusLabel.Text = "Remux in corso: " + t.Name;
            Settings s = Settings;
            StartWorker("job", (c, st) => Jobs.Run(s, req, c, st));
        }

        void OnTick(object sender, EventArgs e)
        {
            if (state != null)
            {
                string[] lines = state.DrainLog(500);
                if (lines.Length > 0) LogBox.AppendText(string.Join(Environment.NewLine, lines) + Environment.NewLine);
                double p = state.Progress;
                Progress.Value = p >= 0 ? (int)Math.Max(0, Math.Min(100, p)) : 0;
                if (worker != null && state.Phase.Length > 0) statusLabel.Text = state.Phase + (p >= 0 ? " (" + p.ToString("0") + "%)" : "");
            }
            if (worker != null && workerDone) Complete();
        }

        public event Action<string> WorkCompleted;

        void Complete()
        {
            worker = null;
            if (state != null) { string[] lines = state.DrainLog(100000); if (lines.Length > 0) LogBox.AppendText(string.Join(Environment.NewLine, lines) + Environment.NewLine); }
            string kind = workerKind;
            if (workerError != null) { statusLabel.Text = "Errore: " + workerError.Message; Error(workerError.Message); }
            else if (kind == "analisi")
            {
                Analysis = workerResult as AnalysisResult;
                RefreshTitles();
                int n = Analysis == null ? 0 : Analysis.Sources.Sum(x => x.Titles.Count);
                statusLabel.Text = cancel != null && cancel.IsCancelled ? "Analisi annullata" : "Analisi completata: " + n + " titoli. Scegli il titolo da archiviare.";
            }
            else if (kind == "verifica-copia")
            {
                LastCopyCheck = (CopyResult)workerResult;
                statusLabel.Text = LastCopyCheck.Message;
                LogBox.AppendText(LastCopyCheck.Message + Environment.NewLine);
                if (LastCopyCheck.Details.Length > 0) LogBox.AppendText(LastCopyCheck.Details + Environment.NewLine);
                if (LastCopyCheck.Status == CopyStatus.Identical) Info(LastCopyCheck.Message);
                else if (LastCopyCheck.Status != CopyStatus.Cancelled) Error(LastCopyCheck.Message);
            }
            else if (kind == "job")
            {
                LastResult = workerResult as JobResult;
                if (LastResult != null)
                {
                    string saved = LastResult.Published ? "File pubblicato: " + LastResult.FinalPath :
                        LastResult.UnverifiedPath.Length > 0 ? "Copia NON VERIFICATA salvata in: " + LastResult.UnverifiedPath : "Nessun file pubblicato.";
                    statusLabel.Text = "Esito: " + LastResult.Status + " - " + saved;
                    string msg = "Esito: " + LastResult.Status + Environment.NewLine + saved;
                    if (LastResult.Reasons.Count > 0) msg += Environment.NewLine + Environment.NewLine + string.Join(Environment.NewLine, LastResult.Reasons.Take(12).ToArray());
                    if (LastResult.Published) Info(msg);
                    else if (LastResult.UnverifiedPath.Length > 0)
                    {
                        if (SilentMessages != null) SilentMessages.Add("AVVISO: " + msg);
                        else MessageBox.Show(this, msg, "BluRay Remux Studio", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    }
                    else Error(msg);
                }
            }
            Progress.Value = 0;
            UpdateButtons();
            if (WorkCompleted != null) WorkCompleted(kind);
        }

        void OnClosing(object sender, FormClosingEventArgs e)
        {
            bool conv = Converter != null && Converter.IsBusy, queue = Queue != null && Queue.IsBusy;
            if (!IsBusy && !conv && !queue) return;
            // se Windows si sta spegnendo non si aspetta una risposta: la coda riprendera' al prossimo avvio
            if (e.CloseReason != CloseReason.WindowsShutDown && !Ask("Un'operazione e' in corso. Annullarla e chiudere?" + (queue ? " La coda resta salvata e potra' riprendere." : ""))) { e.Cancel = true; return; }
            if (queue) Queue.CancelAndWait(30000);
            if (conv) Converter.CancelAndWait(15000);
            if (!IsBusy) return;
            cancel.Cancel();
            Thread w = worker;
            if (w != null) w.Join(15000);
        }
    }
}

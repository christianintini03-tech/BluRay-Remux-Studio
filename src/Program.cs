// Punto d'ingresso di BluRayRemuxStudio.exe (versione autonoma, motore integrato).
// Opzioni: --settings <file.json>  impostazioni alternative
//          --smoke-test <file.txt> apre la finestra, la chiude appena mostrata e scrive l'esito nel file indicato
//          --verifica-copia <report> <copia.mkv>   confronto di una copia con il report originale
//          --riprendi-coda         apre la finestra e riprende da sola la coda salvata
//          --analizza-file <file> / --converti <file> --preset ... --destinazione ...   convertitore di file video
using System;
using System.IO;
using System.Text;
using System.Windows.Forms;

namespace Brs
{
    static class Program
    {
        static string LogDir { get { return Path.Combine(Settings.DataDir, "logs"); } }

        static void LogError(Exception ex)
        {
            try
            {
                Directory.CreateDirectory(LogDir);
                File.AppendAllText(Path.Combine(LogDir, "errori.txt"), DateTime.Now.ToString("s") + "  " + ex + Environment.NewLine + Environment.NewLine, new UTF8Encoding(true));
            }
            catch { }
        }

        const string ConvUsage =
            "Uso: BluRayRemuxStudio.exe --analizza-file <file> [--preset copia-mkv|copia-mp4|mp4-compatibile]\r\n" +
            "     BluRayRemuxStudio.exe --converti <file> --preset copia-mkv|copia-mp4|mp4-compatibile --destinazione <cartella>\r\n" +
            "                           [--nome <nome senza estensione>] [--accetta-esclusioni] [--settings <file.json>]\r\n" +
            "Codici di uscita: 0 verificato e pubblicato, 1 errore/non conforme, 2 parametri errati, 3 bloccato o da confermare, 4 annullato.";

        // Conversione senza interfaccia (usata anche dal collaudo sull'eseguibile). Nessuna DLL FFmpeg caricata.
        static int ConvertCli(string[] args)
        {
            // output in UTF-8 (nomi di file con lettere accentate) quando e' reindirizzato su file o pipe
            if (Console.IsOutputRedirected) Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true });
            if (Console.IsErrorRedirected) Console.SetError(new StreamWriter(Console.OpenStandardError(), new UTF8Encoding(false)) { AutoFlush = true });
            bool analyze = args[0] == "--analizza-file";
            if (args.Length < 2) { Console.Error.WriteLine(ConvUsage); return 2; }
            string src = args[1], dest = null, name = null, presetKey = null, settingsPath = null;
            bool accept = false; double cancelAt = -1, decodeSec = 120;
            for (int i = 2; i < args.Length; i++)
            {
                string a = args[i];
                if (a == "--preset" && i + 1 < args.Length) presetKey = args[++i];
                else if (a == "--destinazione" && i + 1 < args.Length) dest = args[++i];
                else if (a == "--nome" && i + 1 < args.Length) name = args[++i];
                else if (a == "--settings" && i + 1 < args.Length) settingsPath = Path.GetFullPath(args[++i]);
                else if (a == "--accetta-esclusioni") accept = true;
                else if (a == "--prova-annulla-al" && i + 1 < args.Length) cancelAt = double.Parse(args[++i], System.Globalization.CultureInfo.InvariantCulture);
                else if (a == "--prova-decodifica-secondi" && i + 1 < args.Length) decodeSec = double.Parse(args[++i], System.Globalization.CultureInfo.InvariantCulture);
                else { Console.Error.WriteLine("Parametro non riconosciuto: " + a); Console.Error.WriteLine(ConvUsage); return 2; }
            }
            ConvPreset preset = ConvPreset.CopyMkv;
            if (presetKey != null && !Conv.TryPreset(presetKey, out preset)) { Console.Error.WriteLine("Preset sconosciuto: " + presetKey); Console.Error.WriteLine(ConvUsage); return 2; }
            try
            {
                if (!File.Exists(src)) { Console.Error.WriteLine("File non trovato: " + src); return 3; }
                if (analyze)
                {
                    MediaInfo mi = Conv.Probe(Path.GetFullPath(src));
                    Console.WriteLine(Conv.Describe(mi).TrimEnd());
                    ConvPreset[] list = presetKey != null ? new[] { preset } : new[] { ConvPreset.CopyMkv, ConvPreset.CopyMp4, ConvPreset.Mp4Compat };
                    bool anyOk = false;
                    foreach (ConvPreset p in list)
                    {
                        ConvPlan plan = Conv.Plan(mi, p);
                        Console.WriteLine(); Console.WriteLine(plan.Text().TrimEnd());
                        if (plan.Blockers.Count == 0) anyOk = true;
                    }
                    return anyOk ? 0 : 3;
                }
                if (presetKey == null || string.IsNullOrEmpty(dest)) { Console.Error.WriteLine("--preset e --destinazione sono obbligatori."); Console.Error.WriteLine(ConvUsage); return 2; }
                Settings settings = Settings.Load(settingsPath ?? Settings.DefaultPath);
                ConvRequest req = new ConvRequest { Source = Path.GetFullPath(src), Destination = dest, OutputName = name ?? "", Preset = preset, AcceptExclusions = accept, TestCancelAtPercent = cancelAt, DecodeCheckSeconds = decodeSec };
                JobState st = new JobState();
                CancelFlag cancel = new CancelFlag();
                Console.CancelKeyPress += (s, e) => { e.Cancel = true; cancel.Cancel(); Console.Error.WriteLine("Annullamento richiesto..."); };
                System.Threading.Thread pump = new System.Threading.Thread(() =>
                {
                    string last = "";
                    while (true)
                    {
                        foreach (string l in st.DrainLog(500)) Console.Error.WriteLine("  " + l);
                        string ph = st.Phase; if (ph != last) { last = ph; }
                        System.Threading.Thread.Sleep(100);
                    }
                }) { IsBackground = true };
                pump.Start();
                ConvResult r = Conv.Run(settings, req, cancel, st);
                foreach (string l in st.DrainLog(100000)) Console.Error.WriteLine("  " + l);
                Console.WriteLine("ESITO: " + r.Status);
                if (r.Published) Console.WriteLine("FILE: " + r.FinalPath);
                if (r.DecodeCheck.Length > 0) Console.WriteLine("DECODIFICA: " + r.DecodeCheck);
                foreach (string x in r.Reasons) Console.WriteLine("MOTIVO: " + x);
                foreach (string x in r.Warnings) Console.WriteLine("AVVISO: " + x);
                if (r.ReportTxt.Length > 0) Console.WriteLine("REPORT: " + r.ReportTxt);
                return r.ExitCode;
            }
            catch (Exception ex)
            {
                LogError(ex);
                Console.Error.WriteLine("Errore: " + ex.Message);
                return 1;
            }
        }

        [STAThread]
        static int Main(string[] args)
        {
            // Modalità senza interfaccia: utile per verifiche dopo la copia sul NAS.
            // Non caricare impostazioni o DLL dei codec, non creare file e non aprire finestre.
            if (args.Length > 0 && args[0] == "--verifica-copia")
            {
                if (args.Length != 3) { Console.Error.WriteLine("Uso: BluRayRemuxStudio.exe --verifica-copia <report.json|report.txt> <copia.mkv>"); return 2; }
                CopyResult result = CopyCheck.Run(args[1], args[2], null, null);
                Console.WriteLine(result.Message);
                if (result.Details.Length > 0) Console.WriteLine(result.Details);
                return result.ExitCode;
            }
            if (args.Length > 0 && (args[0] == "--converti" || args[0] == "--analizza-file")) return ConvertCli(args);
            string settingsPath = Settings.DefaultPath, smokeOut = null, ffUser = null; bool resumeQueue = false;
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "--settings" && i + 1 < args.Length) settingsPath = Path.GetFullPath(args[++i]);
                else if (args[i] == "--smoke-test" && i + 1 < args.Length) smokeOut = Path.GetFullPath(args[++i]);
                else if (args[i] == "--riprendi-coda") resumeQueue = true;
                else if (args[i] == "--ffmpeg-utente" && i + 1 < args.Length) ffUser = args[++i];
            }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += delegate (object s, System.Threading.ThreadExceptionEventArgs e)
            {
                LogError(e.Exception);
                if (smokeOut == null) MessageBox.Show("Errore imprevisto: " + e.Exception.Message + "\r\nDettagli in logs\\errori.txt", "BluRay Remux Studio", MessageBoxButtons.OK, MessageBoxIcon.Error);
            };
            try
            {
                Settings settings;
                try { settings = Settings.Load(settingsPath); }
                catch (Exception ex)
                {
                    LogError(ex);
                    if (smokeOut != null) throw;
                    MessageBox.Show("Impostazioni non leggibili (" + settingsPath + "): " + ex.Message + "\r\nVerranno usati i valori predefiniti.",
                        "BluRay Remux Studio", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    settings = new Settings();
                }
                // DLL FFmpeg sostituite: solo da un percorso indicato esplicitamente (argomento o impostazioni), mai dal PATH
                string fu = ffUser ?? settings.FfmpegUserDir;
                if (!string.IsNullOrEmpty(fu)) FfLib.UserDir = fu;
                using (MainForm f = new MainForm(settings, settingsPath))
                {
                    if (smokeOut != null)
                    {
                        string info = "";
                        f.Shown += delegate
                        {
                            info = "SMOKE OK titolo=\"" + f.Text + "\" pulsanti_avvio=" + (f.BtnStart != null) + " visibile=" + f.Visible + " 64bit=" + Environment.Is64BitProcess + " verifica_copia=" + (f.BtnVerifyCopy != null && f.BtnVerifyCopy.Enabled);
                            string ffw; bool ffok = FfLib.Ensure(out ffw);
                            info += " ac3_default_spenta=" + !f.ChkAc3Ita.Checked + " librerie_ac3=" + (ffok ? "OK " + FfLib.Dir : "NO (" + ffw + ")") + " sostituite=" + FfLib.UsingUserDlls + " versione=" + FfLib.Version + " licenza=" + FfLib.License;
                            f.Close();
                        };
                        Application.Run(f);
                        File.WriteAllText(smokeOut, info.Length > 0 ? info : "SMOKE FALLITO: finestra non mostrata", new UTF8Encoding(false));
                        return info.Length > 0 ? 0 : 1;
                    }
                    if (resumeQueue) { f.Tabs.SelectedIndex = 2; f.Queue.AutoResume = true; }
                    Application.Run(f);
                }
                return 0;
            }
            catch (Exception ex)
            {
                LogError(ex);
                if (smokeOut != null) { try { File.WriteAllText(smokeOut, "SMOKE FALLITO: " + ex.Message, new UTF8Encoding(false)); } catch { } return 1; }
                MessageBox.Show("Errore all'avvio: " + ex.Message, "BluRay Remux Studio", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 1;
            }
        }
    }
}

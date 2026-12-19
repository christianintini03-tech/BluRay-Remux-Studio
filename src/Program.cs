// Punto d'ingresso di BluRayRemuxStudio.exe (versione autonoma, motore integrato).
// Opzioni: --settings <file.json>  impostazioni alternative
//          --smoke-test <file.txt> apre la finestra, la chiude appena mostrata e scrive l'esito nel file indicato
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
            string settingsPath = Settings.DefaultPath, smokeOut = null, ffUser = null;
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "--settings" && i + 1 < args.Length) settingsPath = Path.GetFullPath(args[++i]);
                else if (args[i] == "--smoke-test" && i + 1 < args.Length) smokeOut = Path.GetFullPath(args[++i]);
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

// Test dell'opzione "traccia italiana Dolby Digital 5.1 di compatibilita'". Il DTS 5.1 di prova e' VERO: viene
// codificato qui con il codificatore DTS di FFmpeg (stesse DLL integrate) da sei segnali "chirp" diversi per canale,
// cosi' ordine dei canali e sincronismo sono misurabili. Nessun file esterno, nessun programma esterno.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Windows.Forms;
using System.Diagnostics;
using Brs;

namespace BrsTest
{
    public static partial class Program
    {
        static List<byte[]> dtsCache;

        // DTS 5.1(side) VERO di prova (6 chirp diversi per canale), generato una volta con un FFmpeg completo
        // (BrsDiagnosi genera-dts-prova, vedi tools\DtsProva.cs): le DLL minime ufficiali non contengono un codificatore DTS.
        public const string DtsFixtureSha = "45d83c27670fb760f887650f1444250bd872713a2288f5b46db404d8ce24b7f5";
        static List<byte[]> SynthDts(double seconds)
        {
            if (dtsCache != null) return dtsCache;
            string p = Path.Combine(BuildDir, "tests", "fixtures", "dts51-chirp-7s.bin");
            if (!File.Exists(p)) throw new TestFailed("file DTS di prova assente: " + p);
            Eq(DtsFixtureSha, FfLib.Sha(p), "impronta del DTS di prova");
            List<byte[]> outp = new List<byte[]>();
            using (BinaryReader r = new BinaryReader(File.OpenRead(p)))
                while (r.BaseStream.Position < r.BaseStream.Length) { int n = r.ReadInt32(); outp.Add(r.ReadBytes(n)); }
            if (outp.Count < 100 || outp[0][0] != 0x7F || outp[0][1] != 0xFE) throw new TestFailed("DTS di prova non valido (" + outp.Count + " frame)");
            dtsCache = outp;
            return outp;
        }
        static FxOptions Ac3Fx() { return new FxOptions { Kind = "p7", TwoClips = false, Frames = 168, ItaDts = true, RealDts = SynthDts(7.2) }; }

        // impronte per traccia (tempo, keyframe, dati) e TrackEntry senza TrackUID, lette con il lettore integrato
        static Dictionary<int, string> TrackSeq(string path, out MkvFile f)
        {
            Dictionary<int, SHA256> h = new Dictionary<int, SHA256>();
            MkvReader rd = new MkvReader(path, null);
            rd.OnBlock = (tr, ms, key, data, off, len) =>
            {
                SHA256 s; if (!h.TryGetValue(tr, out s)) { s = SHA256.Create(); h[tr] = s; }
                byte[] meta = BitConverter.GetBytes(ms).Concat(new byte[] { (byte)(key ? 1 : 0) }).Concat(BitConverter.GetBytes(len)).ToArray();
                s.TransformBlock(meta, 0, meta.Length, null, 0); s.TransformBlock(data, off, len, null, 0);
            };
            f = rd.Read();
            Dictionary<int, string> r = new Dictionary<int, string>();
            foreach (KeyValuePair<int, SHA256> kv in h) { kv.Value.TransformFinalBlock(new byte[0], 0, 0); r[kv.Key] = Hex.Of(kv.Value.Hash); }
            return r;
        }

        static byte[] NoUid(byte[] body)
        {
            MemoryStream m = new MemoryStream(); int p = 0;
            while (p < body.Length)
            {
                int st = p, b = body[p]; int il = b >= 0x80 ? 1 : b >= 0x40 ? 2 : b >= 0x20 ? 3 : 4;
                uint id = 0; for (int i = 0; i < il; i++) id = (id << 8) | body[p + i]; p += il;
                int s0 = body[p], sl = 1, mask = 0x80; while ((s0 & mask) == 0) { sl++; mask >>= 1; }
                long v = s0 & (mask - 1); for (int i = 1; i < sl; i++) v = (v << 8) | body[p + i];
                p += sl + (int)v;
                if (id != 0x73C5) m.Write(body, st, p - st);
            }
            return m.ToArray();
        }

        // Regole di idoneita': sorgente italiana DTS 5.1, nessun duplicato, niente 5.1 simulato, una sola clip.
        static void T_Ac3Option(string name)
        {
            Func<TrackPlan[], int, Title> T = (tr, clips) => { Title t = new Title(); t.Tracks.Add(new TrackPlan { Kind = "video", Pid = 0x1011, Coding = 0x24 }); t.Tracks.AddRange(tr); for (int i = 0; i < clips; i++) t.Clips.Add(new ClipRef { Name = "0000" + i }); return t; };
            TrackPlan dtsIta = new TrackPlan { Kind = "audio", Pid = 0x1104, Coding = 0x86, CodingName = "DTS-HD Master Audio", Lang = "ita", Channels = 6 };
            string why;
            TrackPlan s = Ac3Option.Source(T(new[] { dtsIta }, 1), out why);
            Ok(s != null && s.Pid == 0x1104, "DTS-HD MA italiano 5.1: proponibile (" + why + ")");
            Ok(Ac3Option.Source(T(new[] { dtsIta, new TrackPlan { Kind = "audio", Pid = 0x1103, Coding = 0x81, Lang = "ita", Channels = 6 } }, 1), out why) == null && why.Contains("gia'"), "AC-3 italiano 5.1 gia' presente: nessun duplicato (" + why + ")");
            Ok(Ac3Option.Source(T(new[] { dtsIta, new TrackPlan { Kind = "audio", Pid = 0x1100, Coding = 0x83, Role = "core", Lang = "ita", Channels = 6 } }, 1), out why) == null, "core AC-3 italiano (TrueHD) gia' presente: nessun duplicato");
            TrackPlan d8 = dtsIta.Clone(); d8.Channels = 8;
            Ok(Ac3Option.Source(T(new[] { d8 }, 1), out why) == null && why.Contains("non riduce il 7.1"), "7.1: nessun downmix (" + why + ")");
            TrackPlan d2 = dtsIta.Clone(); d2.Channels = 2;
            Ok(Ac3Option.Source(T(new[] { d2 }, 1), out why) == null && why.Contains("non simula"), "stereo: nessun 5.1 simulato");
            TrackPlan eng = dtsIta.Clone(); eng.Lang = "eng";
            Ok(Ac3Option.Source(T(new[] { eng }, 1), out why) == null && why.Contains("nessuna traccia audio italiana"), "nessun italiano");
            TrackPlan thd = new TrackPlan { Kind = "audio", Pid = 0x1100, Coding = 0x83, Lang = "ita", Channels = 6 };
            Ok(Ac3Option.Source(T(new[] { thd }, 1), out why) == null, "TrueHD italiano: non supportato come sorgente in questa versione");
            Ok(Ac3Option.Source(T(new[] { dtsIta }, 2), out why) == null && why.Contains("2 clip"), "titolo con piu' clip: non disponibile");
        }

        // Librerie assenti: opzione non selezionabile nella UI, job bloccato con il motivo, nessun file creato.
        static void T_Ac3NoLibs(string name)
        {
            string d = Dir(name), root = Path.Combine(d, "disco"), dest = Path.Combine(d, "uscita");
            Directory.CreateDirectory(dest);
            Fx.Disc(root, Ac3Fx(), false);
            Settings s = NewSettings(d);
            Title t = FindTitle(Analyzer.Analyze(s, root, new CancelFlag(), new JobState()), "00001.mpls");
            FfLib.TestDirOverride = Path.Combine(d, "ffmpeg-assente"); FfLib.ResetForTests();
            try
            {
                string why;
                Ok(Ac3Option.Available(t, out why) == null && why.Contains("non presenti"), "opzione non disponibile senza librerie: " + why);
                using (MainForm f = new MainForm(s, Path.Combine(d, "config", "s.json")))
                {
                    IntPtr hw = f.Handle, hl = f.Titles.Handle;   // selezione della ListView solo con le finestre create
                    f.Analysis = Analyzer.Analyze(s, root, new CancelFlag(), new JobState()); f.RefreshTitles();
                    Ok(f.SelectTitleByName("00001.mpls"), "titolo selezionabile");
                    f.UpdateAc3();
                    Ok(!f.ChkAc3Ita.Enabled && !f.ChkAc3Ita.Checked && f.LblAc3.Text.Contains("non presenti") && f.LblAc3.Text.Contains("Dolby Digital 5.1"), "UI: opzione disattivata con il motivo: " + f.LblAc3.Text);
                }
                JobRequest req = Jobs.NewRequest(t, dest, "", true, true); req.AddAc3Ita = true;
                JobResult r = Jobs.Run(s, req, new CancelFlag(), new JobState(), 1L << 40);
                Eq("Bloccato", r.Status, "job con opzione e librerie assenti");
                Ok(r.Reasons.Any(x => x.Contains("non disponibile") && x.Contains("Nessun file creato")), "motivo riportato: " + Reasons(r));
                NoOutput(dest);
            }
            finally { FfLib.TestDirOverride = null; FfLib.ResetForTests(); }
        }

        // Con e senza opzione sullo stesso disco: tracce originali identiche, AC-3 aggiunta verificata (canali, ordine, sincronismo).
        static void T_Ac3Job(string name)
        {
            string d = Dir(name), root = Path.Combine(d, "disco"), dA = Path.Combine(d, "senza"), dB = Path.Combine(d, "con");
            Directory.CreateDirectory(dA); Directory.CreateDirectory(dB);
            FxExpect ex = Fx.Disc(root, Ac3Fx(), false);
            Settings s = NewSettings(d);
            Title t = FindTitle(Analyzer.Analyze(s, root, new CancelFlag(), new JobState()), "00001.mpls");
            string why;
            TrackPlan a3 = Ac3Option.Available(t, out why);
            Ok(a3 != null && a3.Pid == 0x1101 && a3.Channels == 6, "sorgente DTS italiana 5.1 proponibile: " + why);
            JobResult rA = RunJob(s, t, dA);
            Eq("Verificato", rA.Status, "senza opzione: " + Reasons(rA));
            JobRequest req = Jobs.NewRequest(t, dB, "", true, true); req.AddAc3Ita = true;
            JobResult rB = Jobs.Run(s, req, new CancelFlag(), new JobState(), 1L << 40);
            Eq("Verificato", rB.Status, "con opzione: " + Reasons(rB) + " " + string.Join(" | ", rB.Checks.Where(k => k.Status != CheckStatus.OK).Select(k => k.Area + " " + k.Item + ": " + k.Actual).ToArray()));
            Ok(rB.Mode.Contains("Dolby Digital 5.1 di compatibilita'") && File.ReadAllText(rB.ReportTxt).Contains("compressione con perdita"), "modalita' e report dichiarano la traccia aggiunta con perdita");
            string[] ch = { "FL", "FR", "FC", "LFE", "SL", "SR" };
            foreach (string c in ch) Ok(rB.Checks.Any(k => k.Item == "Canale " + c + ": posizione e livello" && k.Status == CheckStatus.OK), "canale " + c + " nella posizione giusta");
            Ok(rB.Checks.Any(k => k.Item.StartsWith("Sincronismo con la sorgente") && k.Status == CheckStatus.OK), "sincronismo misurato e OK");
            Ok(FfLib.UsingUserDlls == rB.Warnings.Any(w => w.Contains("SOSTITUITE DALL'UTENTE")) && FfLib.UsingUserDlls == File.ReadAllText(rB.ReportTxt).Contains("SOSTITUITE"), "avviso nel report se e solo se le DLL sono sostituite dall'utente");
            if (!FfLib.UsingUserDlls) Ok(FfLib.Version == FfLib.Revision + "-brs-audio" && FfLib.License.StartsWith("LGPL version 2.1"), "DLL ufficiali minime: " + FfLib.Version + " " + FfLib.License);
            MkvFile fa, fb;
            Dictionary<int, string> ha = TrackSeq(rA.FinalPath, out fa), hb = TrackSeq(rB.FinalPath, out fb);
            Eq(fa.Tracks.Count + 1, fb.Tracks.Count, "una sola traccia in piu'");
            for (int i = 0; i < fa.Tracks.Count; i++)
            {
                int n = fa.Tracks[i].Number;
                Ok(ha[n] == hb[n], "traccia " + n + " (" + fa.Tracks[i].CodecId + "): blocchi, tempi e flag identici con e senza opzione");
                Ok(NoUid(fa.RawTrackEntries[i]).SequenceEqual(NoUid(fb.RawTrackEntries[i])), "traccia " + n + ": intestazione identica (escluso TrackUID), predefinito invariato");
            }
            Ok(fa.ChaptersMs.SequenceEqual(fb.ChaptersMs) && fa.ChaptersMs.Count > 0, "capitoli identici");
            MkvTrackInfo x = fb.Tracks[fb.Tracks.Count - 1];
            Ok(x.CodecId == "A_AC3" && x.Lang == "ita" && !x.Default && x.Channels == 6 && x.Name.Contains("compressione con perdita"), "traccia aggiunta: A_AC3 ita, non predefinita, etichetta di compatibilita' con perdita");
            Ok(fb.Track(1).DoviRecord != null, "il Dolby Vision dell'archivio resta (video identico)");
            MkvFile fo; Dictionary<int, OutTrack> ot = OutRead.Read(rB.FinalPath, out fo);
            int dn = fo.Tracks.First(z => z.CodecId == "A_DTS").Number;
            Ok(ot[dn].Raw.ToArray().SequenceEqual(ex.Raw["dts"].ToArray()), "DTS originale copiato byte per byte anche con l'opzione");
        }

        // Guasto durante la conversione: nessun file pubblicato, nessun temporaneo, motivo esplicito.
        static void T_Ac3Fail(string name)
        {
            string d = Dir(name), root = Path.Combine(d, "disco"), dest = Path.Combine(d, "uscita");
            Directory.CreateDirectory(dest);
            Fx.Disc(root, Ac3Fx(), false);
            Settings s = NewSettings(d);
            Title t = FindTitle(Analyzer.Analyze(s, root, new CancelFlag(), new JobState()), "00001.mpls");
            Ac3Converter.TestFailAtFrame = 100;
            try
            {
                JobRequest req = Jobs.NewRequest(t, dest, "", true, true); req.AddAc3Ita = true;
                JobResult r = Jobs.Run(s, req, new CancelFlag(), new JobState(), 1L << 40);
                Eq("Errore", r.Status, "conversione fallita");
                Ok(r.Reasons.Any(x => x.Contains("Traccia AC-3 italiana di compatibilita'") && x.Contains("simulato")) && r.Reasons.Any(x => x.Contains("nessun file pubblicato")), "motivo riportato: " + Reasons(r));
                Ok(!r.Published && r.UnverifiedPath.Length == 0, "nessun risultato parziale");
                NoOutput(dest);
            }
            finally { Ac3Converter.TestFailAtFrame = -1; }
        }

        // Dalla finestra (punto d'ingresso dell'utente): opzione disattivata di default, attivata a mano, job verificato.
        static void T_Ac3Ui(string name)
        {
            string d = Dir(name), root = Path.Combine(d, "disco"), dest = Path.Combine(d, "uscita");
            Directory.CreateDirectory(dest);
            Fx.Disc(root, Ac3Fx(), false);
            Settings s = NewSettings(d);
            string fail = null; JobResult result = null; bool defaultOff = false, enabled = false; string lbl = "";
            List<string> msgs = new List<string>();
            using (MainForm f = new MainForm(s, Path.Combine(d, "config", "settings.json")))
            {
                f.SilentMessages = msgs; f.SilentAnswer = q => true;
                f.WorkCompleted += kind =>
                {
                    try
                    {
                        if (kind == "analisi")
                        {
                            if (!f.SelectTitleByName("00001.mpls")) { fail = "titolo non selezionabile"; f.Close(); return; }
                            f.UpdateAc3();
                            defaultOff = !f.ChkAc3Ita.Checked; enabled = f.ChkAc3Ita.Enabled; lbl = f.LblAc3.Text;
                            f.ChkAc3Ita.Checked = true;
                            f.TxtDest.Text = dest;
                            f.StartJob();
                            if (!f.IsBusy) { fail = "job non avviato: " + string.Join(" | ", msgs.ToArray()); f.Close(); }
                        }
                        else { result = f.LastResult; f.Close(); }
                    }
                    catch (Exception ex) { fail = ex.ToString(); f.Close(); }
                };
                System.Windows.Forms.Timer guard = new System.Windows.Forms.Timer { Interval = 180000 };
                guard.Tick += delegate { fail = "timeout UI"; f.Close(); };
                f.Shown += delegate { guard.Start(); f.TxtSource.Text = root; f.BtnAnalyze.PerformClick(); };
                Application.Run(f);
                guard.Stop();
            }
            Ok(fail == null, fail ?? "");
            Ok(defaultOff, "opzione disattivata di default");
            Ok(enabled && lbl.Contains("PID 0x1101"), "opzione selezionabile per la sorgente italiana 5.1: " + lbl);
            Ok(msgs.Any(m => m.StartsWith("DOMANDA") && m.Contains("AGGIUNTA") && m.Contains("con perdita")), "conferma che dichiara la conversione con perdita");
            Ok(result != null && result.Status == "Verificato" && result.Published, "job dalla UI con opzione: " + (result == null ? "nessun esito" : Reasons(result)));
            MkvFile f2; TrackSeq(result.FinalPath, out f2);
            Ok(f2.Tracks.Any(x => x.CodecId == "A_AC3" && x.Lang == "ita" && !x.Default), "traccia AC-3 italiana presente nel file pubblicato");
        }

        // confronto di due MKV: tutte le tracce di A identiche in B (blocchi, tempi, flag, TrackEntry senza TrackUID), capitoli uguali, B ha 1 traccia in piu'
        static void SameExceptAc3(string a, string b)
        {
            MkvFile fa, fb;
            Dictionary<int, string> ha = TrackSeq(a, out fa), hb = TrackSeq(b, out fb);
            Eq(fa.Tracks.Count + 1, fb.Tracks.Count, "una sola traccia in piu'");
            for (int i = 0; i < fa.Tracks.Count; i++)
            {
                int n = fa.Tracks[i].Number;
                Ok(ha[n] == hb[n], "traccia " + n + " (" + fa.Tracks[i].CodecId + "): blocchi identici con e senza opzione");
                Ok(NoUid(fa.RawTrackEntries[i]).SequenceEqual(NoUid(fb.RawTrackEntries[i])), "traccia " + n + ": intestazione identica (escluso TrackUID)");
            }
            Ok(fa.ChaptersMs.SequenceEqual(fb.ChaptersMs), "capitoli identici");
            MkvTrackInfo x = fb.Tracks[fb.Tracks.Count - 1];
            Ok(x.CodecId == "A_AC3" && x.Lang == "ita" && !x.Default && x.Channels == 6, "ultima traccia: AC-3 ita non predefinita");
        }

        static void Ac3ChecksOk(JobResult r)
        {
            List<Check> a3 = r.Checks.Where(k => k.Area.Contains("AC-3 italiana di compatibilita'")).ToList();
            Ok(a3.Count >= 14 && a3.All(k => k.Status == CheckStatus.OK), "controlli AC-3 tutti OK: " + string.Join(" | ", a3.Where(k => k.Status != CheckStatus.OK).Select(k => k.Item + ": " + k.Actual).ToArray()));
        }

        // Modalita' Jellyfin (punto d'ingresso Jobs.Run): con e senza opzione.
        static void T_Ac3Jellyfin(string name)
        {
            string d = Dir(name), root = Path.Combine(d, "disco"), dA = Path.Combine(d, "senza"), dB = Path.Combine(d, "con");
            Directory.CreateDirectory(dA); Directory.CreateDirectory(dB);
            FxOptions o = Ac3Fx(); o.NoDovi = true;
            Fx.Disc(root, o, false);
            Settings s = NewSettings(d);
            Title t = FindTitle(Analyzer.Analyze(s, root, new CancelFlag(), new JobState()), "00001.mpls");
            string def; List<string> keys = Compat.DefaultSelection(t, out def);
            List<string> cb = new List<string>(); Title c = Compat.Build(t, keys, def, cb);
            string why; Ok(Ac3Option.Available(c, out why) != null, "opzione disponibile in Jellyfin: " + why);
            JobResult[] rr = new JobResult[2];
            for (int i = 0; i < 2; i++)
            {
                JobRequest req = Jobs.NewRequest(t, i == 0 ? dA : dB, "", true, true);
                req.Mode = "jellyfin"; req.CompatKeys = keys; req.CompatDefaultAudio = def; req.AddAc3Ita = i == 1;
                rr[i] = Jobs.Run(s, req, new CancelFlag(), new JobState(), 1L << 40);
                Eq("Verificato", rr[i].Status, (i == 0 ? "senza" : "con") + " opzione: " + Reasons(rr[i]) + " " + string.Join(" | ", rr[i].Checks.Where(k => k.Status != CheckStatus.OK).Select(k => k.Area + " " + k.Item + ": " + k.Actual).ToArray()));
                Ok(rr[i].Published && rr[i].FinalPath.EndsWith(" - Jellyfin.mkv"), "copia Jellyfin pubblicata");
            }
            Ok(rr[1].PlanText.Contains("AGGIUNTO (opzione esplicita)") && rr[1].PlanText.Contains("CON PERDITA"), "piano: traccia aggiunta dichiarata con perdita");
            Ok(rr[0].PlanText.Contains("AGGIUNTO: nulla") && rr[0].PlanText.Contains("opzione esplicita"), "piano senza opzione: indica l'opzione disponibile");
            Ac3ChecksOk(rr[1]);
            SameExceptAc3(rr[0].FinalPath, rr[1].FinalPath);
        }

        // Archivio con DV ricavato + copia NON VERIFICATA esplicita (caso Spider-Man in Archivio): unico motivo il DV.
        static void T_Ac3DerivedDv(string name)
        {
            string d = Dir(name), root = Path.Combine(d, "disco"), dA = Path.Combine(d, "senza"), dB = Path.Combine(d, "con");
            Directory.CreateDirectory(dA); Directory.CreateDirectory(dB);
            FxOptions o = Ac3Fx(); o.NoDovi = true;
            Fx.Disc(root, o, false);
            Settings s = NewSettings(d);
            Title t = FindTitle(Analyzer.Analyze(s, root, new CancelFlag(), new JobState()), "00001.mpls");
            JobRequest b = Jobs.NewRequest(t, dB, "", true, true); b.AddAc3Ita = true;
            JobResult rb0 = Jobs.Run(s, b, new CancelFlag(), new JobState(), 1L << 40);
            Eq("Bloccato", rb0.Status, "DV ricavato senza copia non verificata: bloccato anche con l'opzione AC-3");
            NoOutput(dB);
            JobResult[] rr = new JobResult[2];
            for (int i = 0; i < 2; i++)
            {
                JobRequest req = Jobs.NewRequest(t, i == 0 ? dA : dB, "", true, true);
                req.AllowUnverifiedCopy = true; req.AddAc3Ita = i == 1;
                rr[i] = Jobs.Run(s, req, new CancelFlag(), new JobState(), 1L << 40);
                Eq("Non verificabile", rr[i].Status, "esito con DV ricavato");
                Ok(!rr[i].Published && rr[i].UnverifiedPath.Length > 0 && rr[i].UnverifiedPath.Contains("[NON VERIFICATO]"), "solo copia NON VERIFICATA");
                Check dv = rr[i].Checks.FirstOrDefault(k => k.Item.StartsWith("Configurazione Dolby Vision"));
                Ok(dv != null && rr[i].Checks.Where(k => k != dv).All(k => k.Status == CheckStatus.OK), "unico controllo non OK: la configurazione DV ricavata: " + string.Join(" | ", rr[i].Checks.Where(k => k != dv && k.Status != CheckStatus.OK).Select(k => k.Item).ToArray()));
            }
            Ac3ChecksOk(rr[1]);
            SameExceptAc3(rr[0].UnverifiedPath, rr[1].UnverifiedPath);
        }

        // DTS non decodificabile (frame casuali con intestazione valida): il decodificatore reale fallisce -> nessun risultato pubblicato.
        static void T_Ac3BadDts(string name)
        {
            string d = Dir(name), root = Path.Combine(d, "disco"), dest = Path.Combine(d, "uscita");
            Directory.CreateDirectory(dest);
            Fx.Disc(root, new FxOptions { Kind = "p7", TwoClips = false, Frames = 168, ItaDts = true }, false);
            Settings s = NewSettings(d);
            Title t = FindTitle(Analyzer.Analyze(s, root, new CancelFlag(), new JobState()), "00001.mpls");
            string why; TrackPlan a3 = Ac3Option.Available(t, out why);
            if (a3 == null) { Ok(why.Length > 0, "non disponibile con motivo"); Console.WriteLine("     (DTS di prova non proponibile: " + why + ")"); return; }
            JobRequest req = Jobs.NewRequest(t, dest, "", true, true); req.AddAc3Ita = true;
            JobResult r = Jobs.Run(s, req, new CancelFlag(), new JobState(), 1L << 40);
            Ok(r.Status != "Verificato" && !r.Published && r.UnverifiedPath.Length == 0, "nessun risultato verificato o parziale: " + Reasons(r));
            Ok(r.Reasons.Any(x => x.Contains("AC-3")) || r.Checks.Any(k => k.Area.Contains("AC-3") && k.Status != CheckStatus.OK), "motivo AC-3 riportato: " + Reasons(r));
            Console.WriteLine("     esito con DTS non decodificabile: " + Reasons(r));
            NoOutput(dest);
        }

        static string RunChild(string exe, string[] args, int timeoutMs)
        {
            // argv costruito elemento per elemento (nessuna shell): ogni argomento tra virgolette, virgolette interne raddoppiate da \"
            string cmd = string.Join(" ", args.Select(a => "\"" + a.Replace("\"", "\\\"") + "\"").ToArray());
            ProcessStartInfo psi = new ProcessStartInfo(exe, cmd) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
            psi.EnvironmentVariables["PATH"] = "";   // nessuna DLL raggiungibile dal PATH
            using (Process p = Process.Start(psi))
            {
                System.Threading.Tasks.Task<string> err = p.StandardError.ReadToEndAsync();
                string o = p.StandardOutput.ReadToEnd();
                Ok(p.WaitForExit(timeoutMs), "processo figlio entro il tempo: " + exe);
                return o + err.Result + "\nexit=" + p.ExitCode;
            }
        }

        static string Smoke(string d, string tag, string userDir)
        {
            string outf = Path.Combine(d, "smoke-" + tag + ".txt");
            RunChild(Path.Combine(BuildDir, "BluRayRemuxStudio.exe"), new[] { "--settings", Path.Combine(d, "s-" + tag + ".json"), "--smoke-test", outf, "--ffmpeg-utente", userDir }, 60000);
            return File.Exists(outf) ? File.ReadAllText(outf) : "(nessun esito)";
        }

        // Sostituzione delle DLL da parte dell'utente (LGPL): percorso esplicito, nessuna impronta imposta, ABI/codec/filtri
        // controllati, avviso nei report; DLL incompatibili o percorso non valido -> opzione non disponibile, nessun PATH.
        static void T_Ac3UserDlls(string name)
        {
            string d = Dir(name);
            string alt = Path.GetFullPath(Path.Combine(SrcDir, "..", "terze-parti", "ffmpeg-n9.1-53-gc00b149001-lgpl", "zip", "ffmpeg-n9.1-53-gc00b149001-win64-lgpl-shared-9.1", "bin"));
            if (!Directory.Exists(alt)) { Console.WriteLine("     (DLL alternative non presenti in questo ambiente: prova di sostituzione SALTATA)"); return; }
            // 1) DLL alternative con la stessa ABI (build FFmpeg completa, impronte diverse): accettate con avviso dall'exe reale
            string s1 = Smoke(d, "alternative", alt);
            Ok(s1.Contains("librerie_ac3=OK " + alt) && s1.Contains("sostituite=True") && s1.Contains("versione=n9.1-53-gc00b149001-20261216"), "exe con DLL sostituite: " + s1);
            // 2) job completo con le DLL sostituite (processo separato della suite): verificato, con avviso nel report
            string c = RunChild(Path.Combine(BuildDir, "tests", "BrsAutoTests.exe"), new[] { "--ffmpeg-utente", alt, "--only", "ac3-con-e-senza-opzione" }, 300000);
            Ok(c.Contains("Totale 1: 1 PASS"), "job con DLL sostituite: " + c);
            // 3) DLL non compatibili: una avfilter che richiede librerie assenti dalla cartella (che pure esistono altrove sul disco)
            string bad = Path.Combine(d, "incompatibili"); Directory.CreateDirectory(bad);
            string off = Path.Combine(BuildDir, "ffmpeg");
            foreach (string n in new[] { "avutil-61.dll", "swresample-7.dll", "avcodec-63.dll" }) File.Copy(Path.Combine(off, n), Path.Combine(bad, n));
            File.Copy(Path.Combine(alt, "avfilter-12.dll"), Path.Combine(bad, "avfilter-12.dll"));
            string s3 = Smoke(d, "incompatibili", bad);
            Ok(s3.Contains("librerie_ac3=NO (Caricamento non riuscito: " + Path.Combine(bad, "avfilter-12.dll")) && s3.Contains("ac3_default_spenta=True"), "dipendenze cercate solo nella cartella indicata e in System32: " + s3);
            // 4) cartella mancante e percorso relativo
            Ok(Smoke(d, "mancante", Path.Combine(d, "non-esiste")).Contains("librerie_ac3=NO (DLL FFmpeg sostituite dall'utente non presenti"), "cartella inesistente: opzione non disponibile");
            Ok(Smoke(d, "relativo", "ffmpeg").Contains("librerie_ac3=NO (Percorso delle DLL FFmpeg sostituite non assoluto"), "percorso relativo rifiutato (nessuna ricerca)");
            // 5) l'impostazione salvata dalla finestra viene riletta all'avvio
            string cfg = Path.Combine(d, "s-finestra.json");
            using (MainForm f = new MainForm(NewSettings(d), cfg)) { f.SilentMessages = new List<string>(); f.SilentAnswer = q => true; f.ChooseUserDlls(alt); }
            Ok(Settings.Load(cfg).FfmpegUserDir == alt, "cartella delle DLL sostituite salvata nelle impostazioni");
            string outf = Path.Combine(d, "smoke-da-impostazioni.txt");
            RunChild(Path.Combine(BuildDir, "BluRayRemuxStudio.exe"), new[] { "--settings", cfg, "--smoke-test", outf }, 60000);
            Ok(File.ReadAllText(outf).Contains("sostituite=True"), "all'avvio successivo l'exe usa le DLL indicate nelle impostazioni");
        }
    }
}

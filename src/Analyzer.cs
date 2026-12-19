// Analisi di cartelle BDMV gia' leggibili: elenco delle playlist come titoli (mai scelta automatica),
// tracce dalla STN della playlist, PMT e parametri codec dalla prima clip (lettura parziale, sola lettura).
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Brs
{
    public class FoundSource { public string Kind = "Disc", Path = ""; }

    public static class Analyzer
    {
        static readonly int[] SupportedAudio = { 0x80, 0x81, 0x82, 0x83, 0x84, 0x85, 0x86, 0xA1 };

        public static string Lang(string l) { return string.IsNullOrEmpty(l) || l.Trim().Length == 0 ? "und" : l.Trim().ToLowerInvariant(); }

        // Radici di dischi: cartelle che contengono BDMV\PLAYLIST. Non segue reparse point.
        public static List<FoundSource> FindSources(string path, List<string> warnings, int maxDepth = 4)
        {
            List<FoundSource> r = new List<FoundSource>();
            string full = PathUtil.Full(path).TrimEnd('\\');
            if (File.Exists(full)) { warnings.Add("Seleziona una cartella BDMV (o la cartella che la contiene), non un file: " + full); return r; }
            if (!Directory.Exists(full)) { warnings.Add("Percorso inesistente: " + full); return r; }
            if (string.Equals(Path.GetFileName(full), "BDMV", StringComparison.OrdinalIgnoreCase) && Directory.Exists(Path.Combine(full, "PLAYLIST")))
                full = Path.GetDirectoryName(full);
            Walk(full, 0, maxDepth, r, warnings);
            if (r.Count == 0) warnings.Add("Nessuna struttura BDMV (BDMV\\PLAYLIST) trovata in " + full);
            return r;
        }

        static void Walk(string dir, int depth, int max, List<FoundSource> r, List<string> warnings)
        {
            if (PathUtil.IsReparse(dir) && depth > 0) { warnings.Add("Reparse point non seguito: " + dir); return; }
            if (Directory.Exists(Path.Combine(dir, "BDMV", "PLAYLIST"))) { r.Add(new FoundSource { Path = dir }); return; }
            if (depth >= max) return;
            PathUtil.Children ch;
            try { ch = PathUtil.SafeChildren(dir); } catch (Exception ex) { warnings.Add("Cartella non leggibile: " + dir + " (" + ex.Message + ")"); return; }
            foreach (string s in ch.Skipped) warnings.Add("Reparse point non seguito: " + s);
            foreach (DirectoryInfo d in ch.Dirs) Walk(d.FullName, depth + 1, max, r, warnings);
        }

        static string Sig(Stn s)
        {
            Func<IEnumerable<MplsStream>, string> f = l => string.Join(",", l.Select(x => x.Pid + "/" + x.Coding + "/" + x.Lang).ToArray());
            return f(s.Video) + "|" + f(s.Audio) + "|" + f(s.PG) + "|" + f(s.DV) + "|" + f(s.SecondaryAudio) + "|" + f(s.SecondaryVideo);
        }

        public static List<TrackPlan> PlanTracks(Stn stn, Title t)
        {
            List<TrackPlan> r = new List<TrackPlan>();
            if (stn.Video.Count == 0) { t.Blockers.Add("La playlist non dichiara un video principale."); return r; }
            if (stn.Video.Count > 1) t.Blockers.Add("La playlist dichiara " + stn.Video.Count + " video principali: non supportato.");
            MplsStream v = stn.Video[0];
            TrackPlan vt = new TrackPlan { Kind = "video", Pid = v.Pid, Coding = v.Coding, CodingName = v.CodingName, StnFormat = v.Format, StnRate = v.Rate, DynamicRange = v.DynamicRange, Default = true };
            if (v.Coding != 0x24 && v.Coding != 0x1B) { vt.Supported = false; vt.Reason = "codec video " + v.CodingName + " non supportato dal motore integrato (supportati: HEVC, AVC)"; }
            if (stn.DV.Count > 1) t.Blockers.Add("Piu' di un flusso Dolby Vision dichiarato: non supportato.");
            if (stn.DV.Count == 1) { vt.ElPid = stn.DV[0].Pid; vt.ElStnDynamicRange = stn.DV[0].DynamicRange; vt.ElStnFormat = stn.DV[0].Format; }
            foreach (MplsStream sv in stn.SecondaryVideo)
            {
                if (vt.ElPid < 0 && sv.Coding == 0x24 && v.Coding == 0x24) { vt.ElPid = sv.Pid; vt.Notes.Add("EL candidato dal video secondario: richiede il descrittore Dolby Vision nel PMT"); }
                else t.Blockers.Add("Video secondario (picture-in-picture) PID 0x" + sv.Pid.ToString("x4") + " " + sv.CodingName + ": non supportato.");
            }
            r.Add(vt);
            bool firstAudio = true;
            foreach (MplsStream a in stn.Audio.Concat(stn.SecondaryAudio))
            {
                TrackPlan at = new TrackPlan { Kind = "audio", Pid = a.Pid, Coding = a.Coding, CodingName = a.CodingName, Lang = Lang(a.Lang), StnFormat = a.Format, StnRate = a.Rate, Default = firstAudio };
                firstAudio = false;
                if (Array.IndexOf(SupportedAudio, a.Coding) < 0) { at.Supported = false; at.Reason = "codec audio " + a.CodingName + " non supportato dal motore integrato"; }
                r.Add(at);
                if (a.Coding == 0x83)
                    r.Add(new TrackPlan { Kind = "audio", Pid = a.Pid, Coding = 0x83, CodingName = "Dolby Digital (core di TrueHD)", Lang = Lang(a.Lang), Role = "core", Name = "Core AC-3 della traccia TrueHD" });
            }
            foreach (MplsStream p in stn.PG)
            {
                TrackPlan pt = new TrackPlan { Kind = "subtitle", Pid = p.Pid, Coding = p.Coding, CodingName = p.CodingName, Lang = Lang(p.Lang) };
                if (p.Coding != 0x90) { pt.Supported = false; pt.Reason = "sottotitoli " + p.CodingName + " non supportati (solo PGS)"; }
                r.Add(pt);
            }
            if (stn.IG.Count > 0) t.Notes.Add("Flussi IG (menu interattivi) presenti: non fanno parte del film e non vengono copiati.");
            foreach (TrackPlan x in r) if (!x.Supported) t.Blockers.Add(x.Describe() + ": " + x.Reason + ".");
            return r;
        }

        public static List<Title> DiscTitles(Settings s, string root, CancelFlag c, JobState st, SourceInfo src)
        {
            DiscStructure ds = Disc.ReadStructure(root);
            src.Notes.Add("Volume della sorgente: " + Disk.DriveKind(root) + " (lettura in sola lettura).");
            src.Notes.AddRange(ds.Notes); src.Problems.AddRange(ds.Problems);
            List<Title> titles = new List<Title>();
            string discName = Path.GetFileName(root.TrimEnd('\\'));
            if (string.IsNullOrEmpty(discName)) discName = "Disco";
            Dictionary<string, ProbeResult> cache = new Dictionary<string, ProbeResult>();
            foreach (DiscPlaylist pl in ds.Playlists)
            {
                if (c != null && c.IsCancelled) break;
                Title t = new Title();
                t.SourcePath = root; t.Name = pl.Name; t.DisplayName = discName + " - " + pl.Name; t.MplsPath = pl.Path;
                if (pl.Error.Length > 0) { t.Problems.Add(pl.Error); t.Blockers.Add(pl.Error); titles.Add(t); continue; }
                Mpls mp = pl.Mpls;
                t.Duration = mp.Duration; t.Chapters = new List<double>(mp.Chapters); t.Clips = pl.Clips;
                t.EstimatedBytes = pl.Clips.Sum(x => x.Size);
                foreach (ClipRef cr in pl.Clips)
                {
                    if (cr.Path == null) t.Flags.MissingClips = true;
                    else if (cr.TsStatus == "cifrato") t.Flags.Encrypted = true;
                    else if (cr.TsStatus != "chiaro") t.Flags.Unreadable = true;
                    if (!cr.FullCoverage) t.Flags.PartialClips = true;
                    if (cr.MultiAngle) t.Flags.MultiAngle = true;
                }
                if (t.Flags.MissingClips) t.Blockers.Add("Clip M2TS mancanti nella cartella STREAM.");
                if (t.Flags.Encrypted) t.Blockers.Add("Flussi cifrati (AACS/BD+) o non leggibili in chiaro: l'app non decifra e non sblocca.");
                if (t.Flags.Unreadable) t.Blockers.Add("Flussi M2TS non riconosciuti o illeggibili.");
                if (t.Flags.MultiAngle) t.Blockers.Add("Playlist multi-angolo: non supportata dal motore integrato.");
                if (t.Flags.PartialClips)
                {
                    List<string> parts = pl.Clips.Where(x => !x.FullCoverage).Select(x => x.Name + (x.ClpiError.Length > 0 ? " (CLPI: " + x.ClpiError + ")" : " (IN " + x.In + " / OUT " + x.Out + ")")).Distinct().ToList();
                    t.Blockers.Add("Playlist con clip usate solo in parte o con piu' sequenze STC: " + string.Join(", ", parts.ToArray()) + ". Il taglio esatto delle clip non e' implementato.");
                }
                if (mp.PlayItems.Select(x => Sig(x.Stn)).Distinct().Count() > 1) t.Blockers.Add("Le clip della playlist dichiarano tracce diverse (STN non uniforme): non supportato.");
                Stn stn = mp.PlayItems[0].Stn;
                t.Tracks = PlanTracks(stn, t);
                string[] dr = { "SDR", "HDR10", "Dolby Vision" };
                t.StnSummary = "video: " + string.Join(", ", stn.Video.Select(x => x.CodingName + (x.DynamicRange >= 0 && x.DynamicRange < 3 ? " (" + dr[x.DynamicRange] + ")" : "")).ToArray())
                    + "; audio: " + string.Join(", ", stn.Audio.Select(x => Lang(x.Lang) + " " + x.CodingName).ToArray())
                    + "; PG: " + string.Join(", ", stn.PG.Select(x => Lang(x.Lang)).ToArray());
                if (mp.PlayItems.Count > 1) t.Notes.Add("Playlist composta da " + mp.PlayItems.Count + " clip (concatenate nell'ordine della playlist).");
                titles.Add(t);
            }
            SetDiscFlags(s, titles);
            foreach (Title t in titles)
            {
                if (c != null && c.IsCancelled) break;
                if (t.Blockers.Count > 0 || t.Clips.Count == 0) continue;
                string key = t.Clips[0].Name + "|" + string.Join(",", t.Tracks.Select(x => x.Key + x.ElPid).ToArray());
                ProbeResult pr;
                if (!cache.TryGetValue(key, out pr))
                {
                    Tools.Log(st, "Lettura iniziale di " + t.Clips[0].Name + ".m2ts per " + t.Name);
                    pr = Remux.Probe(t, Remux.ProbeBytesAnalysis, c);
                    cache[key] = pr;
                }
                ApplyScan(t, pr);
            }
            return titles;
        }

        public static void ApplyScan(Title t, ProbeResult pr)
        {
            t.Scanned = true;
            if (pr.Pmt.Count > 0)
                t.Notes.Add("PMT della prima clip: " + string.Join("; ", pr.Pmt.Select(x => "0x" + x.Pid.ToString("x4") + " tipo 0x" + x.StreamType.ToString("x2")
                    + (x.DescriptorTags.Count > 0 ? " desc[" + string.Join(",", x.DescriptorTags.Select(d => "0x" + d.ToString("x2")).ToArray()) + "]" : "")
                    + (x.Dovi.Found ? " DOVI(" + x.Dovi.Describe() + ")" : "")).ToArray()));
            else t.Notes.Add("PMT della prima clip non letto.");
            foreach (string p in pr.Problems)
            {
                if (p.Contains("parametri del codec non trovati")) t.Notes.Add(p + " (verranno cercati piu' a fondo all'avvio del job)");
                else t.Blockers.Add(p);
            }
            Remux.ApplyProbe(t, pr);
            foreach (TrackPlan tp in t.Tracks.Where(x => x.Kind == "video"))
            {
                bool needDv = tp.ElPid >= 0 || tp.HasRpu;
                if (needDv && !tp.Dovi.Found)
                {
                    string why;
                    DoviConfig d = DoviDerivation.TryDerive(tp, pr, out why);
                    if (d != null)
                    {
                        tp.Dovi = d;
                        t.Notes.Add("Configurazione Dolby Vision RICAVATA (descrittore DOVI assente dal disco): " + d.Describe() + ". Ricavato, non verificabile: il file non potra' essere certificato come conforme.");
                    }
                    else t.Notes.Add("Configurazione Dolby Vision non ricavabile: " + why);
                }
                if (needDv && !tp.Dovi.Found)
                    t.Blockers.Add("Dolby Vision presente (" + (tp.ElPid >= 0 ? "EL PID 0x" + tp.ElPid.ToString("x4") : "RPU nel flusso") + ") ma descrittore DOVI assente dal PMT: configurazione DV non dimostrabile.");
                if (tp.ElPid >= 0 && !pr.Pmt.Any(x => x.Pid == tp.ElPid)) t.Blockers.Add("EL PID 0x" + tp.ElPid.ToString("x4") + " dichiarato ma assente dal PMT della prima clip.");
                if (tp.Dovi.Found && tp.Dovi.Profile == 7 && tp.ElPid < 0) t.Blockers.Add("Dolby Vision profilo 7 senza flusso EL dichiarato nella playlist.");
            }
            foreach (TrackPlan tp in t.Tracks)
                if (tp.Supported && tp.Role == "main" && !pr.Pmt.Any(x => x.Pid == tp.Pid))
                    t.Blockers.Add(tp.Describe() + ": PID dichiarato nella playlist ma assente dal PMT della prima clip.");
            // la scansione puo' essere ripetuta (analisi, poi job): niente motivi duplicati
            List<string> uniq = t.Blockers.Distinct().ToList();
            t.Blockers.Clear(); t.Blockers.AddRange(uniq);
        }

        public static string Features(TrackPlan v)
        {
            List<string> f = new List<string>();
            if (v.Width > 0) f.Add(v.Width + "x" + v.Height + (v.BitDepth > 0 ? " " + v.BitDepth + " bit" : ""));
            if (v.HasMastering || v.HasCll) f.Add("HDR10 (SEI mastering" + (v.HasCll ? " + CLL" : "") + ")");
            if (v.HasHdr10Plus) f.Add("HDR10+");
            if (v.Dovi.Found) f.Add("Dolby Vision " + v.Dovi.Describe() + (v.ElPid >= 0 ? ", EL su PID separato" : ""));
            return string.Join("; ", f.ToArray());
        }

        // Mai selezione automatica: solo segnalazioni di extra, duplicati e ambiguita'.
        public static void SetDiscFlags(Settings s, List<Title> titles)
        {
            double extraSec = s.ExtraMaxMinutes * 60;
            Dictionary<string, string> sig = new Dictionary<string, string>();
            foreach (Title t in titles)
            {
                if (t.Duration < 0) continue;
                if (t.Duration < extraSec) { t.Flags.ProbableExtra = true; t.Notes.Add("Durata breve: probabile extra/menu, non il film principale."); }
                string key = string.Join("|", t.Clips.Select(x => x.Name + ":" + x.In + "-" + x.Out).ToArray());
                string other;
                if (sig.TryGetValue(key, out other)) { t.Flags.Duplicate = true; t.Flags.DuplicateOf = other; t.Notes.Add("Stessi segmenti di " + other + "."); }
                else sig[key] = t.Name;
            }
            List<Title> lng = titles.Where(x => x.Duration >= extraSec).ToList();
            foreach (Title a in lng)
                foreach (Title b in lng)
                {
                    if (a.Id == b.Id) continue;
                    double tol = Math.Max(a.Duration, b.Duration) * s.AmbiguityPercent / 100.0;
                    if (Math.Abs(a.Duration - b.Duration) <= tol) { a.Flags.Ambiguous = true; if (!a.Flags.AmbiguousWith.Contains(b.Name)) a.Flags.AmbiguousWith.Add(b.Name); }
                }
            foreach (Title a in lng)
                if (a.Flags.Ambiguous)
                    a.Notes.Add("Ambigua: durata simile a " + string.Join(", ", a.Flags.AmbiguousWith.ToArray()) + ". Confronta clip, capitoli e lingue prima di scegliere (versioni diverse o playlist di offuscamento).");
        }

        public static AnalysisResult Analyze(Settings s, string path, CancelFlag c, JobState st)
        {
            Tools.Phase(st, "Analisi: " + path);
            AnalysisResult res = new AnalysisResult();
            res.Path = path;
            List<FoundSource> found = FindSources(path, res.Warnings);
            foreach (string w in res.Warnings) Tools.Log(st, "AVVISO: " + w);
            foreach (FoundSource f in found)
            {
                if (c != null && c.IsCancelled) break;
                SourceInfo src = new SourceInfo(); src.Path = f.Path;
                try { src.Titles.AddRange(DiscTitles(s, f.Path, c, st, src)); }
                catch (OperationCancelled) { throw; }
                catch (Exception ex) { src.Problems.Add("Errore di analisi: " + ex.Message); Tools.Log(st, "ERRORE analisi " + f.Path + ": " + ex.Message); }
                res.Sources.Add(src);
            }
            return res;
        }
    }
}

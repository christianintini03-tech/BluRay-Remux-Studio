// Coda: ricerca ricorsiva delle sorgenti (cartelle BDMV, file video, immagini ISO) e scelta DIMOSTRATA del film principale.
// Solo lettura; junction e collegamenti non vengono seguiti; i flussi interni di un disco non diventano file separati.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Brs
{
    public class QueueFound { public string Kind = "", Path = ""; }

    public static class QueueScan
    {
        public static readonly string[] VideoExtensions = { ".mkv", ".mp4", ".m4v", ".mov", ".ts", ".m2ts", ".mts", ".webm", ".avi" };
        const int MaxDepth = 32;

        public static List<QueueFound> Find(IEnumerable<string> paths, bool recursive, List<string> warnings, CancelFlag c)
        {
            List<QueueFound> r = new List<QueueFound>();
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string raw in paths)
            {
                string why, p = QueuePaths.Normalize(raw, out why);
                if (p == null) { warnings.Add(why); continue; }
                try
                {
                    if (File.Exists(p))
                    {
                        string ext = Path.GetExtension(p).ToLowerInvariant();
                        // file indicato esplicitamente: il formato lo decide il contenuto, durante l'analisi
                        Put(r, seen, ext == ".iso" ? QueueJob.Iso : QueueJob.File, p);
                    }
                    else if (Directory.Exists(p)) Walk(QueuePaths.DiscRoot(p), 0, recursive, r, seen, warnings, c);
                    else warnings.Add("Percorso inesistente o non raggiungibile: " + p);
                }
                catch (OperationCancelled) { throw; }
                catch (Exception ex) { if (!(ex is IOException || ex is UnauthorizedAccessException)) throw; warnings.Add("Non leggibile: " + p + " (" + ex.Message + ")"); }
            }
            return r;
        }

        static void Put(List<QueueFound> r, HashSet<string> seen, string kind, string path)
        {
            if (!seen.Add(path)) return;
            if (r.Count >= QueueFormat.MaxJobs) throw new QueueException("Trovate oltre " + QueueFormat.MaxJobs + " sorgenti: scegliere una cartella più specifica.");
            r.Add(new QueueFound { Kind = kind, Path = path });
        }

        static void Walk(string dir, int depth, bool recursive, List<QueueFound> r, HashSet<string> seen, List<string> warnings, CancelFlag c)
        {
            if (c != null && c.IsCancelled) throw new OperationCancelled();
            if (Directory.Exists(Path.Combine(dir, "BDMV", "PLAYLIST"))) { Put(r, seen, QueueJob.Disc, dir); return; }
            PathUtil.Children ch;
            try { ch = PathUtil.SafeChildren(dir); }
            catch (Exception ex) { if (!(ex is IOException || ex is UnauthorizedAccessException)) throw; warnings.Add("Cartella non leggibile: " + dir + " (" + ex.Message + ")"); return; }
            foreach (string s in ch.Skipped) warnings.Add("Collegamento non seguito: " + s);
            foreach (FileInfo f in ch.Files)
            {
                string e = f.Extension.ToLowerInvariant();
                if (e == ".iso") Put(r, seen, QueueJob.Iso, f.FullName);
                else if (VideoExtensions.Contains(e)) Put(r, seen, QueueJob.File, f.FullName);
            }
            foreach (DirectoryInfo d in ch.Dirs)
            {
                if (d.Name.StartsWith(".brs-tmp-", StringComparison.OrdinalIgnoreCase) || d.Name.Equals(Jobs.UnverifiedFolder, StringComparison.OrdinalIgnoreCase)) continue;   // uscite del programma
                if (d.Name.Equals("BDMV", StringComparison.OrdinalIgnoreCase)) { warnings.Add("Struttura BDMV incompleta (manca PLAYLIST), ignorata: " + d.FullName); continue; }
                if (d.Name.Equals("VIDEO_TS", StringComparison.OrdinalIgnoreCase)) { warnings.Add("DVD-Video non supportato, ignorato: " + d.FullName); continue; }
                if (!recursive && !Directory.Exists(Path.Combine(d.FullName, "BDMV", "PLAYLIST"))) continue;
                if (depth >= MaxDepth) { warnings.Add("Cartella troppo annidata, ignorata: " + d.FullName); continue; }
                Walk(d.FullName, depth + 1, recursive, r, seen, warnings, c);
            }
        }
    }

    // Film principale: proposto solo se e' l'unico titolo lungo, o se tutti i titoli lunghi sono dimostrati identici.
    // Durata massima, dimensione o numero di capitoli NON bastano: in quei casi decide l'utente.
    public static class QueueMain
    {
        // Contenuto della playlist: clip con IN/OUT e dimensione, durata, capitoli, tracce dichiarate.
        // Non include messaggi del motore, cosi' un aggiornamento del motore non cambia l'impronta.
        public static string Signature(Title t)
        {
            StringBuilder sb = new StringBuilder();
            foreach (ClipRef c in t.Clips) sb.Append(c.Name).Append(':').Append(c.In).Append('-').Append(c.Out).Append(':').Append(c.Size).Append(c.MultiAngle ? "A" : "").Append('|');
            sb.Append("#D").Append(PathUtil.Inv(t.Duration)).Append("#C");
            foreach (double x in t.Chapters) sb.Append(PathUtil.Inv(x)).Append(',');
            sb.Append("#T");
            foreach (TrackPlan p in t.Tracks) sb.Append(p.Key).Append('/').Append(p.Coding).Append('/').Append(p.Lang).Append('/').Append(p.StnFormat).Append('/').Append(p.StnRate).Append('/').Append(p.DynamicRange).Append('/').Append(p.ElPid).Append(',');
            using (SHA256 s = SHA256.Create()) return Hex.Of(s.ComputeHash(Encoding.UTF8.GetBytes(sb.ToString())));
        }

        static string Blocks(Title t) { return string.Join("|", t.Blockers.Distinct().OrderBy(x => x, StringComparer.Ordinal).ToArray()); }

        public static Title Choose(Settings s, List<Title> titles, out string origin, out string why)
        {
            origin = ""; why = "";
            List<Title> bad = titles.Where(x => x.Duration < 0 || x.Problems.Count > 0).ToList();
            if (bad.Count > 0) { why = "Playlist non leggibili (" + Names(bad) + "): non si può escludere che il film sia una di queste. Scegliere la playlist."; return null; }
            List<Title> lng = titles.Where(x => x.Duration >= s.ExtraMaxMinutes * 60).ToList();
            if (lng.Count == 0) { why = "Nessuna playlist supera " + PathUtil.Inv(s.ExtraMaxMinutes) + " minuti: potrebbero essere solo extra. Scegliere la playlist."; return null; }
            if (lng.Count == 1) { origin = "unico"; why = "unico titolo lungo del disco"; return lng[0]; }
            List<IGrouping<string, Title>> g = lng.GroupBy(x => Signature(x) + "#" + Blocks(x)).ToList();
            if (g.Count == 1) { origin = "duplicati"; why = lng.Count + " playlist identiche per clip, durata, capitoli e tracce (" + Names(lng) + ")"; return lng.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase).First(); }
            why = "Playlist ambigue: " + lng.Count + " titoli lunghi in " + g.Count + " versioni diverse (" + Names(lng) + "). Scegliere quella giusta: il programma non indovina.";
            return null;
        }

        static string Names(List<Title> l) { return string.Join(", ", l.Take(8).Select(x => x.Name).ToArray()) + (l.Count > 8 ? " e altre " + (l.Count - 8) : ""); }

        public static QueueCandidate Candidate(Title t)
        {
            QueueCandidate c = new QueueCandidate { Name = t.Name, Duration = t.Duration, Clips = t.Clips.Count, Chapters = t.Chapters.Count, Impronta = Signature(t), Blocked = string.Join("; ", t.Blockers.Distinct().ToArray()) };
            List<string> n = new List<string>();
            if (t.Flags.ProbableExtra) n.Add("breve/extra");
            if (t.Flags.Ambiguous) n.Add("durata simile a " + string.Join(", ", t.Flags.AmbiguousWith.Take(5).ToArray()));
            if (t.Flags.Duplicate) n.Add("stesse clip di " + t.Flags.DuplicateOf);
            if (Jobs.HasDerivedDovi(t)) n.Add("Dolby Vision ricavato");
            c.Note = string.Join("; ", n.ToArray());
            string def; List<string> keys = Compat.DefaultSelection(t, out def);
            foreach (TrackPlan p in t.Tracks)
                c.Tracks.Add(new QueueTrack { Key = p.Key, Kind = p.Kind, Jelly = p.Key == def ? "predefinito" : keys.Contains(p.Key) ? "si" : "", Text = p.Describe() + (p.Kind == "video" ? (Analyzer.Features(p).Length > 0 ? " - " + Analyzer.Features(p) : "") : p.Channels > 0 ? " - " + p.Channels + " canali" : "") + (p.Supported ? "" : " [NON SUPPORTATA]") });
            return c;
        }
    }
}

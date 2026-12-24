// Coda di conversione: modello, archivio persistente (scrittura atomica, blocco contro una seconda istanza),
// importazione ed esportazione JSON/TXT. Nessuna dipendenza dai dettagli del motore: qui si descrive solo COSA fare.
// La coda non cancella mai sorgenti ne' file pubblicati.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Brs
{
    public enum QState { InAttesa, Analisi, Conversione, Verifica, Completo, NonVerificato, Errore, DaDecidere, DaPreparare }

    public static class QStates
    {
        static readonly string[] Keys = { "in-attesa", "analisi", "conversione", "verifica", "completo", "non-verificato", "errore", "da-decidere", "da-preparare" };
        static readonly string[] Labels = { "In attesa", "Analisi", "Conversione", "Verifica", "Completo", "NON verificato", "Errore", "Da decidere", "Da preparare" };
        public static string Key(QState s) { return Keys[(int)s]; }
        public static string Label(QState s) { return Labels[(int)s]; }
        public static bool TryParse(string k, out QState s) { int i = Array.IndexOf(Keys, k); s = i < 0 ? QState.InAttesa : (QState)i; return i >= 0; }
        public static bool Active(QState s) { return s == QState.Analisi || s == QState.Conversione || s == QState.Verifica; }
        public static bool Finished(QState s) { return s == QState.Completo || s == QState.NonVerificato; }
    }

    // Profili gia' esistenti nel programma: la coda li richiama, non ne aggiunge.
    public static class QProfiles
    {
        public const string Archive = "archivio", Jellyfin = "jellyfin", CopyMkv = "copia-mkv", CopyMp4 = "copia-mp4", Mp4 = "mp4-compatibile";
        public static readonly string[] All = { Archive, Jellyfin, CopyMkv, CopyMp4, Mp4 };
        public static bool ForDisc(string p) { return p == Archive || p == Jellyfin; }
        public static bool ForFile(string p) { return p == CopyMkv || p == CopyMp4 || p == Mp4; }
        public static string Label(string p)
        {
            switch (p)
            {
                case Archive: return "Archivio (senza ricodifica)";
                case Jellyfin: return "Compatibilità Jellyfin (solo BDMV)";
                case CopyMkv: return "File: copia senza perdita → MKV";
                case CopyMp4: return "File: copia senza perdita → MP4";
                case Mp4: return "File: MP4 compatibile (ricodifica)";
            }
            return p;
        }
        // "Archivio" su un file video = copia senza perdita in MKV. null = profilo non adatto al tipo di sorgente.
        public static string Resolve(string kind, string p)
        {
            if (string.IsNullOrEmpty(p)) p = Archive;
            if (kind == QueueJob.File) return p == Archive ? CopyMkv : ForFile(p) ? p : null;
            return ForDisc(p) ? p : null;
        }
    }

    public class QueueTrack { public string Key = "", Kind = "", Text = "", Jelly = ""; }   // Jelly: "si" = proposta dal profilo Jellyfin, "predefinito" = anche audio predefinito

    // Playlist trovata dall'analisi, salvata per poter scegliere anche dopo un riavvio.
    public class QueueCandidate
    {
        public string Name = "", Impronta = "", Note = "", Blocked = "";
        public double Duration;
        public int Clips, Chapters;
        public List<QueueTrack> Tracks = new List<QueueTrack>();
    }

    public class QueueJob
    {
        public const string Disc = "bdmv", File = "file", Iso = "iso";
        // ---- richiesta (esportabile)
        public string Id = Guid.NewGuid().ToString("N");
        public string Kind = Disc, Source = "", Destination = "", OutputName = "", Profile = QProfiles.Archive;
        public bool NameAuto = true;
        public string Playlist = "", PlaylistOrigin = "";     // origine: "" (non scelta), unico, duplicati, utente
        public string Fingerprint = "";                       // impronta della playlist scelta: se la sorgente cambia ci si ferma
        public bool Ac3Ita, AllowUnverified = true;
        public List<string> TrackKeys;                        // solo Jellyfin; null = selezione proposta dal profilo
        public string DefaultAudio = "";
        public List<string> AcceptedExclusions = new List<string>();
        // ---- stato (solo coda locale)
        public QState State = QState.InAttesa;
        public string Message = "", Summary = "";
        public bool Analyzed, RecoverCheck;
        public string AttemptId = "", StartedAt = "", EndedAt = "", OutputPath = "", ReportTxt = "", ReportJson = "", LogPath = "", EngineStatus = "";
        public long OutputBytes;
        public int Interruptions;
        public List<string> TempBefore = new List<string>();  // .brs-tmp-* gia' presenti prima del tentativo: non sono di questo job
        public List<string> Leftovers = new List<string>();   // temporanei rimasti dopo un'interruzione (rimossi solo su richiesta)
        public List<string> Exclusions = new List<string>();  // dati che il profilo non trasferirebbe (da confermare)
        public List<QueueCandidate> Candidates = new List<QueueCandidate>();

        public QueueJob Clone()
        {
            QueueJob c = (QueueJob)MemberwiseClone();
            c.TrackKeys = TrackKeys == null ? null : new List<string>(TrackKeys);
            c.AcceptedExclusions = new List<string>(AcceptedExclusions); c.TempBefore = new List<string>(TempBefore);
            c.Leftovers = new List<string>(Leftovers); c.Exclusions = new List<string>(Exclusions);
            c.Candidates = new List<QueueCandidate>(Candidates);   // elementi mai modificati dopo la creazione
            return c;
        }

        public string DisplaySource
        {
            get { string n = Path.GetFileName(Source.TrimEnd('\\')); return string.IsNullOrEmpty(n) ? Source : n; }
        }
    }

    public class QueueEdit
    {
        public string Destination, OutputName, Profile, DefaultAudio;   // null = invariato
        public bool? Ac3Ita, AllowUnverified;
        public bool SetTracks; public List<string> TrackKeys;
        public List<string> AcceptExclusions;
    }

    public class QueueException : Exception { public QueueException(string m) : base(m) { } }

    public class QueueImport
    {
        public List<QueueJob> Jobs = new List<QueueJob>();
        public List<string> Errors = new List<string>(), Warnings = new List<string>();
    }

    // ------------------------------------------------------------------ percorsi e nomi
    public static class QueuePaths
    {
        // Solo percorsi assoluti (lettera di unita' o UNC). Ritorna null con il motivo se il testo non e' valido.
        public static string Normalize(string p, out string error)
        {
            error = "";
            p = (p ?? "").Trim().Trim('"').Trim();
            if (p.Length == 0) { error = "percorso vuoto"; return null; }
            if (!Regex.IsMatch(p, @"^([A-Za-z]:[\\/]|\\\\[^\\/?.][^\\/]*[\\/][^\\/]+)")) { error = "serve un percorso assoluto (es. D:\\Film oppure \\\\server\\cartella): " + p; return null; }
            if (p.IndexOfAny(Path.GetInvalidPathChars()) >= 0 || p.IndexOfAny(new[] { '*', '?', '|' }) >= 0) { error = "caratteri non validi nel percorso: " + p; return null; }
            try { p = Path.GetFullPath(p); }
            catch (Exception ex) { error = "percorso non valido (" + ex.Message + "): " + p; return null; }
            return TrimEnd(p);
        }

        public static string TrimEnd(string p)
        {
            string root = Path.GetPathRoot(p);
            return p.Length > root.Length ? p.TrimEnd('\\') : p;
        }

        // Cartella BDMV indicata direttamente: la sorgente e' la cartella del disco.
        public static string DiscRoot(string p)
        {
            if (string.Equals(Path.GetFileName(p), "BDMV", StringComparison.OrdinalIgnoreCase)) { string d = Path.GetDirectoryName(p); if (!string.IsNullOrEmpty(d)) return TrimEnd(d); }
            return p;
        }

        public static bool IsPlaylistName(string s) { return Regex.IsMatch(s ?? "", @"^[^\\/:*?""<>|]{1,60}\.mpls$", RegexOptions.IgnoreCase); }

        // Nome esatto che il motore userebbe per il primo file libero: serve a riconoscere un'uscita già presente.
        public static string ExpectedOutput(QueueJob j, bool derivedDovi)
        {
            string n = PathUtil.SafeFileName(j.OutputName);
            if (j.Kind == QueueJob.File) return Path.Combine(j.Destination, n + (j.Profile == QProfiles.CopyMkv ? ".mkv" : ".mp4"));
            if (j.Profile == QProfiles.Jellyfin) return Path.Combine(j.Destination, n + " - Jellyfin.mkv");
            if (derivedDovi) return Path.Combine(j.Destination, Jobs.UnverifiedFolder, n + " [NON VERIFICATO].mkv");
            return Path.Combine(j.Destination, n + ".mkv");
        }
    }

    // ------------------------------------------------------------------ serializzazione
    public static class QueueFormat
    {
        public const string Name = "brs-coda";
        public const int Version = 1, MaxJobs = 5000;
        const long MaxImport = 16L << 20;
        static readonly string[] RequestKeys = { "Tipo", "Sorgente", "Destinazione", "Nome", "Profilo", "Playlist", "Impronta", "Ac3Italiano", "ConsentiNonVerificato", "Tracce", "AudioPredefinito", "EsclusioniAccettate" };

        static Dictionary<string, object> Request(QueueJob j)
        {
            Dictionary<string, object> d = new Dictionary<string, object>();
            d["Tipo"] = j.Kind; d["Sorgente"] = j.Source; d["Destinazione"] = j.Destination; d["Nome"] = j.NameAuto ? "" : j.OutputName; d["Profilo"] = j.Profile;
            // si esporta solo una scelta esplicita: quelle automatiche vengono ridimostrate dall'analisi sull'altro PC
            bool user = j.PlaylistOrigin == "utente";
            d["Playlist"] = user ? j.Playlist : ""; d["Impronta"] = user ? j.Fingerprint : "";
            d["Ac3Italiano"] = j.Ac3Ita; d["ConsentiNonVerificato"] = j.AllowUnverified;
            if (j.TrackKeys != null) { d["Tracce"] = j.TrackKeys; d["AudioPredefinito"] = j.DefaultAudio; }
            if (j.AcceptedExclusions.Count > 0) d["EsclusioniAccettate"] = j.AcceptedExclusions;
            return d;
        }

        static Dictionary<string, object> Header(string kind)
        {
            Dictionary<string, object> d = new Dictionary<string, object>();
            d["Formato"] = Name; d["Versione"] = Version; d["Contenuto"] = kind; d["Salvato"] = DateTime.Now.ToString("s");
            return d;
        }

        public static string ExportJson(IEnumerable<QueueJob> jobs)
        {
            Dictionary<string, object> d = Header("esportazione");
            d["Job"] = jobs.Select(j => (object)Request(j)).ToList();
            return Json.Write(d);
        }

        public static string ExportTxt(IEnumerable<QueueJob> jobs)
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("# BluRay Remux Studio - coda (" + Name + " " + Version + ")");
            sb.AppendLine("# sorgente | destinazione | nome | profilo | playlist | opzioni");
            sb.AppendLine("# Solo la sorgente è obbligatoria. Profili: " + string.Join(", ", QProfiles.All) + ".");
            sb.AppendLine("# Opzioni separate da virgola: ac3, no-non-verificato, tracce=chiave+chiave, audio=chiave.");
            foreach (QueueJob j in jobs)
            {
                List<string> o = new List<string>();
                if (j.Ac3Ita) o.Add("ac3");
                if (!j.AllowUnverified) o.Add("no-non-verificato");
                if (j.TrackKeys != null) { o.Add("tracce=" + string.Join("+", j.TrackKeys.ToArray())); if (j.DefaultAudio.Length > 0) o.Add("audio=" + j.DefaultAudio); }
                string[] f = { j.Source, j.Destination, j.NameAuto ? "" : j.OutputName, j.Profile, j.PlaylistOrigin == "utente" ? j.Playlist : "", string.Join(",", o.ToArray()) };
                if (j.AcceptedExclusions.Count > 0) sb.AppendLine("# La riga seguente aveva esclusioni confermate: nel formato TXT vanno confermate di nuovo.");
                sb.AppendLine(string.Join(" | ", f).TrimEnd(' ', '|'));
            }
            return sb.ToString();
        }

        // Importazione validata: se una sola voce non e' valida non si importa nulla (Errors dice quale e perche').
        public static QueueImport ImportFile(string path, string defaultDestination)
        {
            QueueImport r = new QueueImport();
            try
            {
                FileInfo fi = new FileInfo(path);
                if (!fi.Exists) { r.Errors.Add("File non trovato: " + path); return r; }
                if (fi.Length > MaxImport) { r.Errors.Add("File troppo grande per essere una coda (" + PathUtil.Bytes(fi.Length) + ")."); return r; }
                string text = System.IO.File.ReadAllText(path, Encoding.UTF8);
                bool json = text.TrimStart().StartsWith("{") || string.Equals(fi.Extension, ".json", StringComparison.OrdinalIgnoreCase);
                return json ? ImportJson(text, defaultDestination) : ImportTxt(text, defaultDestination);
            }
            catch (Exception ex)
            {
                if (!(ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException || ex is NotSupportedException)) throw;
                r.Errors.Add("File non leggibile: " + ex.Message); return r;
            }
        }

        public static QueueImport ImportJson(string text, string defaultDestination)
        {
            QueueImport r = new QueueImport();
            object o;
            try { o = Json.Parse(text); }
            catch (Exception ex) { r.Errors.Add("JSON non valido: " + ex.Message); return r; }
            if (!(o is IDictionary<string, object>) || Json.Str(o, "Formato") != Name) { r.Errors.Add("Il file non è una coda di BluRay Remux Studio (manca \"Formato\": \"" + Name + "\")."); return r; }
            if (Json.Str(o, "Versione") != Version.ToString()) { r.Errors.Add("Versione della coda non supportata: " + Json.Str(o, "Versione") + " (attesa " + Version + ")."); return r; }
            object[] jobs = Json.Get(o, "Job") as object[];
            if (jobs == null) { r.Errors.Add("Elenco \"Job\" mancante."); return r; }
            if (jobs.Length > MaxJobs) { r.Errors.Add("Troppi job: " + jobs.Length + " (massimo " + MaxJobs + ")."); return r; }
            for (int i = 0; i < jobs.Length; i++)
            {
                string at = "Job " + (i + 1) + ": ";
                IDictionary<string, object> d = jobs[i] as IDictionary<string, object>;
                if (d == null) { r.Errors.Add(at + "voce non valida."); continue; }
                List<string> errs = new List<string>();
                Func<string, string> str = k => { object v; if (!d.TryGetValue(k, out v) || v == null) return ""; if (v is string) return ((string)v).Trim(); errs.Add("\"" + k + "\" deve essere un testo"); return ""; };
                Func<string, bool, bool> flag = (k, def) => { object v; if (!d.TryGetValue(k, out v) || v == null) return def; if (v is bool) return (bool)v; errs.Add("\"" + k + "\" deve essere true o false"); return def; };
                Func<string, List<string>> list = k =>
                {
                    object v; if (!d.TryGetValue(k, out v) || v == null) return null;
                    object[] a = v as object[];
                    if (a == null || a.Any(x => !(x is string))) { errs.Add("\"" + k + "\" deve essere un elenco di testi"); return null; }
                    return a.Select(x => (string)x).ToList();
                };
                string prof = str("Profilo");
                QueueJob j = Build(str("Tipo"), str("Sorgente"), str("Destinazione"), str("Nome"), prof, str("Playlist"), defaultDestination, errs);
                j.Ac3Ita = flag("Ac3Italiano", false); j.AllowUnverified = flag("ConsentiNonVerificato", true);
                SetTracks(j, list("Tracce"), str("AudioPredefinito"), errs);
                j.AcceptedExclusions = list("EsclusioniAccettate") ?? new List<string>();
                string fp = str("Impronta");
                if (fp.Length > 0 && !Regex.IsMatch(fp, "^[0-9a-f]{64}$")) errs.Add("\"Impronta\" non valida");
                if (j.Playlist.Length > 0) j.Fingerprint = fp;
                string[] unknown = d.Keys.Where(k => !RequestKeys.Contains(k)).ToArray();
                if (unknown.Length > 0) r.Warnings.Add(at + "campi sconosciuti ignorati: " + string.Join(", ", unknown));
                CheckOptions(j, errs);
                if (errs.Count > 0) r.Errors.Add(at + string.Join("; ", errs.Distinct().ToArray()) + "."); else r.Jobs.Add(j);
            }
            return r;
        }

        public static QueueImport ImportTxt(string text, string defaultDestination)
        {
            QueueImport r = new QueueImport();
            string[] lines = text.Replace("\r\n", "\n").Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                string l = lines[i].Trim();
                if (l.Length == 0 || l.StartsWith("#")) continue;
                string at = "Riga " + (i + 1) + ": ";
                string[] f = l.Split('|').Select(x => x.Trim()).ToArray();
                if (f.Length > 6) { r.Errors.Add(at + "troppi campi (massimo 6 separati da |)."); continue; }
                Func<int, string> at_ = n => n < f.Length ? f[n] : "";
                List<string> errs = new List<string>();
                QueueJob j = Build("", at_(0), at_(1), at_(2), at_(3), at_(4), defaultDestination, errs);
                List<string> keys = null; string audio = "";
                foreach (string raw in at_(5).Split(','))
                {
                    string o = raw.Trim();
                    if (o.Length == 0) continue;
                    if (o == "ac3") j.Ac3Ita = true;
                    else if (o == "no-non-verificato") j.AllowUnverified = false;
                    else if (o.StartsWith("tracce=")) keys = o.Substring(7).Split('+').Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
                    else if (o.StartsWith("audio=")) audio = o.Substring(6).Trim();
                    else errs.Add("opzione sconosciuta \"" + o + "\"");
                }
                SetTracks(j, keys, audio, errs);
                CheckOptions(j, errs);
                if (errs.Count > 0) r.Errors.Add(at + string.Join("; ", errs.Distinct().ToArray()) + "."); else r.Jobs.Add(j);
                if (r.Jobs.Count > MaxJobs) { r.Errors.Add("Troppi job (massimo " + MaxJobs + ")."); break; }
            }
            if (r.Jobs.Count == 0 && r.Errors.Count == 0) r.Errors.Add("Nessuna sorgente nel file.");
            return r;
        }

        static void SetTracks(QueueJob j, List<string> keys, string audio, List<string> errs)
        {
            if (keys == null) { if (audio.Length > 0) errs.Add("audio predefinito indicato senza elenco di tracce"); return; }
            if (keys.Count == 0) errs.Add("elenco tracce vuoto");
            foreach (string k in keys) if (!Regex.IsMatch(k, "^(audio|subtitle):[0-9a-f]{4}(:core)?$")) errs.Add("traccia non valida \"" + k + "\"");
            if (audio.Length > 0 && !keys.Contains(audio)) errs.Add("l'audio predefinito non è tra le tracce scelte");
            j.TrackKeys = keys.Distinct().ToList(); j.DefaultAudio = audio;
        }

        static void CheckOptions(QueueJob j, List<string> errs)
        {
            if (j.TrackKeys != null && j.Profile != QProfiles.Jellyfin) errs.Add("la scelta delle tracce vale solo per il profilo jellyfin (l'Archivio le conserva tutte)");
            if (j.Kind != QueueJob.Disc && j.Ac3Ita) errs.Add("la traccia AC-3 italiana aggiuntiva è disponibile solo per i dischi BDMV");
        }

        static QueueJob Build(string kind, string source, string dest, string name, string profile, string playlist, string defaultDestination, List<string> errs)
        {
            QueueJob j = new QueueJob();
            string why;
            string s = QueuePaths.Normalize(source, out why);
            if (s == null) { errs.Add("sorgente: " + why); s = ""; }
            string ext = s.Length > 0 ? Path.GetExtension(s).ToLowerInvariant() : "";
            if (kind.Length == 0) kind = ext == ".iso" ? QueueJob.Iso : QueueScan.VideoExtensions.Contains(ext) && !Directory.Exists(s) ? QueueJob.File : QueueJob.Disc;
            if (kind != QueueJob.Disc && kind != QueueJob.File && kind != QueueJob.Iso) { errs.Add("tipo sconosciuto \"" + kind + "\""); kind = QueueJob.Disc; }
            j.Kind = kind; j.Source = kind == QueueJob.Disc && s.Length > 0 ? QueuePaths.DiscRoot(s) : s;
            if (dest.Length > 0) { string d = QueuePaths.Normalize(dest, out why); if (d == null) errs.Add("destinazione: " + why); else j.Destination = d; }
            else j.Destination = defaultDestination ?? "";
            if (name.Length > 0)
            {
                if (PathUtil.SafeFileName(name) != name) errs.Add("nome del file non valido \"" + name + "\"");
                j.OutputName = name; j.NameAuto = false;
            }
            string p = profile.Length > 0 && !QProfiles.All.Contains(profile) ? null : QProfiles.Resolve(kind, profile);
            if (p == null) errs.Add("profilo \"" + profile + "\" non valido per questa sorgente"); else j.Profile = p;
            if (playlist.Length > 0)
            {
                if (kind != QueueJob.Disc) errs.Add("la playlist vale solo per i dischi BDMV");
                else if (!QueuePaths.IsPlaylistName(playlist)) errs.Add("playlist non valida \"" + playlist + "\"");
                j.Playlist = playlist; j.PlaylistOrigin = "utente";
            }
            return j;
        }

        // ---- coda locale (richiesta + stato)
        public static string WriteStore(List<QueueJob> jobs, long reserve)
        {
            Dictionary<string, object> d = Header("coda");
            d["RiservaByte"] = reserve;
            d["Job"] = jobs.Select(j =>
            {
                Dictionary<string, object> x = Request(j);
                x["Nome"] = j.OutputName; x["Playlist"] = j.Playlist; x["Impronta"] = j.Fingerprint;
                x["Id"] = j.Id; x["NomeAutomatico"] = j.NameAuto; x["OriginePlaylist"] = j.PlaylistOrigin;
                x["Stato"] = QStates.Key(j.State); x["Messaggio"] = j.Message; x["Riepilogo"] = j.Summary; x["Analizzato"] = j.Analyzed; x["DaRicontrollare"] = j.RecoverCheck;
                x["Tentativo"] = j.AttemptId; x["Inizio"] = j.StartedAt; x["Fine"] = j.EndedAt; x["Uscita"] = j.OutputPath; x["ByteUscita"] = j.OutputBytes;
                x["ReportTxt"] = j.ReportTxt; x["ReportJson"] = j.ReportJson; x["Log"] = j.LogPath; x["EsitoMotore"] = j.EngineStatus; x["Interruzioni"] = j.Interruptions;
                x["TemporaneiPrima"] = j.TempBefore; x["TemporaneiRimasti"] = j.Leftovers; x["Esclusioni"] = j.Exclusions;
                x["Candidati"] = j.Candidates.Select(c => (object)new Dictionary<string, object> {
                    { "Playlist", c.Name }, { "Durata", c.Duration }, { "Clip", c.Clips }, { "Capitoli", c.Chapters }, { "Impronta", c.Impronta }, { "Note", c.Note }, { "Blocco", c.Blocked },
                    { "Tracce", c.Tracks.Select(t => (object)new[] { t.Key, t.Kind, t.Text, t.Jelly }).ToList() } }).ToList();
                return (object)x;
            }).ToList();
            return Json.Write(d);
        }

        public static List<QueueJob> ReadStore(string text, out long reserve)
        {
            object o = Json.Parse(text);
            if (Json.Str(o, "Formato") != Name || Json.Str(o, "Versione") != Version.ToString() || Json.Str(o, "Contenuto") != "coda") throw new InvalidDataException("non è una coda salvata da questa versione");
            reserve = (long)Json.Dbl(o, "RiservaByte", QueueStore.DefaultReserve);
            if (reserve < 0) reserve = QueueStore.DefaultReserve;
            Func<object, string, bool> b = (x, k) => object.Equals(Json.Get(x, k), true);
            Func<object, string, List<string>> l = (x, k) => Json.Arr(x, k).Select(y => Convert.ToString(y, CultureInfo.InvariantCulture)).ToList();
            List<QueueJob> r = new List<QueueJob>();
            HashSet<string> ids = new HashSet<string>();
            foreach (object x in Json.Arr(o, "Job"))
            {
                QueueJob j = new QueueJob();
                j.Id = Json.Str(x, "Id"); j.Kind = Json.Str(x, "Tipo"); j.Source = Json.Str(x, "Sorgente"); j.Destination = Json.Str(x, "Destinazione"); j.OutputName = Json.Str(x, "Nome"); j.Profile = Json.Str(x, "Profilo");
                if (!Regex.IsMatch(j.Id, "^[0-9a-f]{32}$") || !ids.Add(j.Id)) throw new InvalidDataException("identificativo di job non valido o ripetuto");
                if (j.Source.Length == 0 || !QProfiles.All.Contains(j.Profile)) throw new InvalidDataException("job " + j.Id + " incompleto");
                QState st;
                if (!QStates.TryParse(Json.Str(x, "Stato"), out st)) throw new InvalidDataException("stato sconosciuto nel job " + j.Id);
                j.State = st;
                j.Playlist = Json.Str(x, "Playlist"); j.PlaylistOrigin = Json.Str(x, "OriginePlaylist"); j.Fingerprint = Json.Str(x, "Impronta");
                j.NameAuto = b(x, "NomeAutomatico"); j.Ac3Ita = b(x, "Ac3Italiano"); j.AllowUnverified = b(x, "ConsentiNonVerificato");
                if (Json.Get(x, "Tracce") != null) { j.TrackKeys = l(x, "Tracce"); j.DefaultAudio = Json.Str(x, "AudioPredefinito"); }
                j.AcceptedExclusions = l(x, "EsclusioniAccettate");
                j.Message = Json.Str(x, "Messaggio"); j.Summary = Json.Str(x, "Riepilogo"); j.Analyzed = b(x, "Analizzato"); j.RecoverCheck = b(x, "DaRicontrollare");
                j.AttemptId = Json.Str(x, "Tentativo"); j.StartedAt = Json.Str(x, "Inizio"); j.EndedAt = Json.Str(x, "Fine"); j.OutputPath = Json.Str(x, "Uscita"); j.OutputBytes = (long)Json.Dbl(x, "ByteUscita", 0);
                j.ReportTxt = Json.Str(x, "ReportTxt"); j.ReportJson = Json.Str(x, "ReportJson"); j.LogPath = Json.Str(x, "Log"); j.EngineStatus = Json.Str(x, "EsitoMotore"); j.Interruptions = (int)Json.Dbl(x, "Interruzioni", 0);
                j.TempBefore = l(x, "TemporaneiPrima"); j.Leftovers = l(x, "TemporaneiRimasti"); j.Exclusions = l(x, "Esclusioni");
                foreach (object c in Json.Arr(x, "Candidati"))
                {
                    QueueCandidate k = new QueueCandidate { Name = Json.Str(c, "Playlist"), Duration = Json.Dbl(c, "Durata", 0), Clips = (int)Json.Dbl(c, "Clip", 0), Chapters = (int)Json.Dbl(c, "Capitoli", 0), Impronta = Json.Str(c, "Impronta"), Note = Json.Str(c, "Note"), Blocked = Json.Str(c, "Blocco") };
                    foreach (object t in Json.Arr(c, "Tracce")) { object[] a = t as object[]; if (a != null && a.Length == 4) k.Tracks.Add(new QueueTrack { Key = "" + a[0], Kind = "" + a[1], Text = "" + a[2], Jelly = "" + a[3] }); }
                    j.Candidates.Add(k);
                }
                r.Add(j);
            }
            return r;
        }
    }

    // ------------------------------------------------------------------ archivio persistente
    public sealed class QueueStore : IDisposable
    {
        public const long DefaultReserve = 5L << 30;   // riserva prudenziale: 5 GiB oltre alla stima
        readonly object sync = new object();
        List<QueueJob> jobs = new List<QueueJob>();
        FileStream lockFile;
        long reserve = DefaultReserve, revision;
        public readonly string FilePath;
        public readonly List<string> LoadNotes = new List<string>();
        public string LockProblem = "";
        public static Action<string> TestBeforeReplace;   // collaudo: simula un'interruzione durante il salvataggio

        public QueueStore(string path)
        {
            FilePath = Path.GetFullPath(path);
            if (File.Exists(FilePath) || File.Exists(FilePath + ".bak")) { if (TryLock()) Load(); else LoadReadOnly(); }
        }

        public long Revision { get { lock (sync) return revision; } }
        public bool Owned { get { return lockFile != null; } }
        public long ReserveBytes { get { lock (sync) return reserve; } }
        public void SetReserve(long bytes) { Change(delegate { reserve = Math.Max(0, bytes); }); }
        public List<QueueJob> Snapshot() { lock (sync) return jobs.Select(x => x.Clone()).ToList(); }
        public QueueJob Get(string id) { lock (sync) { QueueJob j = jobs.FirstOrDefault(x => x.Id == id); return j == null ? null : j.Clone(); } }
        public int Count { get { lock (sync) return jobs.Count; } }

        // Una sola istanza alla volta possiede la coda: il blocco cade da solo se il programma si chiude o si blocca.
        bool TryLock()
        {
            if (lockFile != null) return true;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
                lockFile = new FileStream(FilePath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
                LockProblem = "";
                return true;
            }
            catch (Exception ex)
            {
                if (!(ex is IOException || ex is UnauthorizedAccessException)) throw;
                LockProblem = "La coda è già aperta in un'altra finestra del programma (o la cartella non è scrivibile): qui è in sola lettura. " + ex.Message;
                return false;
            }
        }

        void EnsureOwned()
        {
            if (lockFile != null) return;
            if (!TryLock()) throw new QueueException(LockProblem);
            if (File.Exists(FilePath) || File.Exists(FilePath + ".bak")) Load();
        }

        static List<QueueJob> Read(string p, out long res) { return QueueFormat.ReadStore(File.ReadAllText(p, Encoding.UTF8), out res); }

        void LoadReadOnly() { try { jobs = Read(FilePath, out reserve); } catch (Exception ex) { LoadNotes.Add("Coda non leggibile: " + ex.Message); } }

        void Load()
        {
            string bak = FilePath + ".bak";
            Exception first = null;
            // salvataggi interrotti da un crash: qui il blocco e' nostro, quindi nessuno li sta scrivendo
            foreach (string t in Directory.GetFiles(Path.GetDirectoryName(FilePath), Path.GetFileName(FilePath) + ".*.tmp"))
                if (Regex.IsMatch(Path.GetFileName(t).Substring(Path.GetFileName(FilePath).Length), "^\\.[0-9a-f]{32}\\.tmp$")) { try { File.Delete(t); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
            if (File.Exists(FilePath))
            {
                try { jobs = Read(FilePath, out reserve); revision++; return; }
                catch (Exception ex) { first = ex; }
                // mai buttare una coda illeggibile: resta accanto con un nome nuovo
                string kept = FilePath + ".illeggibile-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N").Substring(0, 6);
                File.Move(FilePath, kept);
                LoadNotes.Add("Il file della coda era illeggibile (" + first.Message + "): conservato come " + Path.GetFileName(kept) + ".");
            }
            if (File.Exists(bak))
            {
                try { jobs = Read(bak, out reserve); revision++; LoadNotes.Add("Coda ripresa dalla copia precedente (.bak): controllare gli ultimi stati."); return; }
                catch (Exception ex) { LoadNotes.Add("Anche la copia .bak non è leggibile: " + ex.Message); }
            }
            jobs = new List<QueueJob>(); revision++;
        }

        void Save()
        {
            string tmp = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                byte[] b = new UTF8Encoding(false).GetBytes(QueueFormat.WriteStore(jobs, reserve));
                using (FileStream f = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { f.Write(b, 0, b.Length); f.Flush(true); }
                if (TestBeforeReplace != null) TestBeforeReplace(tmp);
                for (int n = 0; ; n++)
                {
                    try { if (File.Exists(FilePath)) File.Replace(tmp, FilePath, FilePath + ".bak"); else File.Move(tmp, FilePath); break; }
                    catch (IOException) { if (n >= 5 || !File.Exists(tmp)) throw; System.Threading.Thread.Sleep(60); }   // antivirus o backup che tiene aperto il file per un attimo
                }
            }
            catch { try { if (File.Exists(tmp)) File.Delete(tmp); } catch (IOException) { } throw; }
        }

        // Modifica + salvataggio come unica operazione: se il salvataggio fallisce la modifica viene annullata.
        void Change(Action a)
        {
            lock (sync)
            {
                EnsureOwned();
                List<QueueJob> oldJobs = jobs; long oldRes = reserve;
                jobs = jobs.Select(x => x.Clone()).ToList();
                try { a(); Save(); revision++; }
                catch { jobs = oldJobs; reserve = oldRes; throw; }
            }
        }

        QueueJob Find(string id) { QueueJob j = jobs.FirstOrDefault(x => x.Id == id); if (j == null) throw new QueueException("Job non più presente nella coda."); return j; }

        public void Update(string id, Action<QueueJob> a) { Change(delegate { a(Find(id)); }); }

        // Stato mostrato durante il lavoro (es. da conversione a verifica): non serve salvarlo, il ripristino e' lo stesso.
        public void SetVolatile(string id, QState s) { lock (sync) { QueueJob j = jobs.FirstOrDefault(x => x.Id == id); if (j != null && j.State != s && QStates.Active(j.State)) { j.State = s; revision++; } } }

        public static bool SameWork(QueueJob a, QueueJob b)
        {
            return string.Equals(a.Source, b.Source, StringComparison.OrdinalIgnoreCase) && a.Profile == b.Profile &&
                (a.Playlist.Length == 0 || b.Playlist.Length == 0 || string.Equals(a.Playlist, b.Playlist, StringComparison.OrdinalIgnoreCase));
        }

        // Aggiunge i job non gia' presenti; ritorna quanti sono stati aggiunti e descrive i duplicati saltati.
        public int Add(IEnumerable<QueueJob> items, List<string> skipped)
        {
            int n = 0;
            List<QueueJob> list = items.ToList();
            if (list.Count == 0) return 0;
            Change(delegate
            {
                foreach (QueueJob x in list)
                {
                    QueueJob dup = jobs.FirstOrDefault(y => SameWork(x, y));
                    if (dup != null) { if (skipped != null) skipped.Add(x.Source + ": già in coda (" + QStates.Label(dup.State).ToLowerInvariant() + ")"); continue; }
                    if (jobs.Count >= QueueFormat.MaxJobs) throw new QueueException("La coda ha raggiunto il massimo di " + QueueFormat.MaxJobs + " job.");
                    QueueJob c = x.Clone(); c.Id = Guid.NewGuid().ToString("N"); c.State = QState.InAttesa;
                    jobs.Add(c); n++;
                }
            });
            return n;
        }

        static void Idle(QueueJob j) { if (QStates.Active(j.State)) throw new QueueException("Il job è in lavorazione: annullarlo o attendere la fine prima di modificarlo."); }
        static void Editable(QueueJob j) { Idle(j); if (QStates.Finished(j.State)) throw new QueueException("Il job è già concluso: per rifarlo rimuovere la riga e aggiungere di nuovo la sorgente."); }

        static void Requeue(QueueJob j)
        {
            j.State = QState.InAttesa; j.Message = ""; j.Analyzed = false; j.Interruptions = 0; j.RecoverCheck = false;
        }

        public void Edit(string id, QueueEdit e)
        {
            Update(id, delegate (QueueJob j)
            {
                Editable(j);
                string why;
                if (e.Destination != null) { string d = QueuePaths.Normalize(e.Destination, out why); if (d == null) throw new QueueException("Destinazione: " + why); j.Destination = d; }
                if (e.OutputName != null)
                {
                    string n = e.OutputName.Trim();
                    if (n.Length == 0) { j.NameAuto = true; j.OutputName = ""; }
                    else { if (PathUtil.SafeFileName(n) != n) throw new QueueException("Nome del file non valido: " + n); j.NameAuto = false; j.OutputName = n; }
                }
                if (e.Profile != null)
                {
                    string p = QProfiles.Resolve(j.Kind, e.Profile);
                    if (p == null) throw new QueueException("Il profilo \"" + QProfiles.Label(e.Profile) + "\" non si applica a " + j.DisplaySource + ".");
                    if (p != j.Profile) { j.Profile = p; j.AcceptedExclusions.Clear(); j.Exclusions.Clear(); if (p != QProfiles.Jellyfin) { j.TrackKeys = null; j.DefaultAudio = ""; } if (j.NameAuto) j.OutputName = ""; }
                }
                if (e.Ac3Ita.HasValue) j.Ac3Ita = e.Ac3Ita.Value && j.Kind == QueueJob.Disc;
                if (e.AllowUnverified.HasValue) j.AllowUnverified = e.AllowUnverified.Value;
                if (e.SetTracks && j.Profile == QProfiles.Jellyfin) { j.TrackKeys = e.TrackKeys == null ? null : new List<string>(e.TrackKeys); j.DefaultAudio = e.DefaultAudio ?? ""; }
                if (e.AcceptExclusions != null) j.AcceptedExclusions = new List<string>(e.AcceptExclusions);
                if (jobs.Any(y => y.Id != j.Id && SameWork(j, y))) throw new QueueException("Con questo profilo il job sarebbe un duplicato di un'altra riga.");
                Requeue(j);
            });
        }

        // Scelta esplicita dell'utente. Con piu' playlist si creano righe aggiuntive, una per playlist.
        public void ChoosePlaylists(string id, IList<string> names)
        {
            if (names.Count == 0) return;
            Change(delegate
            {
                QueueJob j = Find(id);
                Editable(j);
                if (j.Kind != QueueJob.Disc) throw new QueueException("La playlist si sceglie solo per i dischi BDMV.");
                int at = jobs.IndexOf(j);
                for (int i = 0; i < names.Count; i++)
                {
                    string n = names[i];
                    if (!QueuePaths.IsPlaylistName(n)) throw new QueueException("Playlist non valida: " + n);
                    if (jobs.Any(y => y.Id != id && y.Profile == j.Profile && string.Equals(y.Source, j.Source, StringComparison.OrdinalIgnoreCase) && string.Equals(y.Playlist, n, StringComparison.OrdinalIgnoreCase)))
                        throw new QueueException("La playlist " + n + " di " + j.DisplaySource + " è già in coda.");
                    QueueJob x = j;
                    if (i > 0) { x = j.Clone(); x.Id = Guid.NewGuid().ToString("N"); x.NameAuto = true; jobs.Insert(at + i, x); }
                    x.Playlist = n; x.PlaylistOrigin = "utente"; if (x.NameAuto) x.OutputName = "";
                    QueueCandidate c = x.Candidates.FirstOrDefault(k => string.Equals(k.Name, n, StringComparison.OrdinalIgnoreCase));
                    x.Fingerprint = c == null ? "" : c.Impronta;
                    Requeue(x);
                }
            });
        }

        // "Rimetti in attesa": errori e job fermi. I job conclusi non si rifanno per sbaglio.
        public int Retry(ICollection<string> ids)
        {
            int n = 0;
            Change(delegate { foreach (QueueJob j in jobs.Where(x => ids.Contains(x.Id) && (x.State == QState.Errore || x.State == QState.DaDecidere || x.State == QState.DaPreparare))) { Requeue(j); n++; } });
            return n;
        }

        // Toglie solo la riga: nessun file viene cancellato.
        public int Remove(ICollection<string> ids)
        {
            int n = 0;
            Change(delegate { n = jobs.RemoveAll(x => ids.Contains(x.Id) && !QStates.Active(x.State)); });
            return n;
        }

        public void Move(string id, int delta)
        {
            Change(delegate { QueueJob j = Find(id); int i = jobs.IndexOf(j), k = Math.Max(0, Math.Min(jobs.Count - 1, i + delta)); jobs.RemoveAt(i); jobs.Insert(k, j); });
        }

        // Prossimo job da prendere: lo marca "analisi" e salva nello stesso passo.
        public QueueJob Take(bool analyzeOnly)
        {
            QueueJob r = null;
            lock (sync)
            {
                QueueJob j = jobs.FirstOrDefault(x => x.State == QState.InAttesa && (!analyzeOnly || (!x.Analyzed && !x.RecoverCheck)));
                if (j == null) return null;
                string id = j.Id;
                Update(id, x => { x.State = QState.Analisi; if (!x.RecoverCheck) x.AttemptId = ""; });   // un tentativo precedente non deve contare come prova di questo
                r = Get(id);
            }
            return r;
        }

        public bool AnyToAnalyze { get { lock (sync) return jobs.Any(x => x.State == QState.InAttesa && !x.Analyzed && !x.RecoverCheck); } }

        // Nome automatico che non coincide con l'uscita prevista di un'altra riga.
        public string UniqueName(QueueJob j, string name, bool derived)
        {
            lock (sync)
            {
                QueueJob t = j.Clone();
                for (int n = 1; n < 1000; n++)
                {
                    t.OutputName = n == 1 ? name : name + " (" + n + ")";
                    string path = QueuePaths.ExpectedOutput(t, derived);
                    if (!jobs.Any(y => y.Id != j.Id && y.OutputName.Length > 0 && y.Destination.Length > 0 && string.Equals(QueuePaths.ExpectedOutput(y, derived), path, StringComparison.OrdinalIgnoreCase))) return t.OutputName;
                }
                return name;
            }
        }

        public void Dispose() { lock (sync) { if (lockFile != null) { lockFile.Dispose(); lockFile = null; } } }
    }
}

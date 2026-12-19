// Convertitore di file video: analisi, piano (cosa viene copiato / convertito / escluso), copia senza perdita
// MKV <-> MP4 (anche MOV -> MP4/MKV, WebM -> MKV), verifica per rilettura con un lettore separato, pubblicazione
// atomica senza sovrascrittura, report. La ricodifica "MP4 compatibile" e' in ConvTranscode.cs.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Brs
{
    public enum ConvPreset { CopyMkv, CopyMp4, Mp4Compat }

    public class ConvPlan
    {
        public ConvPreset Preset;
        public MediaInfo Info;
        public List<string> Blockers = new List<string>();     // impediscono la conversione
        public List<string> Exclusions = new List<string>();   // dati NON trasferiti: servono conferma esplicita
        public List<string> Changes = new List<string>();      // trasformazioni dichiarate dal preset (ricodifica, downmix...)
        public List<string> Kept = new List<string>();         // tracce e dati trasferiti
        public List<string> Limits = new List<string>();
        public List<MTrack> Selected = new List<MTrack>();
        public List<MChapter> Chapters = new List<MChapter>();
        public string Extension = ".mkv";
        public long EstimatedBytes;
        public object Transcode;                                // piano Media Foundation (ConvTranscode)
        public bool NeedsConsent { get { return Exclusions.Count > 0; } }

        public string Text()
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("PIANO DI CONVERSIONE - " + Conv.PresetName(Preset));
            sb.AppendLine("Sorgente: " + Info.Path);
            sb.AppendLine("Contenitore riconosciuto dal contenuto: " + Sniff.ContainerName(Info.Container) + (Info.Brand.Length > 0 ? " (" + Info.Brand.Trim() + ")" : ""));
            if (Info.DurationSec > 0) sb.AppendLine("Durata: " + PathUtil.Duration(Info.DurationSec) + "   Dimensione: " + PathUtil.Bytes(Info.FileBytes));
            if (Blockers.Count > 0) { sb.AppendLine(); sb.AppendLine("IMPOSSIBILE PROCEDERE:"); foreach (string x in Blockers) sb.AppendLine(" - " + x); }
            if (Kept.Count > 0) { sb.AppendLine(); sb.AppendLine("TRASFERITO" + (Preset == ConvPreset.Mp4Compat ? "" : " SENZA RICODIFICA") + ":"); foreach (string x in Kept) sb.AppendLine(" + " + x); }
            if (Changes.Count > 0) { sb.AppendLine(); sb.AppendLine("CONVERTITO / MODIFICATO (previsto dal preset scelto):"); foreach (string x in Changes) sb.AppendLine(" ~ " + x); }
            if (Exclusions.Count > 0) { sb.AppendLine(); sb.AppendLine("NON TRASFERITO (serve la tua conferma esplicita):"); foreach (string x in Exclusions) sb.AppendLine(" - " + x); }
            if (Limits.Count > 0) { sb.AppendLine(); sb.AppendLine("LIMITI:"); foreach (string x in Limits) sb.AppendLine(" ! " + x); }
            if (Blockers.Count == 0) { sb.AppendLine(); sb.AppendLine("File di uscita: " + Extension.ToUpperInvariant().TrimStart('.') + ", stima " + PathUtil.Bytes(EstimatedBytes) + "; scritto in una cartella temporanea e pubblicato solo dopo la verifica."); }
            return sb.ToString();
        }
    }

    public class ConvRequest
    {
        public string Id = Guid.NewGuid().ToString("N");
        public string Source = "", Destination = "", OutputName = "";
        public ConvPreset Preset;
        public bool AcceptExclusions;
        public double TestCancelAtPercent = -1;   // solo collaudo: annulla quando l'avanzamento supera questa soglia
        public double DecodeCheckSeconds = 120;   // prova di decodifica con Media Foundation (0 = nessuna, <0 = tutto il file)
    }

    public class ConvResult
    {
        public string JobId = "", Source = "", Destination = "", Preset = "", Status = "", FinalPath = "", PlanText = "", ReportTxt = "", ReportJson = "";
        public string StartedAt = "", EndedAt = "", OutputSha256 = "", TempDir = "", DecodeCheck = "";
        public long OutputBytes;
        public bool Published;
        public List<string> Reasons = new List<string>();
        public List<string> Warnings = new List<string>();
        public List<Check> Checks = new List<Check>();
        public List<string> TrackSummary = new List<string>();
        public int ExitCode
        {
            get
            {
                if (Status == "Verificato") return 0;
                if (Status == "Da confermare" || Status == "Bloccato") return 3;
                if (Status == "Annullato") return 4;
                return 1;
            }
        }
    }

    public static class Conv
    {
        public static string PresetName(ConvPreset p)
        {
            switch (p)
            {
                case ConvPreset.CopyMkv: return "Copia senza perdita in MKV (cambio di contenitore, nessuna ricodifica)";
                case ConvPreset.CopyMp4: return "Copia senza perdita in MP4 (cambio di contenitore, solo tracce compatibili)";
                default: return "MP4 compatibile H.264 + AAC per TV, telefono e PC (ricodifica con Windows Media Foundation)";
            }
        }
        public static string PresetKey(ConvPreset p) { return p == ConvPreset.CopyMkv ? "copia-mkv" : p == ConvPreset.CopyMp4 ? "copia-mp4" : "mp4-compatibile"; }
        public static bool TryPreset(string s, out ConvPreset p)
        {
            p = ConvPreset.CopyMkv;
            switch ((s ?? "").ToLowerInvariant())
            {
                case "copia-mkv": p = ConvPreset.CopyMkv; return true;
                case "copia-mp4": p = ConvPreset.CopyMp4; return true;
                case "mp4-compatibile": p = ConvPreset.Mp4Compat; return true;
            }
            return false;
        }

        // ------------------------------------------------------------------ analisi
        public static MediaInfo Probe(string path, CancelFlag c = null)
        {
            string brand;
            string cont = Sniff.Container(path, out brand);
            MediaInfo mi;
            try
            {
                if (cont == "mp4" || cont == "mov") mi = IsoReader.Read(path);
                else if (cont == "mkv" || cont == "webm") mi = MkvIn.Read(path, c);
                else
                {
                    mi = new MediaInfo { Path = path, Container = cont, Brand = brand, FileBytes = new FileInfo(path).Length };
                    if (cont == "") mi.Blockers.Add("Formato non riconosciuto dal contenuto del file (estensione " + Path.GetExtension(path) + "): non viene trattato.");
                }
            }
            catch (OperationCancelled) { throw; }
            catch (Exception ex)
            {
                mi = new MediaInfo { Path = path, Container = cont, Brand = brand, FileBytes = new FileInfo(path).Length };
                mi.Blockers.Add("File " + Sniff.ContainerName(cont) + " non leggibile: " + ex.Message);
            }
            if (cont != "" && !Sniff.ExtensionMatches(cont, Path.GetExtension(path)))
                mi.Notes.Add("L'estensione " + Path.GetExtension(path) + " non corrisponde al contenuto (" + Sniff.ContainerName(cont) + "): conta il contenuto.");
            return mi;
        }

        public static string Describe(MediaInfo mi)
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("File: " + mi.Path);
            sb.AppendLine("Contenitore (dal contenuto): " + Sniff.ContainerName(mi.Container) + (mi.Brand.Length > 0 ? " [" + mi.Brand.Trim() + "]" : "") + ", " + PathUtil.Bytes(mi.FileBytes) + (mi.DurationSec > 0 ? ", durata " + PathUtil.Duration(mi.DurationSec) : ""));
            if (mi.Title.Length > 0) sb.AppendLine("Titolo: " + mi.Title);
            foreach (MTrack t in mi.Tracks) sb.AppendLine("  " + t.Describe());
            if (mi.Chapters.Count > 0) sb.AppendLine("  Capitoli: " + mi.Chapters.Count + (mi.ChaptersOrdered ? " (ordinati/collegati)" : ""));
            if (mi.Attachments > 0) sb.AppendLine("  Allegati: " + mi.Attachments);
            foreach (string n in mi.Notes) sb.AppendLine("  Nota: " + n);
            foreach (MTrack t in mi.Tracks) foreach (string n in t.Notes) sb.AppendLine("  Nota traccia #" + t.Id + ": " + n);
            foreach (string b in mi.Blockers) sb.AppendLine("  BLOCCO: " + b);
            return sb.ToString();
        }

        // ------------------------------------------------------------------ piano
        public static ConvPlan Plan(MediaInfo mi, ConvPreset preset)
        {
            if (preset == ConvPreset.Mp4Compat) return Transcode.Plan(mi);
            ConvPlan p = new ConvPlan { Preset = preset, Info = mi, Extension = preset == ConvPreset.CopyMp4 ? ".mp4" : ".mkv" };
            p.Blockers.AddRange(mi.Blockers);
            bool toMp4 = preset == ConvPreset.CopyMp4;
            bool fromIso = mi.Container == "mp4" || mi.Container == "mov", fromMkv = mi.Container == "mkv" || mi.Container == "webm";
            if (!fromIso && !fromMkv)
            {
                if (mi.Container == "ts" || mi.Container == "m2ts")
                    p.Blockers.Add("Copia senza perdita da " + Sniff.ContainerName(mi.Container) + " non implementata in questa beta: usa \"MP4 compatibile\" (ricodifica) oppure, per un disco Blu-ray, la sezione BDMV (Archivio).");
                else if (mi.Container == "avi")
                    p.Blockers.Add("Copia senza perdita da AVI non implementata in questa beta: usa \"MP4 compatibile\" (ricodifica).");
                else if (mi.Container != "") p.Blockers.Add("Contenitore " + Sniff.ContainerName(mi.Container) + " non gestito dalla copia senza perdita.");
                return p;
            }
            if (fromMkv && !toMp4 && mi.Container == "mkv") p.Limits.Add("La sorgente e' gia' un MKV: la copia riscrive il file (utile solo per verificarlo/ripulirlo).");
            if (fromIso && toMp4 && mi.Container == "mp4") p.Limits.Add("La sorgente e' gia' un MP4: la copia riscrive il file con il moov in testa (avvio rapido).");
            if (mi.Encrypted) p.Blockers.Add("Sorgente cifrata/protetta: non viene letta ne' copiata.");
            if (mi.ChaptersOrdered) p.Blockers.Add("Capitoli ordinati/collegati (ordered chapters): l'ordine di riproduzione non sarebbe conservato.");

            List<MTrack> media = mi.Media.ToList();
            if (!media.Any(t => t.Kind == "video" || t.Kind == "audio")) p.Blockers.Add("Nessuna traccia video o audio.");
            foreach (MTrack t in media)
            {
                string why = TrackIssue(mi, t, toMp4);
                if (why == null) { p.Selected.Add(t); p.Kept.Add(t.Describe()); continue; }
                string d = t.Describe() + ": " + why;
                if (t.Kind == "video" && media.Count(x => x.Kind == "video") == 1) p.Blockers.Add("Video non copiabile - " + d);
                else p.Exclusions.Add("Traccia " + d);
            }
            if (p.Selected.Count > 0 && !p.Selected.Any(t => t.Kind == "video" || t.Kind == "audio")) p.Blockers.Add("Nessuna traccia video o audio copiabile.");
            if (p.Selected.Count(t => t.Kind == "video") > 1) p.Limits.Add("Piu' tracce video: molti lettori mostrano solo la prima.");
            if (!toMp4 && p.Selected.Any(t => t.Id > 126) && fromMkv) p.Blockers.Add("Numeri di traccia oltre 126: non supportati dal writer MKV integrato.");
            // edit list (MP4 -> MKV)
            if (fromIso && !toMp4)
                foreach (MTrack t in p.Selected)
                {
                    string e = EditIssue(t);
                    if (e != null) p.Blockers.Add("Traccia #" + t.Id + ": " + e);
                }
            // metadati
            if (mi.Chapters.Count > 0) { p.Chapters = mi.Chapters.Where(x => x.StartNs >= 0).OrderBy(x => x.StartNs).ToList(); p.Kept.Add("Capitoli: " + p.Chapters.Count + " (con i nomi)"); }
            p.Exclusions.AddRange(mi.Losses);
            if (mi.Attachments > 0) p.Exclusions.Add("Allegati Matroska (" + mi.Attachments + ", es. font dei sottotitoli): non copiati.");
            if (mi.HasGlobalTags) p.Exclusions.Add("Tag/metadati descrittivi globali (titolo, commenti, statistiche): non copiati.");
            if (mi.Title.Length > 0 && toMp4) p.Exclusions.Add("Titolo del file \"" + mi.Title + "\": non copiato nell'MP4.");
            else if (mi.Title.Length > 0) p.Kept.Add("Titolo: " + mi.Title);
            foreach (MTrack t in p.Selected)
            {
                if (t.HasBlockAdditions) p.Exclusions.Add("Traccia #" + t.Id + ": dati aggiuntivi dei blocchi (BlockAdditions, es. HDR10+ dinamico o dati Dolby Vision fuori banda) non copiati.");
                if (fromMkv && t.Kind == "audio" && t.HasDurations) p.Exclusions.Add("Traccia #" + t.Id + ": durate esplicite dei blocchi audio (taglio finale) non copiate.");
                if (t.Color.IsHdr || t.Color.Mastering != null) p.Kept.Add("Traccia #" + t.Id + ": metadati HDR statici (" + t.Color.Describe() + ") nel contenitore; i metadati nel flusso video restano invariati.");
                if (t.DoviBox.Length > 0) p.Limits.Add("Dolby Vision: configurazione (" + t.DoviBox + ", profilo " + t.DoviProfile + ") e flusso copiati senza modifiche; nessuna certificazione Dolby Vision.");
                if (t.Notes.Any(n => n.StartsWith("profilo colore ICC"))) p.Exclusions.Add("Traccia #" + t.Id + ": profilo colore ICC non copiato.");
                if (t.Notes.Any(n => n.StartsWith("metadati spaziali"))) p.Exclusions.Add("Traccia #" + t.Id + ": metadati video spaziali/360° non copiati.");
                if (t.Notes.Any(n => n.StartsWith("video stereoscopico"))) p.Exclusions.Add("Traccia #" + t.Id + ": modalita' stereoscopica 3D non copiata.");
                if (t.Kind == "subtitle" && t.Codec == "text" && toMp4 && SubtitleHasTags(mi, t)) p.Exclusions.Add("Traccia #" + t.Id + ": formattazione dei sottotitoli (corsivo, grassetto, colori) rimossa nel formato testo MP4.");
                if (t.Kind == "subtitle" && t.Codec == "tx3g" && !toMp4) p.Changes.Add("Traccia #" + t.Id + ": sottotitoli testo MP4 (tx3g) riscritti come SRT/UTF-8 (stili tx3g non copiati).");
                if (t.Kind == "subtitle" && t.Codec == "text" && toMp4) p.Changes.Add("Traccia #" + t.Id + ": sottotitoli SRT/UTF-8 riscritti come testo MP4 (tx3g), stessi tempi.");
                if (t.Interlaced) p.Limits.Add("Traccia #" + t.Id + ": video interlacciato copiato cosi' com'e' (nessun deinterlacciamento).");
                if (t.Rotation > 0 && toMp4) p.Kept.Add("Traccia #" + t.Id + ": rotazione " + t.Rotation + "° (matrice di visualizzazione copiata).");
            }
            if (fromMkv && toMp4) p.Changes.Add("Tempi: il formato MKV memorizza i tempi al millisecondo; nell'MP4 vengono riallineati alla cadenza dichiarata quando lo scarto e' inferiore a un tick della sorgente.");
            if (fromIso && !toMp4) p.Changes.Add("Tempi: l'MKV memorizza i tempi al millisecondo (arrotondamento massimo 0,5 ms).");
            p.Limits.Add("Nessuna ricodifica: qualita' identica alla sorgente. La compatibilita' con TV/telefoni dipende dai codec originali.");
            p.Limits.Add("La verifica confronta i dati riletti dal file prodotto; non certifica la riproduzione su uno specifico televisore.");
            p.EstimatedBytes = p.Selected.Sum(t => t.Bytes) + p.Selected.Sum(t => (long)t.Samples.Count) * 24 + (1 << 20);
            return p;
        }

        static readonly string[] Mp4Codecs = { "avc", "hevc", "aac", "ac3", "eac3", "mp3", "text", "tx3g" };

        static string TrackIssue(MediaInfo mi, MTrack t, bool toMp4)
        {
            if (t.Problems.Count > 0) return string.Join("; ", t.Problems.Distinct().ToArray());
            if (t.Samples.Count == 0) return "nessun campione";
            bool fromMkv = mi.Container == "mkv" || mi.Container == "webm";
            if (t.Kind == "data") return "traccia di dati/metadati temporizzati (" + (t.Handler.Length > 0 ? t.Handler : t.CodecTag) + ") non trasferibile";
            if (toMp4)
            {
                if (!Mp4Codecs.Contains(t.Codec)) return CodecName(t) + " non copiabile in MP4 in questa beta (usa la copia in MKV o \"MP4 compatibile\")";
                if ((t.Codec == "avc" || t.Codec == "hevc") && (t.Config == null || t.Config.Length < 7)) return "configurazione del decoder (avcC/hvcC) assente";
                if (t.Codec == "aac" && (t.Config == null || t.Config.Length < 2)) return "AudioSpecificConfig AAC assente";
                if (t.Rotation < 0) return "rotazione/orientamento non standard non trasferibile";
                if (t.DoviBox.Length > 0 && t.DoviProfile != 5 && t.DoviProfile != 8 && t.DoviProfile != 10) return "Dolby Vision profilo " + t.DoviProfile + " non rappresentabile in MP4 (usa la copia in MKV)";
                if (t.Kind == "audio" && t.SampleRate <= 0) return "frequenza di campionamento sconosciuta";
                return null;
            }
            // destinazione MKV
            if (fromMkv)
            {
                if (t.RawMkvEntry == null) return "intestazione della traccia assente";
                return null;
            }
            if (t.Rotation != 0) return "video ruotato di " + (t.Rotation > 0 ? t.Rotation + "°" : "un angolo non standard") + ": l'MKV non ha un campo di rotazione supportato dai lettori (usa la copia in MP4)";
            switch (t.Codec)
            {
                case "avc": case "hevc": if (t.Config == null || t.Config.Length < 7) return "configurazione del decoder assente"; break;
                case "aac": if (t.Config == null || t.Config.Length < 2) return "AudioSpecificConfig assente"; break;
                case "ac3": case "eac3": case "mp3": case "tx3g": break;
                default: return CodecName(t) + " (" + t.CodecTag + ") non copiabile da MP4 a MKV in questa beta";
            }
            if (t.DoviBox.Length > 0 && t.CodecTag.StartsWith("dv")) return "Dolby Vision con voce " + t.CodecTag + " (senza compatibilita' HDR10/SDR) non copiato in MKV in questa beta";
            return null;
        }

        static string CodecName(MTrack t) { return MTrack.CodecName(t.Codec); }

        // MP4 -> MKV: accettate solo edit list semplici (nessuna, una sola, oppure vuota + una).
        static string EditIssue(MTrack t)
        {
            List<long[]> e = t.Edits;
            if (e.Count == 0) return null;
            int i = 0;
            if (e[0][1] == -1) i = 1;
            if (e.Count - i > 1) return "edit list con piu' segmenti: la sincronia non sarebbe garantita in MKV";
            if (e.Count - i == 1 && e[i][2] != 0x10000) return "edit list con velocita' diversa da 1";
            if (e.Count - i == 1 && e[i][1] < 0) return "edit list non valida";
            return null;
        }

        static readonly Regex TagRx = new Regex("<\\s*/?\\s*(i|b|u|s|font)(\\s[^>]*)?>|\\{\\\\[^}]*\\}", RegexOptions.IgnoreCase);
        public static string CleanSrt(string s) { return TagRx.Replace(s ?? "", "").Replace("\r\n", "\n"); }

        static bool SubtitleHasTags(MediaInfo mi, MTrack t)
        {
            using (FileStream fs = PathUtil.OpenSource(mi.Path, 1 << 16))
                foreach (MSample s in t.Samples)
                {
                    string x = Encoding.UTF8.GetString(ReadAt(fs, s.Pos, s.Size, t.StripHeader));
                    if (TagRx.IsMatch(x)) return true;
                }
            return false;
        }

        public static byte[] ReadAt(FileStream fs, long pos, int size, byte[] prefix = null)
        {
            int pl = prefix == null ? 0 : prefix.Length;
            byte[] b = new byte[pl + size];
            if (pl > 0) Buffer.BlockCopy(prefix, 0, b, 0, pl);
            fs.Position = pos;
            int g = 0; while (g < size) { int k = fs.Read(b, pl + g, size - g); if (k <= 0) throw new InvalidDataException("sorgente troncata"); g += k; }
            return b;
        }

        // ------------------------------------------------------------------ esecuzione
        public static ConvResult Run(Settings s, ConvRequest req, CancelFlag c, JobState st, long freeOverride = -1)
        {
            ConvResult R = new ConvResult { JobId = req.Id, Source = req.Source, Destination = req.Destination, Preset = PresetName(req.Preset), StartedAt = DateTime.Now.ToString("s") };
            string tempDir = null;
            string dest = "";
            CancelFlag work = c ?? new CancelFlag();

            try
            {
                Tools.Phase(st, "Analisi del file: " + Path.GetFileName(req.Source));
                if (!File.Exists(req.Source)) { R.Status = "Bloccato"; R.Reasons.Add("Il file sorgente non esiste: " + req.Source); return R; }
                if (string.IsNullOrEmpty(req.Destination)) { R.Status = "Bloccato"; R.Reasons.Add("Destinazione non impostata."); return R; }
                dest = PathUtil.Full(req.Destination); R.Destination = dest;
                MediaInfo mi = Probe(req.Source, work);
                ConvPlan plan = Plan(mi, req.Preset);
                R.PlanText = plan.Text();
                Tools.Log(st, Describe(mi).TrimEnd());
                List<string> block = new List<string>(plan.Blockers);
                if (!Directory.Exists(dest)) block.Add("La destinazione non esiste: " + dest);
                else if (PathUtil.IsReparse(dest)) block.Add("La destinazione e' un reparse point/junction: non usata.");
                else if (!PathUtil.CanWrite(dest)) block.Add("La destinazione non e' scrivibile: " + dest);
                if (block.Count == 0)
                {
                    long free = freeOverride >= 0 ? freeOverride : Disk.FreeBytes(dest);
                    long need = plan.EstimatedBytes + s.SpaceMarginBytes;
                    if (free >= 0 && free < need) block.Add("Spazio insufficiente: servono circa " + PathUtil.Bytes(need) + ", disponibili " + PathUtil.Bytes(free) + ".");
                    string fsn = Disk.FileSystemName(dest);
                    if (plan.EstimatedBytes > 0xFFFFFFFFL && fsn.StartsWith("FAT", StringComparison.OrdinalIgnoreCase)) block.Add("La destinazione e' su " + fsn + " (massimo 4 GB per file).");
                }
                if (block.Count > 0) { R.Status = "Bloccato"; R.Reasons.AddRange(block.Distinct()); return R; }
                if (plan.NeedsConsent && !req.AcceptExclusions)
                {
                    R.Status = "Da confermare";
                    R.Reasons.Add("Alcuni dati non verrebbero trasferiti: nessun file creato senza conferma esplicita.");
                    R.Reasons.AddRange(plan.Exclusions);
                    return R;
                }
                if (plan.NeedsConsent) R.Warnings.Add("Esclusioni confermate esplicitamente: " + string.Join(" | ", plan.Exclusions.ToArray()));

                tempDir = Path.Combine(dest, ".brs-tmp-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(tempDir);
                R.TempDir = tempDir;
                string outFile = Path.Combine(tempDir, "conversione" + plan.Extension);
                if (req.TestCancelAtPercent >= 0 && st != null)
                {
                    double at = req.TestCancelAtPercent;
                    JobState js = st;
                    System.Threading.Thread watch = new System.Threading.Thread(() => { while (!work.IsCancelled && js.Progress < at) System.Threading.Thread.Sleep(5); work.Cancel(); }) { IsBackground = true };
                    watch.Start();
                }
                if (req.Preset == ConvPreset.Mp4Compat) Transcode.Run(plan, outFile, tempDir, R, work, st);
                else if (req.Preset == ConvPreset.CopyMp4) CopyToMp4(plan, outFile, R, work, st);
                else CopyToMkv(plan, outFile, R, work, st);
                if (work.IsCancelled) throw new OperationCancelled();
                R.Status = Verify.Overall(R.Checks);
                if (R.Status == "Verificato" && req.DecodeCheckSeconds != 0)
                {
                    Tools.Phase(st, "Prova di decodifica con Windows Media Foundation");
                    string dc = MfCheck.Decode(outFile, req.DecodeCheckSeconds, work);
                    R.DecodeCheck = dc;
                    Tools.Log(st, "Decodifica: " + dc);
                    if (req.Preset == ConvPreset.Mp4Compat && !dc.StartsWith("OK")) { R.Status = "Non conforme"; R.Reasons.Add("Il file prodotto non e' stato decodificato da Media Foundation: " + dc); }
                    else if (!dc.StartsWith("OK")) R.Warnings.Add("Prova di decodifica: " + dc);
                }
                if (work.IsCancelled) throw new OperationCancelled();
                if (R.Status == "Verificato")
                {
                    Tools.Phase(st, "Pubblicazione atomica");
                    string baseName = PathUtil.SafeFileName(string.IsNullOrEmpty(req.OutputName) ? DefaultName(req.Source, req.Preset) : req.OutputName);
                    R.FinalPath = Jobs.Publish(outFile, dest, baseName, plan.Extension);
                    R.Published = true;
                    R.OutputBytes = new FileInfo(R.FinalPath).Length;
                    Tools.Log(st, "Pubblicato: " + R.FinalPath);
                }
                else
                {
                    R.Reasons.Add("Esito " + R.Status + ": nessun file pubblicato.");
                    foreach (Check k in R.Checks) if (k.Status != CheckStatus.OK) R.Reasons.Add(k.Area + " - " + k.Item + ": atteso '" + k.Expected + "', trovato '" + k.Actual + "'");
                }
            }
            catch (OperationCancelled) { R.Status = "Annullato"; R.Reasons.Add("Operazione annullata: nessun file pubblicato, temporanei rimossi."); }
            catch (Exception ex)
            {
                R.Status = "Errore";
                R.Reasons.Add("Errore: " + PathUtil.DescribeIo(ex));
                Tools.Log(st, "ERRORE: " + ex);
            }
            finally
            {
                if (tempDir != null)
                {
                    try { Jobs.RemoveOwnTemp(tempDir, dest); } catch (Exception ex) { R.Warnings.Add("Pulizia temporaneo non riuscita: " + ex.Message); }
                }
                R.EndedAt = DateTime.Now.ToString("s");
                try { WriteReport(s, R); } catch (Exception ex) { R.Warnings.Add("Report non scritto: " + ex.Message); }
                if (st != null) { st.Phase = "Esito: " + R.Status; st.AddLog("Esito conversione: " + R.Status); }
            }
            return R;
        }

        public static string DefaultName(string source, ConvPreset p)
        {
            string b = Path.GetFileNameWithoutExtension(source);
            return p == ConvPreset.Mp4Compat ? b + " - compatibile" : b;
        }

        static void Progress(JobState st, double from, double span, double f) { if (st != null) st.Progress = from + span * Math.Max(0, Math.Min(1, f)); }

        // ------------------------------------------------------------------ MKV/MP4/MOV -> MP4
        public static List<OutTrack> Mp4Tracks(ConvPlan plan, List<string> notes)
        {
            MediaInfo mi = plan.Info;
            bool fromMkv = mi.Container == "mkv" || mi.Container == "webm";
            List<OutTrack> outs = new List<OutTrack>();
            // origine comune (secondi) = primo istante presentato fra le tracce scelte
            double origin = double.MaxValue;
            foreach (MTrack t in plan.Selected) origin = Math.Min(origin, StartSec(t, fromMkv));
            if (origin == double.MaxValue) origin = 0;
            bool firstVideo = true, firstAudio = true;
            using (FileStream fs = PathUtil.OpenSource(mi.Path, 1 << 16))
                foreach (MTrack t in plan.Selected)
                {
                    OutTrack o = new OutTrack { Src = t, SrcPath = mi.Path, Kind = t.Kind, Codec = t.Codec, Lang = t.Lang, Name = t.Name, Forced = t.Forced };
                    o.Width = t.Width; o.Height = t.Height; o.Channels = t.Channels; o.SampleRate = t.SampleRate; o.Color = t.Color; o.DoviBox = t.DoviBox; o.DoviRecord = t.DoviRecord;
                    o.Prefix = fromMkv ? t.StripHeader : null;
                    o.AlternateGroup = t.Kind == "audio" ? 1 : t.Kind == "subtitle" ? 2 : 0;
                    o.Enabled = t.Kind == "video" ? firstVideo : t.Kind == "audio" ? firstAudio : false;
                    if (t.Kind == "subtitle" && t.Default) o.Enabled = true;
                    if (t.Kind == "video") firstVideo = false; if (t.Kind == "audio") firstAudio = false;
                    if (fromMkv)
                    {
                        o.Matrix = null;
                        if (t.Kind == "video" && t.DisplayWidth > 0 && t.DisplayHeight > 0 && t.Width > 0 && t.Height > 0)
                        {
                            long n = (long)t.DisplayWidth * t.Height, d = (long)t.DisplayHeight * t.Width, g = Gcd(n, d);
                            if (g > 0) { o.ParNum = (int)(n / g); o.ParDen = (int)(d / g); }
                            o.DisplayWidth = t.Width * o.ParNum / Math.Max(1, o.ParDen); o.DisplayHeight = t.Height;
                        }
                        FromMkvTiming(o, t, origin, fs, notes);
                    }
                    else
                    {
                        o.Matrix = t.Matrix; o.ParNum = t.ParNum; o.ParDen = t.ParDen; o.DisplayWidth = t.DisplayWidth; o.DisplayHeight = t.DisplayHeight;
                        o.Timescale = t.Timescale;
                        if (t.Codec == "tx3g")
                            foreach (MSample sm in t.Samples) o.Samples.Add(new OSample { Dts = sm.Dts, Cto = sm.Cto, Dur = sm.Dur, Key = sm.Key, SrcPos = sm.Pos, SrcSize = sm.Size });
                        else
                            foreach (MSample sm in t.Samples) o.Samples.Add(new OSample { Dts = sm.Dts, Cto = sm.Cto, Dur = sm.Dur, Key = sm.Key, SrcPos = sm.Pos, SrcSize = sm.Size });
                        o.RawEdits = t.Edits.Select(e => new[] { (long)Math.Round(e[0] * (double)Mp4Out.MovieTimescale / t.MovieTimescale), e[1], e[2] }).ToList();
                    }
                    // voce del campione e configurazione
                    switch (t.Codec)
                    {
                        case "avc": o.SampleEntry = fromMkv ? "avc1" : (t.CodecTag == "avc3" ? "avc3" : "avc1"); o.Config = t.Config; break;
                        case "hevc":
                            o.SampleEntry = fromMkv ? (t.DoviProfile == 5 ? "dvh1" : "hvc1") : (new[] { "hvc1", "hev1", "dvh1", "dvhe" }.Contains(t.CodecTag) ? t.CodecTag : "hvc1");
                            o.Config = t.Config; break;
                        case "aac": o.SampleEntry = "mp4a"; o.Config = t.Config; break;
                        case "mp3": o.SampleEntry = "mp4a"; break;
                        case "ac3":
                        case "eac3":
                            o.SampleEntry = t.Codec == "ac3" ? "ac-3" : "ec-3";
                            if (!fromMkv && t.Config != null) o.Config = t.Config;
                            else
                            {
                                string err, note;
                                if (t.Codec == "ac3") o.Config = Mp4Out.Dac3(ReadAt(fs, t.Samples[0].Pos, t.Samples[0].Size, t.StripHeader), out err);
                                else
                                {
                                    List<byte[]> fr = new List<byte[]>();
                                    for (int i = 0; i < Math.Min(4, t.Samples.Count); i++) fr.Add(ReadAt(fs, t.Samples[i].Pos, t.Samples[i].Size, t.StripHeader));
                                    o.Config = Mp4Out.Dec3(fr, out err, out note);
                                    if (note.Length > 0) notes.Add("Traccia #" + t.Id + ": " + note);
                                }
                                if (o.Config == null) throw new InvalidDataException("Traccia #" + t.Id + ": " + err);
                            }
                            break;
                        case "text": case "tx3g": o.SampleEntry = "tx3g"; o.Codec = "tx3g"; break;
                        default: throw new InvalidOperationException("codec non previsto " + t.Codec);
                    }
                    if (o.Samples.Count == 0) throw new InvalidDataException("Traccia #" + t.Id + ": nessun campione pianificato");
                    outs.Add(o);
                }
            return outs;
        }

        static long Gcd(long a, long b) { while (b != 0) { long t = a % b; a = b; b = t; } return Math.Abs(a); }

        static double StartSec(MTrack t, bool fromMkv)
        {
            if (t.Samples.Count == 0) return double.MaxValue;
            long min = t.Samples.Min(x => x.Pts);
            return min / (double)t.Timescale;
        }

        static int AudioFrameSamples(MTrack t, FileStream fs)
        {
            if (t.Codec == "aac") return t.Config != null && t.Config.Length >= 2 && (t.Config[1] & 0x04) != 0 ? 960 : 1024;
            if (t.Codec == "ac3") return 1536;
            if (t.Codec == "eac3") { byte[] f = ReadAt(fs, t.Samples[0].Pos, Math.Min(t.Samples[0].Size, 16), t.StripHeader); int r, c, n; Ac3Info.Params(f, 0, out r, out c, out n); return n; }
            if (t.Codec == "mp3") { byte[] f = ReadAt(fs, t.Samples[0].Pos, Math.Min(t.Samples[0].Size, 4), t.StripHeader); return f.Length >= 2 && ((f[1] >> 3) & 3) == 3 ? 1152 : 576; }
            return 0;
        }

        // Tempi Matroska (tick della sorgente, solo PTS) -> tempi MP4 (DTS + offset di composizione).
        static void FromMkvTiming(OutTrack o, MTrack t, double origin, FileStream fs, List<string> notes)
        {
            long src = t.Timescale;
            int n = t.Samples.Count;
            if (t.Kind == "video")
            {
                long ts = 360000 % src == 0 ? 360000 : src;
                o.Timescale = ts;
                long k = ts / src;
                long[] pts = t.Samples.Select(x => x.Pts * k).ToArray();
                long fd = 0;
                if (t.DefaultDurationNs > 0)
                {
                    double fdT = t.DefaultDurationNs * (double)ts / 1e9;
                    if (Math.Abs(fdT - Math.Round(fdT)) < 0.01) fd = (long)Math.Round(fdT);
                }
                if (fd > 0)
                {
                    long p0 = pts.Min(); long[] sn = new long[n]; bool ok = true;
                    for (int i = 0; i < n && ok; i++)
                    {
                        long idx = (long)Math.Round((pts[i] - p0) / (double)fd);
                        sn[i] = p0 + idx * fd;
                        if (Math.Abs(sn[i] - pts[i]) > k) ok = false;
                    }
                    if (ok && sn.Distinct().Count() == n) { pts = sn; notes.Add("Traccia #" + t.Id + ": tempi video riallineati alla cadenza nominale (" + (ts / (double)fd).ToString("0.###", CultureInfo.InvariantCulture) + " fps, scarto massimo 1 tick)"); }
                    else if (fd > 0) notes.Add("Traccia #" + t.Id + ": tempi video non regolari, copiati al millisecondo");
                }
                long[] sorted = (long[])pts.Clone(); Array.Sort(sorted);
                long delay = 0; for (int i = 0; i < n; i++) delay = Math.Max(delay, sorted[i] - pts[i]);
                long dts0 = sorted[0] - delay;
                for (int i = 0; i < n; i++)
                {
                    long dts = sorted[i] - delay - dts0;
                    long dur = i + 1 < n ? sorted[i + 1] - sorted[i] : (fd > 0 ? fd : (n > 1 ? sorted[n - 1] - sorted[n - 2] : k));
                    if (dur <= 0) throw new InvalidDataException("Traccia #" + t.Id + ": frame video con tempi duplicati");
                    MSample sm = t.Samples[i];
                    o.Samples.Add(new OSample { Dts = dts, Cto = pts[i] - dts0 - dts, Dur = dur, Key = sm.Key, SrcPos = sm.Pos, SrcSize = sm.Size });
                }
                o.MediaTime = sorted[0] - dts0;   // = delay
                o.EmptyEditMovie = (long)Math.Round((sorted[0] / (double)ts - origin) * Mp4Out.MovieTimescale);
                if (fd > 0) o.DefaultDurationNs = t.DefaultDurationNs;
                return;
            }
            if (t.Kind == "audio")
            {
                long ts = t.SampleRate > 0 ? t.SampleRate : src;
                o.Timescale = ts;
                int spf = AudioFrameSamples(t, fs);
                double first = t.Samples[0].Pts / (double)src;
                bool contiguous = spf > 0;
                double maxDrift = 0;
                if (contiguous)
                    for (int i = 0; i < n; i++)
                    {
                        double exp = first + i * spf / (double)ts, got = t.Samples[i].Pts / (double)src;
                        maxDrift = Math.Max(maxDrift, Math.Abs(exp - got));
                    }
                if (contiguous && maxDrift > 1.5 * spf / ts) { contiguous = false; notes.Add("Traccia #" + t.Id + ": interruzioni nei tempi audio (scarto " + (maxDrift * 1000).ToString("0") + " ms): durate ricavate dai tempi"); }
                long dts = 0;
                for (int i = 0; i < n; i++)
                {
                    MSample sm = t.Samples[i];
                    long dur;
                    if (contiguous) dur = spf;
                    else dur = i + 1 < n ? (long)Math.Round(t.Samples[i + 1].Pts * (double)ts / src) - (long)Math.Round(sm.Pts * (double)ts / src) : (spf > 0 ? spf : (long)Math.Round(sm.Dur * (double)ts / src));
                    if (dur < 0) throw new InvalidDataException("Traccia #" + t.Id + ": tempi audio decrescenti");
                    o.Samples.Add(new OSample { Dts = dts, Cto = 0, Dur = dur, Key = true, SrcPos = sm.Pos, SrcSize = sm.Size });
                    dts += dur;
                }
                o.EmptyEditMovie = (long)Math.Round((first - origin) * Mp4Out.MovieTimescale);
                return;
            }
            // sottotitoli di testo -> tx3g: campioni contigui (vuoti nelle pause) a partire dall'origine comune
            o.Timescale = 1000;
            long cur = 0;
            List<KeyValuePair<long, long>> ev = new List<KeyValuePair<long, long>>();
            List<byte[]> texts = new List<byte[]>();
            int shortened = 0;
            for (int i = 0; i < n; i++)
            {
                MSample sm = t.Samples[i];
                long st = (long)Math.Round((sm.Pts / (double)src - origin) * 1000), du = (long)Math.Round(sm.Dur * 1000.0 / src);
                if (du <= 0) du = 1;
                string txt = CleanSrt(Encoding.UTF8.GetString(ReadAt(fs, sm.Pos, sm.Size, t.StripHeader))).TrimEnd('\n', '\0');
                if (st < cur) { st = cur; shortened++; }
                if (st > cur) { o.Samples.Add(new OSample { Dts = cur, Dur = st - cur, Key = true, Inline = Mp4Out.TextSample("") }); }
                long en = st + du;
                if (i + 1 < n) { long nx = (long)Math.Round((t.Samples[i + 1].Pts / (double)src - origin) * 1000); if (en > nx && nx > st) { en = nx; shortened++; } }
                if (en <= st) en = st + 1;
                o.Samples.Add(new OSample { Dts = st, Dur = en - st, Key = true, Inline = Mp4Out.TextSample(txt) });
                cur = en;
            }
            if (shortened > 0) notes.Add("Traccia #" + t.Id + ": " + shortened + " sottotitoli sovrapposti accorciati per il formato MP4");
        }

        static void CopyToMp4(ConvPlan plan, string outFile, ConvResult R, CancelFlag c, JobState st)
        {
            List<string> notes = new List<string>();
            Tools.Phase(st, "Preparazione delle tabelle MP4", 2);
            List<OutTrack> outs = Mp4Tracks(plan, notes);
            R.Warnings.AddRange(notes);
            Tools.Phase(st, "Copia dei campioni nel nuovo MP4 (senza ricodifica)", 5);
            Mp4Out.Write(outFile, outs, plan.Chapters, c, f => Progress(st, 5, 75, f));
            foreach (OutTrack o in outs) R.TrackSummary.Add("Traccia " + o.OutId + ": " + o.SampleEntry + " " + MTrack.KindIt(o.Kind) + " [" + o.Lang + "] dalla traccia sorgente #" + o.Src.Id + ", " + o.Samples.Count + " campioni");
            Tools.Phase(st, "Rilettura e verifica dell'MP4", 80);
            R.Checks.AddRange(VerifyMp4(outFile, outs, plan.Chapters, c, st, 80, 15));
        }

        // Rilegge l'MP4 con IsoReader (lettore indipendente dal writer) e confronta tempi, dimensioni e impronte.
        public static List<Check> VerifyMp4(string file, List<OutTrack> outs, List<MChapter> chapters, CancelFlag c, JobState st, double from, double span)
        {
            List<Check> k = new List<Check>();
            MediaInfo mi;
            try { mi = IsoReader.Read(file); }
            catch (Exception ex) { k.Add(new Check("File", "Struttura MP4", "leggibile", "errore: " + ex.Message, CheckStatus.NonConforme)); return k; }
            k.Add(new Check("File", "Struttura MP4", "leggibile, non frammentato", mi.Fragmented ? "frammentato" : "leggibile", mi.Fragmented ? CheckStatus.NonConforme : CheckStatus.OK));
            using (FileStream fs = PathUtil.OpenSource(file, 1 << 16))
            {
                List<IsoReader.TopBox> top = IsoReader.TopLevel(fs);
                int im = top.FindIndex(b => b.Type == "moov"), id = top.FindIndex(b => b.Type == "mdat");
                k.Add(new Check("File", "moov prima di mdat (avvio rapido)", "si'", im >= 0 && id >= 0 && im < id ? "si'" : "no", im >= 0 && id >= 0 && im < id ? CheckStatus.OK : CheckStatus.NonConforme));
            }
            int done = 0;
            foreach (OutTrack o in outs)
            {
                string area = "Traccia " + o.OutId + " (" + o.SampleEntry + ")";
                MTrack t = mi.Track(o.OutId);
                if (t == null) { k.Add(new Check(area, "Presenza", "presente", "assente", CheckStatus.NonConforme)); continue; }
                k.Add(new Check(area, "Voce del campione", o.SampleEntry, t.CodecTag, t.CodecTag == o.SampleEntry ? CheckStatus.OK : CheckStatus.NonConforme));
                k.Add(new Check(area, "Numero di campioni", o.Samples.Count.ToString(), t.Samples.Count.ToString(), t.Samples.Count == o.Samples.Count ? CheckStatus.OK : CheckStatus.NonConforme));
                k.Add(new Check(area, "Lingua", Lang.Valid3(o.Lang) ? o.Lang : "und", t.Lang, (Lang.Valid3(o.Lang) ? o.Lang : "und") == t.Lang ? CheckStatus.OK : CheckStatus.NonConforme));
                if (o.Config != null && (o.Kind == "video" || o.Codec == "aac" || o.Codec == "ac3" || o.Codec == "eac3"))
                    k.Add(new Check(area, "Configurazione del decoder", Hex.Of(Sha(o.Config)).Substring(0, 16), t.Config == null ? "assente" : Hex.Of(Sha(t.Config)).Substring(0, 16), t.Config != null && t.Config.SequenceEqual(o.Config) ? CheckStatus.OK : CheckStatus.NonConforme));
                if (o.Kind == "video")
                {
                    int[] m = o.Matrix ?? Rot.ToMatrix(0, 0, 0);
                    k.Add(new Check(area, "Matrice di visualizzazione (rotazione)", string.Join(",", m), string.Join(",", t.Matrix ?? new int[0]), t.Matrix != null && t.Matrix.SequenceEqual(m) ? CheckStatus.OK : CheckStatus.NonConforme));
                    string ec = o.Color.Describe(), ac = t.Color.Describe();
                    k.Add(new Check(area, "Colore / HDR statico", ec, ac, ec == ac ? CheckStatus.OK : CheckStatus.NonConforme));
                    if (o.DoviBox.Length > 0) k.Add(new Check(area, "Configurazione Dolby Vision (" + o.DoviBox + ")", Hex.Of(o.DoviRecord), t.DoviRecord == null ? "assente" : Hex.Of(t.DoviRecord), t.DoviRecord != null && t.DoviRecord.SequenceEqual(o.DoviRecord) ? CheckStatus.OK : CheckStatus.NonConforme, "copiata, non certificata"));
                }
                bool timesOk = t.Samples.Count == o.Samples.Count, sizesOk = timesOk;
                int firstBad = -1;
                for (int i = 0; i < Math.Min(t.Samples.Count, o.Samples.Count); i++)
                {
                    MSample a = t.Samples[i]; OSample e = o.Samples[i];
                    if (a.Dts != e.Dts || a.Cto != e.Cto || a.Dur != e.Dur || a.Key != e.Key) { if (timesOk) firstBad = i; timesOk = false; }
                    if (a.Size != e.OutSize(o.Prefix)) sizesOk = false;
                }
                k.Add(new Check(area, "Tempi (DTS, offset di composizione, durata, keyframe)", "identici al piano", timesOk ? "identici" : "diversi dal campione " + firstBad, timesOk ? CheckStatus.OK : CheckStatus.NonConforme));
                k.Add(new Check(area, "Dimensioni dei campioni", "identiche", sizesOk ? "identiche" : "diverse", sizesOk ? CheckStatus.OK : CheckStatus.NonConforme));
                UnitHash h = new UnitHash();
                using (FileStream fs = PathUtil.OpenSource(file, 1 << 20))
                    foreach (MSample a in t.Samples)
                    {
                        if (c != null && c.IsCancelled) throw new OperationCancelled();
                        byte[] d = ReadAt(fs, a.Pos, a.Size); h.Add(d, 0, d.Length);
                    }
                string exp = o.Hash.Finish(), got = h.Finish();
                k.Add(new Check(area, "Impronta SHA-256 dei campioni", exp.Substring(0, 16), got.Substring(0, 16), exp == got ? CheckStatus.OK : CheckStatus.NonConforme, o.Src != null ? "dati letti dalla sorgente (traccia #" + o.Src.Id + ") e riletti dal file prodotto" : ""));
                done++;
                if (st != null) st.Progress = from + span * done / Math.Max(1, outs.Count);
            }
            if (chapters != null && chapters.Count > 0)
            {
                string e = string.Join(" | ", chapters.OrderBy(x => x.StartNs).Select((x, i) => (x.StartNs / 1000000) + "ms " + (x.Name.Length > 0 ? x.Name : "Capitolo " + (i + 1).ToString("00"))).ToArray());
                string a = string.Join(" | ", mi.Chapters.Select(x => (x.StartNs / 1000000) + "ms " + x.Name).ToArray());
                k.Add(new Check("Capitoli", "Tempi e nomi", e, a, e == a ? CheckStatus.OK : CheckStatus.NonConforme));
            }
            return k;
        }

        static byte[] Sha(byte[] b) { using (System.Security.Cryptography.SHA256 s = System.Security.Cryptography.SHA256.Create()) return s.ComputeHash(b); }

        // ------------------------------------------------------------------ MP4/MOV/WebM/MKV -> MKV
        class MkvPlanTrack
        {
            public MTrack Src; public int Number; public MkvTrackHeader Hdr; public byte[] Raw; public bool Group, Text;
            public List<long> TsMs = new List<long>(); public List<long> DurMs = new List<long>();
            public UnitHash Hash = new UnitHash(); public List<int> Keep = new List<int>();   // indici dei campioni scritti
        }

        static void CopyToMkv(ConvPlan plan, string outFile, ConvResult R, CancelFlag c, JobState st)
        {
            MediaInfo mi = plan.Info;
            bool fromMkv = mi.Container == "mkv" || mi.Container == "webm";
            Tools.Phase(st, "Preparazione delle tracce MKV", 2);
            List<MkvPlanTrack> pts = new List<MkvPlanTrack>();
            int num = 1;
            bool fv = true, fa = true;
            foreach (MTrack t in plan.Selected)
            {
                MkvPlanTrack p = new MkvPlanTrack { Src = t };
                if (fromMkv) { p.Number = t.Id; p.Raw = t.RawMkvEntry; p.Group = t.Kind == "subtitle"; }
                else
                {
                    p.Number = num++;
                    MkvTrackHeader h = new MkvTrackHeader { Number = p.Number, Type = t.Kind == "video" ? 1 : t.Kind == "audio" ? 2 : 17, Lang = t.Lang, Name = t.Name };
                    h.Default = t.Kind == "video" ? fv : t.Kind == "audio" ? fa : false;
                    if (t.Kind == "video") fv = false; if (t.Kind == "audio") fa = false;
                    switch (t.Codec)
                    {
                        case "avc": h.CodecId = MkvIds.Avc; h.CodecPrivate = t.Config; break;
                        case "hevc": h.CodecId = MkvIds.Hevc; h.CodecPrivate = t.Config; break;
                        case "aac": h.CodecId = "A_AAC"; h.CodecPrivate = t.Config; break;
                        case "ac3": h.CodecId = MkvIds.Ac3; break;
                        case "eac3": h.CodecId = MkvIds.Eac3; break;
                        case "mp3": h.CodecId = "A_MPEG/L3"; break;
                        case "tx3g": h.CodecId = "S_TEXT/UTF8"; p.Group = true; p.Text = true; break;
                    }
                    if (t.Kind == "video")
                    {
                        h.Width = t.Width; h.Height = t.Height;
                        if (t.ParNum > 0 && t.ParDen > 0 && t.ParNum != t.ParDen) { h.DisplayWidth = (int)Math.Round(t.Width * (double)t.ParNum / t.ParDen); h.DisplayHeight = t.Height; }
                        MColor col = t.Color;
                        h.Matrix = col.Matrix; h.Transfer = col.Transfer; h.Primaries = col.Primaries; h.Range = col.Range; h.MaxCll = col.MaxCll; h.MaxFall = col.MaxFall;
                        if (col.Mastering != null)
                        {
                            double[] x = col.Mastering; Mastering m = new Mastering();
                            m.Gx[2] = (int)Math.Round(x[0] / 0.00002); m.Gy[2] = (int)Math.Round(x[1] / 0.00002);
                            m.Gx[0] = (int)Math.Round(x[2] / 0.00002); m.Gy[0] = (int)Math.Round(x[3] / 0.00002);
                            m.Gx[1] = (int)Math.Round(x[4] / 0.00002); m.Gy[1] = (int)Math.Round(x[5] / 0.00002);
                            m.Wx = (int)Math.Round(x[6] / 0.00002); m.Wy = (int)Math.Round(x[7] / 0.00002);
                            m.MaxLum = (long)Math.Round(x[8] / 0.0001); m.MinLum = (long)Math.Round(x[9] / 0.0001);
                            h.Mastering = m;
                        }
                        if (t.DoviBox.Length > 0) { h.DoviRecord = t.DoviRecord; h.DoviType = t.DoviBox == "dvcC" ? MkvIds.DvcC : MkvIds.DvvC; }
                        long d0 = t.Samples[0].Dur; if (t.Samples.All(x => x.Dur == d0) && d0 > 0) h.DefaultDurationNs = (ulong)Math.Round(d0 * 1e9 / t.Timescale);
                    }
                    else if (t.Kind == "audio") { h.SampleRate = t.SampleRate; h.Channels = t.Channels; }
                    p.Hdr = h;
                }
                pts.Add(p);
            }
            // tempi in ms sulla timeline comune; per MP4 si applica l'edit list semplice
            List<double[]> all = new List<double[]>();   // {dts_sec, indice traccia, indice campione}
            using (FileStream fs = PathUtil.OpenSource(mi.Path, 1 << 16))
                for (int ti = 0; ti < pts.Count; ti++)
                {
                    MkvPlanTrack p = pts[ti]; MTrack t = p.Src;
                    double offset = 0; long mediaStart = 0;
                    if (!fromMkv && t.Edits.Count > 0)
                    {
                        int i = 0;
                        if (t.Edits[0][1] == -1) { offset = t.Edits[0][0] / (double)t.MovieTimescale; i = 1; }
                        if (i < t.Edits.Count) mediaStart = t.Edits[i][1];
                    }
                    for (int i = 0; i < t.Samples.Count; i++)
                    {
                        MSample sm = t.Samples[i];
                        if (p.Text)
                        {
                            byte[] d = ReadAt(fs, sm.Pos, sm.Size);
                            int len = d.Length >= 2 ? BE.U16(d, 0) : 0;
                            if (len == 0) continue;   // campione vuoto = pausa
                        }
                        double ptsSec = (sm.Pts - mediaStart) / (double)t.Timescale + offset;
                        p.TsMs.Add((long)Math.Round(ptsSec * 1000));
                        p.DurMs.Add((long)Math.Round(sm.Dur * 1000.0 / t.Timescale));
                        p.Keep.Add(i);
                        all.Add(new double[] { (sm.Dts - mediaStart) / (double)t.Timescale + offset, ti, p.Keep.Count - 1 });
                    }
                }
            long minTs = pts.Where(x => x.TsMs.Count > 0).Select(x => x.TsMs.Min()).DefaultIfEmpty(0).Min();
            if (minTs < 0)
            {
                foreach (MkvPlanTrack p in pts) for (int i = 0; i < p.TsMs.Count; i++) p.TsMs[i] -= minTs;
                R.Warnings.Add("Inizio della timeline spostato di " + (-minTs) + " ms per evitare tempi negativi (sincronia fra le tracce invariata).");
            }
            all.Sort((a, b) => a[0] != b[0] ? a[0].CompareTo(b[0]) : a[1].CompareTo(b[1]));
            Tools.Phase(st, "Copia dei frame nel nuovo MKV (senza ricodifica)", 5);
            long totalBytes = pts.Sum(p => p.Keep.Sum(i => (long)p.Src.Samples[i].Size)), doneBytes = 0, lastRep = 0;
            using (MkvWriter w = new MkvWriter(outFile))
            using (FileStream fs = PathUtil.OpenSource(mi.Path, 1 << 20))
            {
                MkvPlanTrack v = pts.FirstOrDefault(x => x.Src.Kind == "video");
                w.VideoTrack = v != null ? v.Number : -1;
                if (plan.Chapters.Count > 0) { w.ChapterNames = plan.Chapters.Select(x => x.Name).ToList(); string cl = plan.Chapters.Select(x => x.Lang).FirstOrDefault(x => Lang.Valid3(x)); w.ChapterLang = cl ?? "und"; }
                foreach (MkvPlanTrack p in pts) if (p.Hdr != null) p.Hdr.Uid = w.NewUid();
                w.Begin(mi.Title, pts.Where(x => x.Hdr != null).Select(x => x.Hdr).ToList(), plan.Chapters.Select(x => (x.StartNs - Math.Min(0, minTs) * 1000000) / 1e9).ToList(), fromMkv ? pts.Select(x => x.Raw).ToList() : null);
                foreach (double[] e in all)
                {
                    if (c.IsCancelled) throw new OperationCancelled();
                    MkvPlanTrack p = pts[(int)e[1]]; int k = (int)e[2];
                    MSample sm = p.Src.Samples[p.Keep[k]];
                    byte[] data = ReadAt(fs, sm.Pos, sm.Size);
                    if (p.Text) { int len = BE.U16(data, 0); data = Encoding.UTF8.GetBytes(IsoReader.DecodeText(data, 2, Math.Min(len, data.Length - 2))); }
                    p.Hash.Add(data, 0, data.Length);
                    if (p.Group) w.WriteGroup(p.Number, p.TsMs[k], data, p.DurMs[k]);
                    else w.Write(p.Number, p.TsMs[k], sm.Key, data, p.DurMs[k]);
                    doneBytes += sm.Size;
                    if (doneBytes - lastRep > (8 << 20)) { lastRep = doneBytes; Progress(st, 5, 75, doneBytes / (double)Math.Max(1, totalBytes)); }
                }
                double durMs = pts.Where(x => x.TsMs.Count > 0).Select(x => (double)(x.TsMs.Max() + x.DurMs[x.TsMs.IndexOf(x.TsMs.Max())])).DefaultIfEmpty(0).Max();
                w.Finish(durMs);
            }
            foreach (MkvPlanTrack p in pts) R.TrackSummary.Add("Traccia " + p.Number + ": " + (p.Hdr != null ? p.Hdr.CodecId : p.Src.CodecTag) + " " + MTrack.KindIt(p.Src.Kind) + " [" + p.Src.Lang + "] dalla traccia sorgente #" + p.Src.Id + ", " + p.Keep.Count + " frame");
            Tools.Phase(st, "Rilettura e verifica dell'MKV", 80);
            // verifica con il lettore tollerante (codice separato dal writer)
            MediaInfo o;
            try { o = MkvIn.Read(outFile, c); }
            catch (OperationCancelled) { throw; }
            catch (Exception ex) { R.Checks.Add(new Check("File", "Struttura MKV", "leggibile", "errore: " + ex.Message, CheckStatus.NonConforme)); return; }
            R.Checks.Add(new Check("File", "Struttura MKV", "leggibile, nessun blocco", o.Blockers.Count == 0 ? "leggibile" : string.Join("; ", o.Blockers.ToArray()), o.Blockers.Count == 0 ? CheckStatus.OK : CheckStatus.NonConforme));
            using (FileStream fs = PathUtil.OpenSource(outFile, 1 << 20))
                foreach (MkvPlanTrack p in pts)
                {
                    if (c.IsCancelled) throw new OperationCancelled();
                    string area = "Traccia " + p.Number + " (" + (p.Hdr != null ? p.Hdr.CodecId : p.Src.CodecTag) + ")";
                    MTrack t = o.Track(p.Number);
                    if (t == null) { R.Checks.Add(new Check(area, "Presenza", "presente", "assente", CheckStatus.NonConforme)); continue; }
                    R.Checks.Add(new Check(area, "Numero di frame", p.Keep.Count.ToString(), t.Samples.Count.ToString(), t.Samples.Count == p.Keep.Count ? CheckStatus.OK : CheckStatus.NonConforme));
                    string expLang = fromMkv ? p.Src.Lang : (Lang.Valid3(p.Src.Lang) ? p.Src.Lang : "und");
                    R.Checks.Add(new Check(area, "Lingua", expLang, t.Lang, t.Lang == expLang ? CheckStatus.OK : CheckStatus.NonConforme));
                    if (p.Hdr != null && p.Hdr.CodecPrivate != null) R.Checks.Add(new Check(area, "CodecPrivate", Hex.Of(Sha(p.Hdr.CodecPrivate)).Substring(0, 16), t.Config == null ? "assente" : Hex.Of(Sha(t.Config)).Substring(0, 16), t.Config != null && t.Config.SequenceEqual(p.Hdr.CodecPrivate) ? CheckStatus.OK : CheckStatus.NonConforme));
                    if (p.Raw != null) R.Checks.Add(new Check(area, "Intestazione della traccia copiata", "identica alla sorgente", t.RawMkvEntry != null && t.RawMkvEntry.SequenceEqual(p.Raw) ? "identica" : "diversa", t.RawMkvEntry != null && t.RawMkvEntry.SequenceEqual(p.Raw) ? CheckStatus.OK : CheckStatus.NonConforme));
                    if (p.Src.Kind == "video" && p.Hdr != null)
                    {
                        string ec = p.Src.Color.Describe(), ac = t.Color.Describe();
                        R.Checks.Add(new Check(area, "Colore / HDR statico", ec, ac, Math.Abs(ColorDistance(p.Src.Color, t.Color)) < 1e-4 && ec == ac ? CheckStatus.OK : CheckStatus.NonConforme));
                        if (p.Src.DoviBox.Length > 0) R.Checks.Add(new Check(area, "Configurazione Dolby Vision", Hex.Of(p.Src.DoviRecord), t.DoviRecord == null ? "assente" : Hex.Of(t.DoviRecord), t.DoviRecord != null && t.DoviRecord.SequenceEqual(p.Src.DoviRecord) ? CheckStatus.OK : CheckStatus.NonConforme, "copiata, non certificata"));
                    }
                    bool tOk = t.Samples.Count == p.Keep.Count; int bad = -1;
                    UnitHash h = new UnitHash();
                    for (int i = 0; i < t.Samples.Count; i++)
                    {
                        MSample a = t.Samples[i];
                        if (i < p.TsMs.Count && a.Pts != p.TsMs[i]) { if (tOk) bad = i; tOk = false; }
                        byte[] d = ReadAt(fs, a.Pos, a.Size);
                        h.Add(d, 0, d.Length);
                    }
                    R.Checks.Add(new Check(area, "Tempi dei frame (ms)", "identici al piano", tOk ? "identici" : "diversi dal frame " + bad, tOk ? CheckStatus.OK : CheckStatus.NonConforme));
                    string exp = p.Hash.Finish(), got = h.Finish();
                    R.Checks.Add(new Check(area, "Impronta SHA-256 dei frame", exp.Substring(0, 16), got.Substring(0, 16), exp == got ? CheckStatus.OK : CheckStatus.NonConforme, "dati letti dalla sorgente (traccia #" + p.Src.Id + ") e riletti dal file prodotto"));
                }
            if (plan.Chapters.Count > 0)
            {
                long shift = Math.Min(0, minTs);
                string e = string.Join(" | ", plan.Chapters.Select((x, i) => ((long)Math.Round(x.StartNs / 1e6) - shift) + "ms " + (x.Name.Length > 0 ? x.Name : "Capitolo " + (i + 1).ToString("00"))).ToArray());
                string a = string.Join(" | ", o.Chapters.Select(x => (x.StartNs / 1000000) + "ms " + x.Name).ToArray());
                R.Checks.Add(new Check("Capitoli", "Tempi e nomi", e, a, e == a ? CheckStatus.OK : CheckStatus.NonConforme));
            }
        }

        static double ColorDistance(MColor a, MColor b)
        {
            if ((a.Mastering == null) != (b.Mastering == null)) return 1;
            if (a.Mastering == null) return 0;
            double d = 0; for (int i = 0; i < 10; i++) d = Math.Max(d, Math.Abs(a.Mastering[i] - b.Mastering[i]) / Math.Max(1e-9, Math.Abs(a.Mastering[i]) > 1 ? Math.Abs(a.Mastering[i]) : 1));
            return d;
        }

        // ------------------------------------------------------------------ report
        static string StatusName(CheckStatus c) { return c == CheckStatus.OK ? "OK" : c == CheckStatus.NonConforme ? "NonConforme" : "NonVerificabile"; }

        public static void WriteReport(Settings s, ConvResult R)
        {
            string dir = s.GetReportsDir();
            string stem = "conversione-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + PathUtil.SafeFileName(Path.GetFileNameWithoutExtension(R.Source));
            if (stem.Length > 120) stem = stem.Substring(0, 120);
            string b = stem + "-" + R.JobId.Substring(0, 8);
            R.ReportJson = Path.Combine(dir, b + ".json");
            R.ReportTxt = Path.Combine(dir, b + ".txt");
            Dictionary<string, object> d = new Dictionary<string, object>();
            d["Applicazione"] = "BluRay Remux Studio - Converti file video";
            d["JobId"] = R.JobId; d["Source"] = R.Source; d["Preset"] = R.Preset; d["Destination"] = R.Destination; d["Status"] = R.Status;
            d["Published"] = R.Published; d["FinalPath"] = R.FinalPath; d["OutputBytes"] = R.OutputBytes; d["DecodeCheck"] = R.DecodeCheck;
            d["Tracks"] = R.TrackSummary; d["Reasons"] = R.Reasons; d["Warnings"] = R.Warnings; d["Plan"] = R.PlanText;
            d["StartedAt"] = R.StartedAt; d["EndedAt"] = R.EndedAt;
            d["Checks"] = R.Checks.Select(k => (object)new Dictionary<string, object> { { "Area", k.Area }, { "Item", k.Item }, { "Status", StatusName(k.Status) }, { "Expected", k.Expected }, { "Actual", k.Actual }, { "Note", k.Note } }).ToList();
            UTF8Encoding enc = new UTF8Encoding(true);
            File.WriteAllText(R.ReportJson, Json.Write(d), enc);
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("BluRay Remux Studio - Converti file video - Report");
            sb.AppendLine("Data: " + R.EndedAt);
            sb.AppendLine("Sorgente: " + R.Source);
            sb.AppendLine("Preset: " + R.Preset);
            sb.AppendLine();
            sb.AppendLine("ESITO: " + R.Status);
            sb.AppendLine(R.Published ? "File pubblicato: " + R.FinalPath + " (" + R.OutputBytes + " byte)" : "Nessun file pubblicato.");
            if (R.DecodeCheck.Length > 0) sb.AppendLine("Prova di decodifica (Windows Media Foundation su questo PC): " + R.DecodeCheck);
            sb.AppendLine();
            if (R.PlanText.Length > 0) { sb.AppendLine(R.PlanText); }
            if (R.TrackSummary.Count > 0) { sb.AppendLine("Tracce scritte:"); foreach (string x in R.TrackSummary) sb.AppendLine(" - " + x); sb.AppendLine(); }
            if (R.Reasons.Count > 0) { sb.AppendLine("Motivi:"); foreach (string x in R.Reasons) sb.AppendLine(" - " + x); sb.AppendLine(); }
            if (R.Warnings.Count > 0) { sb.AppendLine("Avvisi:"); foreach (string x in R.Warnings) sb.AppendLine(" - " + x); sb.AppendLine(); }
            if (R.Checks.Count > 0)
            {
                sb.AppendLine("Controlli:");
                foreach (Check k in R.Checks)
                {
                    string tag = k.Status == CheckStatus.OK ? "[OK]              " : k.Status == CheckStatus.NonConforme ? "[NON CONFORME]    " : "[NON VERIFICABILE]";
                    sb.AppendLine(tag + " " + k.Area + " - " + k.Item + ": atteso '" + k.Expected + "', trovato '" + k.Actual + "'" + (k.Note.Length > 0 ? " (" + k.Note + ")" : ""));
                }
                sb.AppendLine();
            }
            sb.AppendLine("Verificato = file riletto da un lettore separato e confrontato con quanto pianificato e letto dalla sorgente.");
            sb.AppendLine("Non certifica la riproduzione su uno specifico televisore o telefono ne' la conformita' Dolby Vision.");
            File.WriteAllText(R.ReportTxt, sb.ToString(), enc);
        }
    }
}

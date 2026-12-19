// Modalita' "Compatibilita' Jellyfin": copia SEPARATA, creata solo su richiesta, che non sostituisce l'archivio.
// Priorita' al Direct Play senza ricodifica:
//   - video: solo il base layer HEVC 4K HDR10 copiato cosi' com'e' (per il Dolby Vision profilo 7 a doppio strato
//     l'Enhancement Layer e le RPU sono esclusi; nessuna promessa di Dolby Vision sui client);
//   - audio: le tracce scelte, copiate senza conversione (proposta: per lingua la traccia Dolby Digital/DD+ se esiste);
//   - sottotitoli PGS scelti, copiati (mai predefiniti);
//   - nessuna conversione: questa build non contiene codificatori audio/video (niente DD 5.1 aggiunto, niente MP4 H.264/AAC,
//     niente HDR -> SDR). Quando servono, il piano lo dice esplicitamente.
// Le affermazioni sui client vengono dalle fonti ufficiali elencate in Sources (consultate il 16/12/2026) e NON
// equivalgono a una prova di riproduzione: il Direct Play va provato sugli apparecchi.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Brs
{
    public static class Compat
    {

        // Preset "Massima compatibilita' TV" per i DISCHI Blu-ray (HEVC/HDR -> H.264 SDR con tone mapping): NON implementato.
        // Per singoli file video SDR esiste il preset "MP4 compatibile" della scheda "Converti file video" (Media Foundation).
        public const string TvPresetUnavailable =
            "Massima compatibilita' TV da disco Blu-ray: NON disponibile in questa sezione (non e' mostrato alcun comando che la esegua).\n" +
            "Per un disco UHD servirebbero: decodifica HEVC Main10 4K (e del solo base layer per il Dolby Vision), " +
            "tone mapping HDR10 (PQ BT.2020) -> SDR BT.709 corretto, decodifica DTS-HD MA / TrueHD con downmix stereo. " +
            "Nessuno di questi componenti e' incluso e non e' consentito scaricarli.\n" +
            "Per FILE VIDEO SDR (MKV, MP4, MOV, TS/M2TS, AVI...) usa la scheda \"Converti file video\" -> \"MP4 compatibile\": " +
            "ricodifica H.264 + AAC stereo fino a 1080p con i componenti multimediali gia' presenti in Windows (Media Foundation), " +
            "verificati all'avvio; se mancano il preset resta disattivato. Gli HDR non vengono convertiti in SDR (bloccati, mai in silenzio). " +
            "I sottotitoli PGS sono immagini: SRT solo con OCR, che non viene fatto.";
        public static readonly string[] Sources =
        {
            "[JF-CODEC] Jellyfin, Codec Support: https://jellyfin.org/docs/general/clients/codec-support/",
            "[JF-TRANS] Jellyfin, Transcoding: https://jellyfin.org/docs/general/post-install/transcoding/",
            "[JF-HWA] Jellyfin, Hardware Acceleration: https://jellyfin.org/docs/general/post-install/transcoding/hardware-acceleration/",
            "[LG26] LG webOS TV 26, Video and Audio Formats: https://webostv.developer.lge.com/develop/specifications/video-audio-260",
            "[SAM22] Samsung Smart TV, 2022 TV Video Specifications: https://developer.samsung.com/smarttv/develop/specifications/media-specifications/2022-tv-video-specifications.html",
            "[SWIFTFIN] Swiftfin, Players: https://github.com/jellyfin/Swiftfin/blob/main/Documentation/players.md",
            "[APPLE-HLS] Apple, HLS Authoring Specification: https://developer.apple.com/documentation/http-live-streaming/hls-authoring-specification-for-apple-devices",
            "[IPHONE16] Apple, iPhone 16 Technical Specifications: https://support.apple.com/en-us/121029",
            "[JF-DESKTOP] Jellyfin Desktop (ex Media Player): https://github.com/jellyfin/jellyfin-desktop",
        };

        static bool IsAc3Family(TrackPlan p) { return p.Coding == 0x81 || p.Coding == 0x84 || p.Coding == 0xA1 || (p.Coding == 0x83 && p.Role == "core"); }

        // Proposta di selezione: per ogni lingua una traccia audio, preferendo Dolby Digital / DD+ (gli unici codec
        // audio elencati da [LG26] per i file Ultra HD in MKV/MP4/TS insieme ad AAC; DTS non supportato sui TV 2022 [SAM22]);
        // se una lingua non ha AC-3/E-AC-3 si propone la traccia originale con avviso. Tutti i PGS (mai predefiniti).
        public static List<string> DefaultSelection(Title t, out string defaultAudio)
        {
            List<string> keys = new List<string>();
            defaultAudio = "";
            foreach (IGrouping<string, TrackPlan> g in t.Tracks.Where(x => x.Kind == "audio" && x.Supported).GroupBy(x => x.Lang))
            {
                TrackPlan pick = g.FirstOrDefault(IsAc3Family) ?? g.First();
                keys.Add(pick.Key);
            }
            foreach (TrackPlan p in t.Tracks.Where(x => x.Kind == "subtitle" && x.Supported)) keys.Add(p.Key);
            TrackPlan ita = t.Tracks.FirstOrDefault(x => x.Kind == "audio" && x.Lang == "ita" && keys.Contains(x.Key));
            TrackPlan def = ita ?? t.Tracks.FirstOrDefault(x => x.Kind == "audio" && x.Default && keys.Contains(x.Key)) ?? t.Tracks.FirstOrDefault(x => x.Kind == "audio" && keys.Contains(x.Key));
            if (def != null) defaultAudio = def.Key;
            return keys;
        }

        // Titolo derivato per la copia di compatibilita'. blockers: motivi per cui la copia non si puo' fare senza ricodifica.
        public static Title Build(Title t, ICollection<string> keys, string defaultAudio, List<string> blockers)
        {
            Title c = new Title
            {
                Kind = t.Kind, SourcePath = t.SourcePath, Name = t.Name, DisplayName = t.DisplayName + " (copia di compatibilita' Jellyfin)",
                MplsPath = t.MplsPath, StnSummary = t.StnSummary, Duration = t.Duration, Scanned = t.Scanned, Flags = t.Flags, EstimatedBytes = t.EstimatedBytes
            };
            c.Clips.AddRange(t.Clips); c.Chapters.AddRange(t.Chapters);
            c.Notes.AddRange(t.Notes); c.Problems.AddRange(t.Problems);
            // i blocchi dovuti SOLO alla configurazione DV non valgono per una copia senza Dolby Vision
            foreach (string b in t.Blockers) c.Blockers.Add(b);
            TrackPlan v = t.Tracks.FirstOrDefault(x => x.Kind == "video");
            if (v == null) { blockers.Add("Nessuna traccia video."); return c; }
            TrackPlan cv = v.Clone();
            if (v.Coding != 0x24) blockers.Add("Il video non e' HEVC: la copia di compatibilita' 4K HDR10 non si applica (nessuna ricodifica in questa build).");
            else if (v.Dovi.Found && v.ElPid < 0 && v.Dovi.Compat == 0)
                blockers.Add("Dolby Vision a strato singolo senza base layer compatibile (compatibilita' 0, es. profilo 5): non esiste un video base HDR10 da copiare; servirebbe una conversione con tone mapping, non disponibile.");
            else if (!(v.HasMastering || v.HasCll) || v.Width < 3840)
                blockers.Add("Il video base non risulta 4K HDR10 (servono 3840 pixel di larghezza e metadati HDR10 letti; trovati " + v.Width + " pixel, HDR10 " + ((v.HasMastering || v.HasCll) ? "si'" : "no") + "): la copia di compatibilita' non si applica, usare l'archivio.");
            if (v.ElPid >= 0)
            {
                // profilo 7 Blu-ray: EL e RPU viaggiano sul PID dell'EL; il base layer e' HDR10 (compatibilita' 6)
                cv.ElPid = -1; cv.Dovi = new DoviConfig(); cv.HasRpu = false;
                cv.Notes.Add("Dolby Vision (EL + RPU) escluso dalla copia di compatibilita'; resta nell'archivio.");
            }
            else if (v.Dovi.Found || v.HasRpu)
            {
                // strato singolo (es. profilo 8.1): le RPU sono dentro il base layer; toglierle cambierebbe il flusso copiato e non e' implementato
                blockers.Add("Dolby Vision a strato singolo (RPU dentro il base layer, es. profilo 8): la copia conterrebbe ancora il Dolby Vision e la rimozione delle RPU non e' implementata; usare l'archivio.");
            }
            c.Tracks.Add(cv);
            HashSet<string> k = new HashSet<string>(keys ?? new List<string>());
            foreach (TrackPlan p in t.Tracks.Where(x => x.Kind != "video" && !k.Contains(x.Key))) c.Excluded.Add("0x" + p.Pid.ToString("x4") + ":" + p.Role);
            foreach (TrackPlan p in t.Tracks.Where(x => x.Kind != "video"))
            {
                if (!k.Contains(p.Key)) continue;
                TrackPlan cp = p.Clone();
                if (cp.Kind == "audio") cp.Default = cp.Key == defaultAudio;
                else cp.Default = false;   // i sottotitoli non sono mai attivati per default (PGS puo' forzare l'incisione nel video)
                c.Tracks.Add(cp);
            }
            if (!c.Tracks.Any(x => x.Kind == "audio")) blockers.Add("Nessuna traccia audio scelta per la copia di compatibilita'.");
            if (defaultAudio.Length > 0 && !c.Tracks.Any(x => x.Key == defaultAudio)) blockers.Add("La traccia audio predefinita scelta non e' tra quelle copiate.");
            return c;
        }

        static string AudioNote(TrackPlan p)
        {
            if (IsAc3Family(p)) return "Dolby Digital/DD+: elencato da [LG26] per Ultra HD in MKV e da [SAM22]; supportato da Jellyfin iOS/Swiftfin e Desktop [JF-CODEC]";
            if (p.Coding == 0x83) return "TrueHD: non elencato da [LG26] ne' da [SAM22]; su TV e' probabile la conversione audio sul server (Direct Stream, video intatto [JF-TRANS]); Swiftfin MPV e Jellyfin Desktop lo leggono [SWIFTFIN][JF-DESKTOP]";
            if (p.Coding == 0x82 || p.Coding == 0x85 || p.Coding == 0x86) return "DTS/DTS-HD: Samsung dichiara 'DTS non supportato sui TV 2022' [SAM22]; LG lo elenca con la nota 'alcuni modelli potrebbero non supportarlo' e non per i file Ultra HD [LG26]; Jellyfin Web/iOS no, Swiftfin MPV e Desktop si' [JF-CODEC][SWIFTFIN]. Dove non e' supportato Jellyfin converte l'audio (Direct Stream)";
            if (p.Coding == 0x80) return "LPCM: verificare sul client";
            return "";
        }

        // Piano mostrato PRIMA dell'avvio: cosa viene copiato, escluso, aggiunto o convertito, e i limiti.
        public static string PlanText(Title src, Title c, List<string> blockers)
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("COPIA DI COMPATIBILITA' JELLYFIN (separata, non sostituisce l'archivio) - " + src.Name);
            sb.AppendLine();
            if (blockers.Count > 0) { sb.AppendLine("NON ESEGUIBILE:"); foreach (string b in blockers) sb.AppendLine(" - " + b); sb.AppendLine(); }
            sb.AppendLine("COPIATO SENZA RICODIFICA:");
            foreach (TrackPlan p in c.Tracks)
            {
                string x = " - " + p.Describe();
                if (p.Kind == "video") x += " - " + Analyzer.Features(p);
                else if (p.Channels > 0) x += " - " + p.Channels + " canali";
                if (p.Default) x += " [predefinita]";
                sb.AppendLine(x);
                if (p.Kind == "audio") sb.AppendLine("     " + AudioNote(p));
            }
            sb.AppendLine(" - capitoli: " + c.Chapters.Count);
            sb.AppendLine();
            sb.AppendLine("ESCLUSO (resta nell'archivio):");
            TrackPlan v = src.Tracks.FirstOrDefault(x => x.Kind == "video");
            if (v != null && v.ElPid >= 0) sb.AppendLine(" - Dolby Vision: Enhancement Layer PID 0x" + v.ElPid.ToString("x4") + " e RPU (" + v.Dovi.Describe() + "). Swiftfin MPV non dichiara il profilo 7 riproducibile direttamente; AVPlayer usa solo il base layer [SWIFTFIN]; i documenti LG/Samsung letti non citano il Dolby Vision [LG26][SAM22].");
            foreach (TrackPlan p in src.Tracks.Where(x => x.Kind != "video" && !c.Tracks.Any(y => y.Key == x.Key))) sb.AppendLine(" - " + p.Describe());
            sb.AppendLine();
            TrackPlan a3src = string.IsNullOrEmpty(c.Ac3SourceKey) ? null : c.Tracks.FirstOrDefault(x => x.Key == c.Ac3SourceKey);
            bool itaAc3 = src.Tracks.Any(x => x.Kind == "audio" && x.Lang == "ita" && IsAc3Family(x));
            bool ita = src.Tracks.Any(x => x.Kind == "audio" && x.Lang == "ita");
            if (a3src != null)
                sb.AppendLine("AGGIUNTO (opzione esplicita): traccia italiana Dolby Digital (AC-3) 5.1 di compatibilita', " + Ac3Option.Kbps + " kb/s, convertita CON PERDITA da " + a3src.Describe() + "; non predefinita, ultima traccia del file. Le tracce copiate restano identiche.");
            else
            {
                sb.AppendLine("AGGIUNTO: nulla.");
                if (ita && !itaAc3)
                    sb.AppendLine(" - Traccia italiana Dolby Digital 5.1: NON creata in questa copia. Sul disco l'italiano non e' in Dolby Digital (" +
                        string.Join(", ", src.Tracks.Where(x => x.Kind == "audio" && x.Lang == "ita").Select(x => x.CodingName).ToArray()) +
                        "); si puo' aggiungere con l'opzione esplicita «traccia italiana Dolby Digital 5.1 di compatibilita'» (conversione con perdita, se le librerie integrate sono presenti). Senza, sui TV che non leggono quel codec Jellyfin convertira' l'audio durante la riproduzione (Direct Stream: video non toccato [JF-TRANS]).");
            }
            sb.AppendLine();
            sb.AppendLine(a3src != null ? "CONVERTITO: solo la traccia AC-3 italiana aggiunta (audio, con perdita); nessuna ricodifica video, nessun HDR -> SDR, nessuna traccia esistente modificata." : "CONVERTITO: nulla (nessuna ricodifica audio/video, nessun HDR -> SDR).");
            sb.AppendLine(" - Variante mobile MP4 H.264/AAC: NON creata. Richiede ricodifica video e, da sorgente HDR, tone mapping corretto verso SDR; nessun codificatore e' integrato. Su iPhone Swiftfin (MPV) dichiara MKV, HEVC, HDR10 e PGS incorporati [SWIFTFIN]; dove serve, la conversione con tone mapping la fa il server Jellyfin (consigliata GPU [JF-TRANS][JF-HWA]).");
            sb.AppendLine();
            sb.AppendLine("LIMITI (da fonti ufficiali; NESSUN Direct Play e' dimostrato senza prova sugli apparecchi):");
            sb.AppendLine(" - PGS: Jellyfin li elenca solo nel contenitore MKV; i sottotitoli possono causare Direct Stream o l'incisione nel video [JF-CODEC]. Su AVPlayer i sottotitoli bitmap richiedono l'incisione dal server; con Dolby Vision su MPV anche [SWIFTFIN]. Per questo nessun sottotitolo e' predefinito.");
            sb.AppendLine(" - LG webOS (W6, 2026): MKV elencato; HEVC Main10 3840x2160@60 L5.1 fino a 60 Mbps; per Ultra HD in MKV/MP4/TS audio solo Dolby Digital, DD+, AAC; HDR10 e Dolby Vision non citati nella pagina [LG26]. Jellyfin segnala problemi noti con MKV su webOS e l'opzione 'force remux mkv to mp4' [JF-CODEC]. La corrispondenza W6 = webOS 26 non e' dichiarata.");
            sb.AppendLine(" - Samsung QN95B (2022): MKV e HEVC elencati, Main10 secondo il gruppo di modelli; 'DTS non supportato sui TV 2022'; HDR10/HDR10+/Dolby Vision non citati; QN95B non compare per nome nell'elenco dei gruppi [SAM22]. Il bitrate del video UHD BD puo' superare i limiti del TV: da provare.");
            sb.AppendLine(" - iPhone: hardware HEVC, Dolby Vision, HDR10+/HDR10, Dolby Digital/DD+, niente DTS/TrueHD citati [IPHONE16]; client Swiftfin MPV (MKV, DTS, TrueHD, PGS incorporati) o AVPlayer (no MKV, no DTS) [SWIFTFIN].");
            sb.AppendLine(" - PC: Jellyfin Desktop usa libmpv e dichiara passthrough audio e piu' formati senza transcodifica [JF-DESKTOP]; per PC conviene l'archivio completo.");
            sb.AppendLine(" - HDR10+ eventualmente presente resta nel flusso video copiato; Swiftfin lo riproduce come HDR10 [SWIFTFIN].");
            sb.AppendLine();
            sb.AppendLine("FONTI (consultate il 16/12/2026):");
            foreach (string s in Sources) sb.AppendLine(" " + s);
            return sb.ToString();
        }
    }
}

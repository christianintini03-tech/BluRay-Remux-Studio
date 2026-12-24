// Verifica fail-closed del motore integrato: rilettura del file MKV con il lettore indipendente e
// confronto con le impronte calcolate sui flussi sorgente. Esito "Verificato" solo se ogni controllo e' OK.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Brs
{
    public class OutputTrackDigest
    {
        public VideoDigest Video;
        public OutputVideoScanner Scanner;
        public RawDigest Raw;
        public long LastMs = long.MinValue;
    }

    public static class Verify
    {
        static CheckStatus Eq(bool ok) { return ok ? CheckStatus.OK : CheckStatus.NonConforme; }
        static string H(string h) { return h.Length > 16 ? h.Substring(0, 16) + "..." : h; }

        public static MkvFile ReadOutput(string path, Dictionary<int, OutputTrackDigest> dig, Dictionary<int, bool> hevc, CancelFlag c, JobState st, long expectedBytes, Ac3Verifier av = null)
        {
            MkvReader rd = new MkvReader(path, c);
            rd.OnProgress = (done, tot) => { if (st != null && tot > 0) st.Progress = 100.0 * done / tot; };
            rd.OnBlock = (track, ms, key, d, off, len) =>
            {
                if (av != null) av.Block(track, ms, d, off, len);
                Digest(dig, hevc, track, ms, key, d, off, len);
            };
            MkvFile f = rd.Read();
            if (av != null) av.Finish();
            foreach (OutputTrackDigest g in dig.Values) { if (g.Video != null) g.Video.Finish(); if (g.Raw != null) g.Raw.Finish(); }
            return f;
        }

        static void Digest(Dictionary<int, OutputTrackDigest> dig, Dictionary<int, bool> hevc, int track, long ms, bool key, byte[] d, int off, int len)
            {
                OutputTrackDigest g;
                if (!dig.TryGetValue(track, out g))
                {
                    g = new OutputTrackDigest(); dig[track] = g;
                    bool hv;
                    if (hevc.TryGetValue(track, out hv)) { g.Video = new VideoDigest(); g.Scanner = new OutputVideoScanner(g.Video, hv); }
                    else g.Raw = new RawDigest();
                }
                if (g.Scanner != null) g.Scanner.Block(ms, key, d, off, len);
                else
                {
                    g.Raw.Data.Add(d, off, len);
                    g.Raw.Times.AddLong(ms);
                    g.Raw.Units++;
                    if (g.Raw.FirstMs == long.MinValue) g.Raw.FirstMs = ms;
                    if (g.Raw.LastMs != long.MinValue && ms < g.Raw.LastMs) { g.Raw.Monotonic = false; if (g.Raw.Decreases.Count < 1000) g.Raw.Decreases.Add(new long[] { g.Raw.LastMs, ms }); }
                    g.Raw.LastMs = ms;
                }
        }

        public static List<Check> Compare(Title t, RemuxResult R, MkvFile f, Dictionary<int, OutputTrackDigest> outDig, Ac3Verifier av = null)
        {
            List<Check> k = new List<Check>();

            // 1. integrita' dei flussi sorgente letti
            foreach (KeyValuePair<string, PidStats> kv in R.PidStats)
            {
                PidStats s = kv.Value;
                long bad = s.CcErrors + s.TruncatedPes + s.BadPesHeaders + s.OrphanPayload + s.TeiErrors;
                k.Add(new Check("Sorgente", "Integrita' PID " + kv.Key, "0 errori", bad == 0 ? "0 errori" :
                    string.Format("continuita' {0}, PES troncati {1}, intestazioni errate {2}, dati orfani {3}, TEI {4}", s.CcErrors, s.TruncatedPes, s.BadPesHeaders, s.OrphanPayload, s.TeiErrors),
                    Eq(bad == 0), s.Duplicates > 0 ? s.Duplicates + " pacchetti duplicati scartati (ammessi dallo standard)" : ""));
            }

            long unrouted = R.Unrouted.Values.Sum();
            k.Add(new Check("Sorgente", "PES non assegnati a nessuna traccia", "0", unrouted == 0 ? "0" : string.Join(", ", R.Unrouted.Select(x => x.Key + " = " + x.Value).ToArray()),
                Eq(unrouted == 0), unrouted == 0 ? "" : "dati presenti nella sorgente che non finirebbero nel file (es. core AC-3 comparso dopo la lettura iniziale)"));

            if (R.ExcludedPes > 0 || t.Excluded.Count > 0)
                k.Add(new Check("Sorgente", "PES di tracce escluse di proposito (copia di compatibilita')", "solo tracce escluse: " + string.Join(", ", t.Excluded.ToArray()), R.ExcludedPes + " PES non copiati sui PID condivisi con tracce copiate (i PID esclusi per intero non vengono letti)", CheckStatus.OK, "scelta della copia di compatibilita'; l'archivio conserva tutto"));

            // 2. struttura del contenitore
            k.Add(new Check("Contenitore", "Struttura EBML/Matroska", "nessun problema", f.Problems.Count == 0 ? "nessun problema" : string.Join("; ", f.Problems.ToArray()), Eq(f.Problems.Count == 0)));
            int expTracks = R.Tracks.Count + (R.Ac3 != null ? 1 : 0);
            k.Add(new Check("Contenitore", "Numero di tracce", expTracks + (R.Ac3 != null ? " (" + R.Tracks.Count + " originali + 1 AC-3 di compatibilita')" : ""), f.Tracks.Count.ToString(), Eq(f.Tracks.Count == expTracks)));
            k.Add(new Check("Contenitore", "Indice (Cues) per la ricerca", "> 0 punti", f.CuePoints.ToString(), Eq(f.CuePoints > 0)));
            k.Add(new Check("Contenitore", "Durata (Info)", PathUtil.Inv(Math.Round(t.Duration * 1000)) + " ms", PathUtil.Inv(f.DurationMs) + " ms", Eq(Math.Abs(f.DurationMs - Math.Round(t.Duration * 1000)) <= 1)));

            // 3. capitoli
            List<long> expCh = t.Chapters.Select(x => (long)Math.Round(x * 1000.0)).ToList();
            bool chOk = expCh.Count == f.ChaptersMs.Count && expCh.Zip(f.ChaptersMs, (a, b) => Math.Abs(a - b) <= 1).All(x => x);
            k.Add(new Check("Capitoli", "Numero e tempi", expCh.Count + " capitoli", f.ChaptersMs.Count + " capitoli" + (chOk ? "" : " (" + string.Join(", ", f.ChaptersMs.Select(x => x.ToString()).ToArray()) + " ms)"), Eq(chOk)));

            // 4. tracce
            foreach (TrackRun r in R.Tracks)
            {
                MkvTrackInfo o = f.Track(r.Number);
                string area = "Traccia " + r.Number + " (" + r.Plan.Describe() + ")";
                if (o == null) { k.Add(new Check(area, "Presenza", "presente", "assente", CheckStatus.NonConforme)); continue; }
                MkvTrackHeader h = r.Header;
                k.Add(new Check(area, "Codec", h.CodecId, o.CodecId, Eq(o.CodecId == h.CodecId)));
                k.Add(new Check(area, "Tipo", h.Type.ToString(), o.Type.ToString(), Eq(o.Type == h.Type)));
                k.Add(new Check(area, "Lingua", h.Lang, o.LangPresent ? o.Lang : "(assente)", Eq(o.LangPresent && o.Lang == h.Lang)));
                k.Add(new Check(area, "Flag default/forced", (h.Default ? 1 : 0) + "/" + (h.Forced ? 1 : 0), (o.Default ? 1 : 0) + "/" + (o.Forced ? 1 : 0), Eq(o.Default == h.Default && o.Forced == h.Forced)));
                OutputTrackDigest od;
                outDig.TryGetValue(r.Number, out od);
                if (r.IsVideo) VideoChecks(k, area, r, o, od);
                else RawChecks(k, area, r, o, od, R.JoinsMs);
            }
            foreach (MkvTrackInfo o in f.Tracks)
                if (!R.Tracks.Any(r => r.Number == o.Number) && !(R.Ac3 != null && R.Ac3.Number == o.Number)) k.Add(new Check("Contenitore", "Traccia " + o.Number, "nessuna traccia extra", o.CodecId, CheckStatus.NonConforme));
            if (R.Ac3 != null) Ac3Checks(k, R, f, av);
            return k;
        }

        // Traccia AC-3 italiana di compatibilita': non e' una copia, quindi non ha un'impronta sorgente da confrontare.
        // Si verifica sul file riletto: intestazione, frame, tempi, copertura e - decodificando di nuovo sia il DTS
        // sia l'AC-3 - canali, ordine, livelli e sincronismo. Ogni dato non dimostrabile e' Non verificabile.
        static void Ac3Checks(List<Check> k, RemuxResult R, MkvFile f, Ac3Verifier av)
        {
            Ac3Run a = R.Ac3;
            string area = "Traccia " + a.Number + " (AC-3 italiana di compatibilita', da traccia " + a.Source.Number + ")";
            MkvTrackInfo o = f.Track(a.Number);
            if (o == null) { k.Add(new Check(area, "Presenza", "presente", "assente", CheckStatus.NonConforme)); return; }
            MkvTrackHeader h = a.Header;
            k.Add(new Check(area, "Codec / lingua / nome", h.CodecId + " [ita] \"" + h.Name + "\"", o.CodecId + " [" + (o.LangPresent ? o.Lang : "assente") + "] \"" + o.Name + "\"", Eq(o.CodecId == h.CodecId && o.LangPresent && o.Lang == "ita" && o.Name == h.Name), "etichettata come compatibilita' con compressione con perdita"));
            k.Add(new Check(area, "Librerie FFmpeg usate per conversione e verifica", "DLL ufficiali del pacchetto (impronte verificate) oppure DLL sostituite dall'utente da un percorso esplicito (con avviso)",
                FfLib.UsingUserDlls ? "SOSTITUITE dall'utente: " + FfLib.Dir + " (" + FfLib.Version + ", " + FfLib.License + "; impronte non verificate)" : "ufficiali: " + FfLib.Dir + " (" + FfLib.Version + ", " + FfLib.License + ")", CheckStatus.OK,
                FfLib.UsingUserDlls ? "con DLL dell'utente la verifica della traccia aggiunta usa i loro decodificatori: non e' indipendente dalle DLL; le tracce originali restano verificate in modo indipendente" : ""));
            k.Add(new Check(area, "Flag default/forced", "0/0 (non predefinita: il predefinito delle tracce originali non cambia)", (o.Default ? 1 : 0) + "/" + (o.Forced ? 1 : 0), Eq(!o.Default && !o.Forced)));
            k.Add(new Check(area, "Parametri audio (intestazione)", "6 canali, 48000 Hz", o.Channels + " canali, " + o.SampleRate + " Hz", Eq(o.Channels == 6 && Math.Abs(o.SampleRate - 48000) < 0.5)));
            if (av == null || av.Failure.Length > 0) { k.Add(new Check(area, "Verifica del contenuto", "decodifica di verifica", av == null ? "non eseguita" : av.Failure, CheckStatus.NonVerificabile)); return; }
            k.Add(new Check(area, "Frame scritti / riletti", a.Frames + " frame", av.Blocks + " blocchi", Eq(av.Blocks == a.Frames && av.Blocks > 0)));
            k.Add(new Check(area, "Intestazioni AC-3 (sync, 48 kHz, 3/2+LFE, " + Ac3Option.Kbps + " kb/s)", "tutte valide", av.BadHeader == 0 ? "tutte valide (" + av.HeaderDesc + ")" : av.BadHeader + " non valide (" + av.HeaderDesc + ")", Eq(av.BadHeader == 0 && av.Blocks > 0)));
            k.Add(new Check(area, "CRC di ogni frame AC-3", "0 errati", av.BadCrc + " errati", Eq(av.BadCrc == 0)));
            k.Add(new Check(area, "Tempi dei frame (32 ms)", "contigui", av.BadTiming == 0 ? "contigui" : av.BadTiming + " salti", Eq(av.BadTiming == 0)));
            bool cover = av.FirstMs != long.MinValue && av.SrcFirstMs != long.MinValue && av.FirstMs >= av.SrcFirstMs - 6 && av.FirstMs <= av.SrcFirstMs + 40 && av.LastMs + 32 >= av.SrcLastMs - 40;
            k.Add(new Check(area, "Copertura rispetto alla sorgente", "dall'inizio alla fine della traccia " + a.Source.Number + " (" + av.SrcFirstMs + " - " + av.SrcLastMs + " ms, tolleranza 40 ms)", av.FirstMs + " - " + (av.LastMs + 32) + " ms", Eq(cover)));
            string rp = av.RefProblem.Trim(), ap = av.Ac3Problem.Trim();
            k.Add(new Check(area, "Decodifica di verifica (DTS di riferimento e AC-3 scritto)", "senza errori, entrambi 5.1", "DTS " + av.RefLayout + " " + av.RefFormat + (rp.Length > 0 ? " [" + rp + "]" : "") + "; AC-3 " + av.Ac3Layout + (ap.Length > 0 ? " [" + ap + "]" : ""),
                Eq(rp.Length == 0 && ap.Length == 0 && av.Ac3Layout == av.RefLayout && av.RefLayout.StartsWith("5.1"))));
            if (av.Lags.Count == 0 || av.Acc == 0)
            {
                k.Add(new Check(area, "Sincronismo con la sorgente", "misurato", "non misurabile (audio quasi muto in tutti i punti di misura: " + av.Skipped + ")", CheckStatus.NonVerificabile));
                return;
            }
            int mn = av.Lags.Min(), mx = av.Lags.Max();
            string sMeas = PathUtil.Inv(Math.Round(av.Lags[0] / 48.0, 3)) + " ms; " + av.Lags.Count + " misure da " + mn + " a " + mx + " campioni" + (av.Skipped > 0 ? ", " + av.Skipped + " punti quasi muti saltati" : "");
            if (av.Lags.Count < 2)
                k.Add(new Check(area, "Sincronismo con la sorgente (correlazione)", "scarto <= 2 ms in almeno 2 punti (inizio e fine), senza deriva", sMeas + ": deriva non misurabile con un solo punto", CheckStatus.NonVerificabile));
            else
            k.Add(new Check(area, "Sincronismo con la sorgente (correlazione)", "scarto <= 2 ms, senza deriva (variazione <= 2 campioni)",
                sMeas,
                Eq(Math.Abs(mn) <= 96 && Math.Abs(mx) <= 96 && mx - mn <= 2), "lo scarto costante viene dall'arrotondamento al millisecondo dei tempi Matroska"));
            string[] names = av.RefLayout == "5.1(side)" ? new[] { "FL", "FR", "FC", "LFE", "SL", "SR" } : new[] { "FL", "FR", "FC", "LFE", "BL", "BR" };
            for (int i = 0; i < 6; i++)
            {
                double rms = Math.Sqrt(av.Rr[i] / av.Acc), db = 20 * Math.Log10(Math.Max(rms, 1e-12));
                string item = "Canale " + names[i] + ": posizione e livello";
                if (db < -70) { k.Add(new Check(item.Length > 0 ? area : area, item, "canale con segnale misurabile", "quasi muto nella sorgente (" + db.ToString("0.0", CultureInfo.InvariantCulture) + " dBFS): ordine non dimostrabile su questo canale", CheckStatus.NonVerificabile)); continue; }
                int best = 0; double bestC = double.MinValue;
                double[] cr = new double[6];
                for (int j = 0; j < 6; j++) { cr[j] = av.Aa[j] > 0 ? av.S[i, j] / Math.Sqrt(av.Rr[i] * av.Aa[j]) : 0; if (cr[j] > bestC) { bestC = cr[j]; best = j; } }
                double lv = 10 * Math.Log10(Math.Max(av.Aa[i], 1e-30) / av.Rr[i]), snr = av.Err[i] > 0 ? 10 * Math.Log10(av.Rr[i] / av.Err[i]) : 999;
                k.Add(new Check(area, item, "correlazione massima con " + names[i] + " (>= 0,9), livello entro 1 dB",
                    "massima con " + names[best] + " " + cr[best].ToString("0.0000", CultureInfo.InvariantCulture) + ", livello " + lv.ToString("+0.00;-0.00", CultureInfo.InvariantCulture) + " dB, segnale/errore " + snr.ToString("0.0", CultureInfo.InvariantCulture) + " dB (sorgente " + db.ToString("0.0", CultureInfo.InvariantCulture) + " dBFS)",
                    Eq(best == i && cr[i] >= 0.9 && Math.Abs(lv) <= 1.0)));
            }
        }

        static void VideoChecks(List<Check> k, string area, TrackRun r, MkvTrackInfo o, OutputTrackDigest od)
        {
            VideoDigest s = r.SrcVideo;
            if (od == null || od.Video == null) { k.Add(new Check(area, "Frame video", s.Aus + " access unit", "nessun blocco", CheckStatus.NonConforme)); return; }
            VideoDigest d = od.Video;
            if (((VideoPacketizer)r.Pk).TrailingEosOmitted)
                k.Add(new Check(area, "Marcatore HEVC di fine sequenza", "EOS incompleto (un byte 0x48)", "omesso solo il marcatore", CheckStatus.OK, "Il confronto dei NAL e dei timestamp dei fotogrammi resta attivo."));
            k.Add(new Check(area, "Blocchi malformati", "0", od.Scanner.BadBlocks.ToString(), Eq(od.Scanner.BadBlocks == 0)));
            k.Add(new Check(area, "Access unit", s.Aus.ToString(), d.Aus.ToString(), Eq(s.Aus == d.Aus && s.Aus > 0)));
            k.Add(new Check(area, "NAL base layer (hash)", s.Bl.Units + " NAL " + H(s.Bl.Value), d.Bl.Units + " NAL " + H(d.Bl.Value), Eq(s.Bl.Value == d.Bl.Value && s.Bl.Units == d.Bl.Units)));
            k.Add(new Check(area, "Frame chiave (IRAP/IDR)", s.Irap.ToString(), d.Irap + " (flag keyframe " + od.Scanner.KeyFlags + ")", Eq(s.Irap == d.Irap && od.Scanner.KeyFlags >= d.Irap)));
            k.Add(new Check(area, "Timestamp dei frame (hash)", H(s.Times.Value), H(d.Times.Value), Eq(s.Times.Value == d.Times.Value)));
            if (s.El.Units > 0 || d.El.Units > 0 || r.Plan.ElPid >= 0)
                k.Add(new Check(area, "Enhancement Layer DV (hash)", s.El.Units + " NAL " + H(s.El.Value), d.El.Units + " NAL " + H(d.El.Value), Eq(s.El.Value == d.El.Value && s.El.Units == d.El.Units && s.El.Units > 0)));
            if (s.Rpu.Units > 0 || d.Rpu.Units > 0 || r.Plan.Dovi.Found)
                k.Add(new Check(area, "RPU Dolby Vision (hash)", s.Rpu.Units + " RPU " + H(s.Rpu.Value), d.Rpu.Units + " RPU " + H(d.Rpu.Value), Eq(s.Rpu.Value == d.Rpu.Value && s.Rpu.Units == d.Rpu.Units && s.Rpu.Units > 0)));
            if (s.Hdr10Plus.Units > 0 || d.Hdr10Plus.Units > 0)
                k.Add(new Check(area, "HDR10+ SEI ST 2094-40 (hash)", s.Hdr10Plus.Units + " SEI " + H(s.Hdr10Plus.Value), d.Hdr10Plus.Units + " SEI " + H(d.Hdr10Plus.Value), Eq(s.Hdr10Plus.Value == d.Hdr10Plus.Value && s.Hdr10Plus.Units == d.Hdr10Plus.Units)));
            if (s.MasteringSei > 0 || s.CllSei > 0)
                k.Add(new Check(area, "SEI HDR10 (mastering / CLL)", s.MasteringSei + " / " + s.CllSei, d.MasteringSei + " / " + d.CllSei, Eq(s.MasteringSei == d.MasteringSei && s.CllSei == d.CllSei)));

            // CodecPrivate: deve contenere esattamente i primi VPS/SPS/PPS del flusso sorgente
            bool hevc = r.Hevc;
            List<byte[]> ps = ParamSets(o.CodecPrivate, hevc);
            bool cpOk = ps != null && s.FirstSps != null && ps.Any(x => Same(x, s.FirstSps)) && (s.FirstPps == null || ps.Any(x => Same(x, s.FirstPps))) && (!hevc || s.FirstVps == null || ps.Any(x => Same(x, s.FirstVps)));
            k.Add(new Check(area, hevc ? "hvcC con VPS/SPS/PPS sorgente" : "avcC con SPS/PPS sorgente", "parametri identici", ps == null ? "CodecPrivate non interpretabile" : (cpOk ? "parametri identici" : "parametri diversi"), Eq(cpOk)));

            // metadati HDR10 nel contenitore (coerenti con la SEI sorgente)
            MkvTrackHeader h = r.Header;
            if (h.Mastering != null)
            {
                bool mOk = o.Mastering != null && Math.Abs(o.Mastering[0] - h.Mastering.Gx[2] * 0.00002) < 1e-9 && Math.Abs(o.Mastering[8] - h.Mastering.MaxLum * 0.0001) < 1e-9 && Math.Abs(o.Mastering[9] - h.Mastering.MinLum * 0.0001) < 1e-9;
                k.Add(new Check(area, "MasteringMetadata (Colour)", h.Mastering.Describe(), o.Mastering == null ? "assente" : string.Join(" ", o.Mastering.Select(x => x.ToString("0.#####", CultureInfo.InvariantCulture)).ToArray()), Eq(mOk)));
            }
            if (h.MaxCll >= 0) k.Add(new Check(area, "MaxCLL / MaxFALL", h.MaxCll + " / " + h.MaxFall, o.MaxCll + " / " + o.MaxFall, Eq(o.MaxCll == h.MaxCll && o.MaxFall == h.MaxFall)));
            if (h.Transfer >= 0) k.Add(new Check(area, "Colore (primarie/trasferimento/matrice)", h.Primaries + "/" + h.Transfer + "/" + h.Matrix, o.Primaries + "/" + o.Transfer + "/" + o.Matrix, Eq(o.Primaries == h.Primaries && o.Transfer == h.Transfer && o.Matrix == h.Matrix)));

            // copia di compatibilita': il Dolby Vision escluso non deve comparire in nessuna forma
            if (r.Plan.Notes.Any(x => x.StartsWith("Dolby Vision (EL + RPU) escluso")))
            {
                string got = d.El.Units + " NAL EL, " + d.Rpu.Units + " RPU, configurazione " + (o.DoviRecord == null ? "assente" : "presente");
                k.Add(new Check(area, "Dolby Vision escluso dalla copia (EL, RPU, configurazione)", "0 NAL EL, 0 RPU, configurazione assente", got,
                    Eq(d.El.Units == 0 && d.Rpu.Units == 0 && o.DoviRecord == null), "il Dolby Vision resta solo nell'archivio"));
            }
            else if (!r.Plan.Dovi.Found && o.DoviRecord != null)
                k.Add(new Check(area, "Configurazione Dolby Vision inattesa", "assente", "presente", CheckStatus.NonConforme));
            // Dolby Vision: configurazione nel contenitore coerente con PMT e con il contenuto
            if (r.Plan.Dovi.Found || s.Rpu.Units > 0 || s.El.Units > 0)
            {
                DoviConfig dv = r.Plan.Dovi;
                if (!dv.Found) { k.Add(new Check(area, "Configurazione Dolby Vision", "descrittore DOVI nel PMT", "assente", CheckStatus.NonVerificabile)); return; }
                byte[] rec = o.DoviRecord;
                uint expType = dv.Profile > 7 ? MkvIds.DvvC : MkvIds.DvcC;
                string got = rec == null || rec.Length < 5 ? "assente" : string.Format("tipo {0:x8}, profilo {1}, livello {2}, RPU {3}, EL {4}, BL {5}, compat {6}", o.DoviType, ((rec[2] << 8) | rec[3]) >> 9, (((rec[2] << 8) | rec[3]) >> 3) & 0x3F, (rec[3] >> 2) & 1, (rec[3] >> 1) & 1, rec[3] & 1, rec[4] >> 4);
                int elFlag = (s.El.Units > 0) ? 1 : 0, rpuFlag = s.Rpu.Units > 0 ? 1 : 0;
                string exp = string.Format("tipo {0:x8}, profilo {1}, livello {2}, RPU {3}, EL {4}, BL {5}, compat {6}", expType, dv.Profile, dv.Level, rpuFlag, elFlag, 1, dv.Compat);
                if (dv.Derived)
                {
                    // il record scritto corrisponde a quanto ricavato, ma profilo/livello/compatibilita' non sono dichiarati dal disco
                    k.Add(new Check(area, "Configurazione Dolby Vision (BlockAdditionMapping)", "Ricavato, non verificabile: " + exp, got,
                        got == exp ? CheckStatus.NonVerificabile : CheckStatus.NonConforme,
                        "descrittore DOVI assente dal disco; " + string.Join("; ", dv.Basis.ToArray())));
                }
                else k.Add(new Check(area, "Configurazione Dolby Vision (BlockAdditionMapping)", exp, got, Eq(got == exp), "profilo/livello dal descrittore DOVI del PMT; flag RPU/EL dal contenuto effettivo"));
            }
        }

        static void RawChecks(List<Check> k, string area, TrackRun r, MkvTrackInfo o, OutputTrackDigest od, List<long> joins)
        {
            RawDigest s = r.SrcRaw;
            if (od == null || od.Raw == null)
            {
                bool emptyOk = s.Data.Units == 0;
                k.Add(new Check(area, "Dati", s.Data.Bytes + " byte", "nessun blocco", emptyOk ? CheckStatus.OK : CheckStatus.NonConforme, emptyOk ? "traccia senza dati nella sorgente" : ""));
                return;
            }
            RawDigest d = od.Raw;
            k.Add(new Check(area, "Payload (hash)", s.Data.Bytes + " byte " + H(s.Data.Value), d.Data.Bytes + " byte " + H(d.Data.Value), Eq(s.Data.Bytes == d.Data.Bytes && UnitConcatEqual(r, s, d))));
            // alle giunzioni tra clip l'audio della clip precedente puo' sovrapporsi di qualche frame all'inizio
            // della successiva (tutti i frame sono conservati): ammesso solo vicino a una giunzione e per <= 1 s
            bool joinsOnly = d.Decreases.All(x => x[0] - x[1] <= 1000 && joins.Any(j => Math.Abs(x[1] - j) <= 1000));
            k.Add(new Check(area, "Timestamp crescenti", "si' (salvo sovrapposizioni alle giunzioni tra clip)",
                d.Monotonic ? "si'" : (joinsOnly ? "si', con " + d.Decreases.Count + " sovrapposizioni alle giunzioni" : "no: " + string.Join(", ", d.Decreases.Take(5).Select(x => x[0] + "->" + x[1] + " ms").ToArray())),
                Eq(d.Monotonic || joinsOnly), d.Monotonic ? "" : "frame audio conservati tutti; alla giunzione il tempo riparte dall'inizio della clip successiva"));
            k.Add(new Check(area, "Primo timestamp", s.FirstMs + " ms", d.FirstMs + " ms", Eq(s.FirstMs == d.FirstMs)));
            bool timed = r.Plan.Kind == "subtitle" || r.Plan.Coding == 0x80;
            if (timed) k.Add(new Check(area, "Timestamp di ogni blocco (hash)", H(s.Times.Value), H(d.Times.Value), Eq(s.Times.Value == d.Times.Value)));
            else k.Add(new Check(area, "Ultimo timestamp", s.LastMs + " ms (ultimo PES)", d.LastMs + " ms", Eq(d.LastMs >= s.LastMs && d.LastMs - s.LastMs <= 1000), "l'ultimo blocco puo' seguire l'ultimo PES di qualche frame"));
            if (r.Plan.Kind == "audio")
                k.Add(new Check(area, "Parametri audio (intestazione)", r.Header.Channels + " canali, " + r.Header.SampleRate + " Hz", o.Channels + " canali, " + o.SampleRate + " Hz", Eq(o.Channels == r.Header.Channels && Math.Abs(o.SampleRate - r.Header.SampleRate) < 0.5)));
        }

        // Sorgente: PES (unita' = PES); risultato: blocchi (unita' = frame). Le unita' differiscono,
        // quindi l'hash e' calcolato sul flusso di byte concatenato.
        static bool UnitConcatEqual(TrackRun r, RawDigest s, RawDigest d)
        {
            return s.Data.Value.Length > 0 && s.Data.Value == d.Data.Value;
        }

        static bool Same(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
            return true;
        }

        public static List<byte[]> ParamSets(byte[] cp, bool hevc)
        {
            try
            {
                List<byte[]> r = new List<byte[]>();
                if (cp == null) return null;
                if (hevc)
                {
                    if (cp.Length < 23 || cp[0] != 1) return null;
                    int n = cp[22], p = 23;
                    for (int i = 0; i < n; i++)
                    {
                        int cnt = (cp[p + 1] << 8) | cp[p + 2]; p += 3;
                        for (int j = 0; j < cnt; j++) { int l = (cp[p] << 8) | cp[p + 1]; p += 2; byte[] x = new byte[l]; Buffer.BlockCopy(cp, p, x, 0, l); r.Add(x); p += l; }
                    }
                }
                else
                {
                    if (cp.Length < 7 || cp[0] != 1) return null;
                    int ns = cp[5] & 0x1F, p = 6;
                    for (int i = 0; i < ns; i++) { int l = (cp[p] << 8) | cp[p + 1]; p += 2; byte[] x = new byte[l]; Buffer.BlockCopy(cp, p, x, 0, l); r.Add(x); p += l; }
                    int np = cp[p++];
                    for (int i = 0; i < np; i++) { int l = (cp[p] << 8) | cp[p + 1]; p += 2; byte[] x = new byte[l]; Buffer.BlockCopy(cp, p, x, 0, l); r.Add(x); p += l; }
                }
                return r;
            }
            catch { return null; }
        }

        public static string Overall(List<Check> checks)
        {
            if (checks.Count == 0) return "Non verificabile";
            if (checks.Any(x => x.Status == CheckStatus.NonConforme)) return "Non conforme";
            if (checks.Any(x => x.Status == CheckStatus.NonVerificabile)) return "Non verificabile";
            return "Verificato";
        }
    }
}

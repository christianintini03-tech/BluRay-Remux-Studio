// Preset "MP4 compatibile": video H.264 (High, max 1920x1080, 8 bit SDR) + audio AAC-LC stereo, per TV, telefono e PC.
// Decodifica e codifica con Windows Media Foundation (componenti di sistema, nessun download). Il risultato di
// Media Foundation viene poi rimuxato dal writer MP4 integrato per aggiungere lingue, rotazione, sottotitoli di
// testo e capitoli, con moov in testa; ogni campione codificato viene verificato per rilettura.
// HDR (PQ/HLG) e Dolby Vision vengono RIFIUTATI: nessuna conversione silenziosa in SDR (manca il tone mapping).
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace Brs
{
    // Esegue codice Media Foundation in un thread MTA dedicato (l'interfaccia e la riga di comando sono STA).
    public static class Mta
    {
        public static T Run<T>(Func<T> f)
        {
            if (Thread.CurrentThread.GetApartmentState() == ApartmentState.MTA) return f();
            T r = default(T); Exception err = null;
            Thread t = new Thread(() => { try { r = f(); } catch (Exception ex) { err = ex; } });
            t.SetApartmentState(ApartmentState.MTA); t.IsBackground = true; t.Start(); t.Join();
            if (err != null) { if (err is OperationCancelled) throw new OperationCancelled(); throw new InvalidOperationException(err.Message, err); }
            return r;
        }
    }

    public class MfStream
    {
        public int Index; public string Major = ""; public Guid Subtype; public string SubtypeName = "";
        public int Width, Height, FpsNum, FpsDen, ParNum = 1, ParDen = 1, Interlace = -1, Rotation, Transfer = -1;
        public int Channels, Rate, Bits;
        public bool Decodable; public string DecodeError = "";
        public MTrack Parsed;   // traccia corrispondente letta dal contenitore (stesso ordine per tipo)
    }

    public class TranscodePlan
    {
        public List<MfStream> Streams = new List<MfStream>();
        public MfStream Video; public List<MfStream> Audio = new List<MfStream>();
        public int OutWidth, OutHeight, OutChannels = 2; public bool Deinterlace; public int Rotation; public int PixelRotation;   // Rotation: solo matrice nel file; PixelRotation: applicata ai pixel da Media Foundation
        public long Duration100ns;
        public List<MTrack> TextSubs = new List<MTrack>();
        public Dictionary<int, int> AudioChannels = new Dictionary<int, int>();
        public Dictionary<int, int> AudioRates = new Dictionary<int, int>();
    }

    public static class Transcode
    {
        public const int AacBytesPerSec = 20000;   // 160 kb/s stereo

        static void Note(List<string> l, string s) { if (!l.Contains(s)) l.Add(s); }

        public static ConvPlan Plan(MediaInfo mi)
        {
            ConvPlan p = new ConvPlan { Preset = ConvPreset.Mp4Compat, Info = mi, Extension = ".mp4" };
            p.Blockers.AddRange(mi.Blockers);
            string why;
            if (!Mf.Available(out why)) { p.Blockers.Add("MP4 compatibile non disponibile su questo PC: " + why + ". La copia senza perdita resta disponibile."); return p; }
            if (mi.Container == "") return p;
            if (!Sniff.ExtensionMatches(mi.Container, Path.GetExtension(mi.Path)))
                p.Blockers.Add("L'estensione " + Path.GetExtension(mi.Path) + " non corrisponde al contenuto (" + Sniff.ContainerName(mi.Container) + "): Media Foundation sceglie il lettore dall'estensione. Rinomina il file con l'estensione corretta.");
            if (mi.Encrypted) p.Blockers.Add("Sorgente cifrata/protetta: non viene letta.");
            if (p.Blockers.Count > 0) return p;
            TranscodePlan tp;
            try { tp = Mta.Run(() => ProbeMf(mi.Path)); }
            catch (Exception ex) { p.Blockers.Add("Media Foundation non apre il file: " + ex.Message); return p; }
            p.Transcode = tp;
            // associa gli stream MF alle tracce lette dal contenitore (stesso ordine per tipo)
            List<MTrack> pv = mi.Media.Where(t => t.Kind == "video").ToList(), pa = mi.Media.Where(t => t.Kind == "audio").ToList();
            int iv = 0, ia = 0;
            foreach (MfStream s in tp.Streams)
            {
                if (s.Major == "video" && iv < pv.Count) s.Parsed = pv[iv++];
                else if (s.Major == "audio" && ia < pa.Count) s.Parsed = pa[ia++];
            }
            if (mi.Tracks.Count > 0 && (pv.Count != tp.Streams.Count(s => s.Major == "video") || pa.Count != tp.Streams.Count(s => s.Major == "audio")))
                p.Limits.Add("Media Foundation vede " + tp.Streams.Count(s => s.Major == "video") + " video e " + tp.Streams.Count(s => s.Major == "audio") + " audio, il contenitore ne dichiara " + pv.Count + " e " + pa.Count + ": l'associazione di lingue e nomi segue l'ordine.");
            foreach (string x in ForeignStreams(mi, tp)) p.Exclusions.Add(x);
            MfStream v = tp.Streams.FirstOrDefault(s => s.Major == "video");
            MTrack pvt = v != null && v.Parsed != null ? v.Parsed : mi.Media.FirstOrDefault(t => t.Kind == "video");
            // HDR prima di tutto: anche se il video non fosse decodificabile qui, il motivo vero va detto
            string hdrWhy = HdrReason(v, pvt);
            if (hdrWhy != null) p.Blockers.Add(hdrWhy);
            if (v == null) { p.Blockers.Add("Nessuna traccia video leggibile da Media Foundation."); return p; }
            if (!v.Decodable) { p.Blockers.Add("Video " + v.SubtypeName + " non decodificabile su questo PC: " + v.DecodeError + (v.Subtype == Mf.HEVC ? " (per l'HEVC serve l'estensione video HEVC di Windows, non inclusa e non installata da questo programma)" : "")); return p; }
            tp.Video = v;
            if (v.Parsed == null) pvt = null;
            if (pvt != null && pvt.Rotation < 0) p.Blockers.Add("Orientamento video non standard: non trasferibile.");
            foreach (MfStream s in tp.Streams.Where(s => s.Major == "video" && s != v)) p.Exclusions.Add("Traccia video aggiuntiva " + s.SubtypeName + " " + s.Width + "x" + s.Height + ": non convertita (MP4 compatibile ha un solo video).");
            // dimensioni di uscita: massimo 1920x1080 mantenendo l'aspetto
            int w = v.Width, h = v.Height;
            double dispW = w * (double)v.ParNum / Math.Max(1, v.ParDen);
            double scale = Math.Min(1.0, Math.Min(1920.0 / Math.Max(1, Math.Max(w, h)), 1080.0 / Math.Max(1, Math.Min(w, h))));   // 1080p anche in verticale (1080x1920)
            tp.OutWidth = Math.Max(2, (int)Math.Round(w * scale) & ~1); tp.OutHeight = Math.Max(2, (int)Math.Round(h * scale) & ~1);
            if (scale < 1) p.Changes.Add("Video ridimensionato da " + w + "x" + h + " a " + tp.OutWidth + "x" + tp.OutHeight + " (massimo 1080p per la compatibilita').");
            else if (tp.OutWidth != w || tp.OutHeight != h) p.Changes.Add("Dimensioni portate a valori pari: " + tp.OutWidth + "x" + tp.OutHeight + ".");
            // MF_MT_INTERLACE_MODE: 2 progressivo, 3-6 a campi, 7 "misto" (tipico dei decodificatori H.264: non dice nulla)
            bool fields = v.Interlace >= 3 && v.Interlace <= 6, mixed = v.Interlace == 7 || v.Interlace < 0;
            tp.Deinterlace = true;   // uscita sempre progressiva: il video processor deinterlaccia solo i frame a campi
            int avcIl = pvt != null && pvt.Codec == "avc" ? AvcInfo.MaybeInterlaced(pvt.Config) : -1;
            if (fields || (pvt != null && pvt.Interlaced)) p.Changes.Add("Video interlacciato: deinterlacciato da Media Foundation.");
            else if (avcIl == 1) p.Changes.Add("Video H.264 codificato a campi (interlacciato o misto): i frame interlacciati vengono deinterlacciati da Media Foundation.");
            else if (mixed && (pvt == null || (avcIl < 0 && pvt.Codec != "hevc"))) p.Limits.Add("Scansione del video non indicata dalla sorgente: eventuali frame interlacciati vengono deinterlacciati da Media Foundation.");
            double fps = v.FpsDen > 0 ? v.FpsNum / (double)v.FpsDen : 0;
            p.Changes.Add("Video ricodificato: " + v.SubtypeName + " -> H.264 High 8 bit 4:2:0, " + (fps > 0 ? fps.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) + " fps (cadenza della sorgente), " : "") + "circa " + (VideoBitrate(tp.OutWidth, tp.OutHeight, fps) / 1000) + " kb/s (perdita di qualita').");
            if (pvt != null && pvt.Color.BitsPerChannel > 8) p.Changes.Add("Profondita' colore ridotta da " + pvt.Color.BitsPerChannel + " a 8 bit (video SDR).");
            int contRot = pvt != null ? Math.Max(0, pvt.Rotation) : 0;
            if (v.Rotation == 90 || v.Rotation == 180 || v.Rotation == 270)
            {
                // Media Foundation ruota i pixel in lettura: il file ricodificato e' gia' dritto (nessuna matrice da interpretare)
                tp.PixelRotation = v.Rotation; tp.Rotation = 0;
                bool sw = v.Rotation != 180;
                p.Changes.Add("Rotazione " + v.Rotation + "° applicata all'immagine: video gia' dritto" + (sw ? " (" + tp.OutHeight + "x" + tp.OutWidth + ", verticale)" : "") + ", senza matrice di rotazione da interpretare per il lettore.");
            }
            else if (contRot > 0) { tp.Rotation = contRot; p.Kept.Add("Rotazione " + contRot + "° conservata come metadato (matrice di visualizzazione, come nei video dei telefoni)."); }
            p.Kept.Add("Video: " + v.SubtypeName + " " + w + "x" + h + (pvt != null ? " (traccia #" + pvt.Id + ")" : ""));
            // audio
            foreach (MfStream a in tp.Streams.Where(s => s.Major == "audio"))
            {
                string name = "Audio " + a.SubtypeName + " " + a.Channels + " canali " + a.Rate + " Hz" + (a.Parsed != null ? " [" + a.Parsed.Lang + "] (traccia #" + a.Parsed.Id + ")" : "");
                if (!a.Decodable) { p.Exclusions.Add(name + ": non decodificabile da Media Foundation su questo PC (" + a.DecodeError + ")"); continue; }
                int ch = a.Channels > 2 ? 2 : Math.Max(1, a.Channels);
                int rate = a.Rate == 44100 ? 44100 : 48000;
                tp.Audio.Add(a); tp.AudioChannels[a.Index] = ch; tp.AudioRates[a.Index] = rate;
                p.Kept.Add(name);
                p.Changes.Add(name + " -> AAC-LC " + (ch == 2 ? "stereo" : "mono") + " " + rate + " Hz " + (AacBytesPerSec * 8 / 1000) + " kb/s" + (a.Channels > 2 ? " (downmix da " + a.Channels + " canali)" : "") + (a.Rate != rate ? " (ricampionato da " + a.Rate + " Hz)" : ""));
            }
            if (tp.Audio.Count == 0 && tp.Streams.Any(s => s.Major == "audio")) p.Limits.Add("Nessuna traccia audio convertibile: il file avrebbe solo il video.");
            if (tp.Audio.Count > 1) p.Limits.Add("Piu' tracce audio: TV e telefoni di solito riproducono la prima (lingua scelta dal lettore se supportata).");
            // sottotitoli e capitoli dal contenitore
            foreach (MTrack t in mi.Media.Where(t => t.Kind == "subtitle"))
            {
                if ((t.Codec == "text" || t.Codec == "tx3g") && t.Problems.Count == 0 && t.Samples.Count > 0) { tp.TextSubs.Add(t); p.Kept.Add("Sottotitoli " + t.Describe() + " come testo MP4 (tx3g)" + (t.Codec == "text" ? "; formattazione rimossa" : "")); }
                else p.Exclusions.Add("Sottotitoli " + t.Describe() + ": formato " + MTrack.CodecName(t.Codec) + " non trasferibile nell'MP4 compatibile (servirebbe OCR o il rendering nel video).");
            }
            foreach (MTrack t in mi.Media.Where(t => t.Kind == "data")) p.Exclusions.Add("Traccia di dati/metadati temporizzati #" + t.Id + " (" + (t.Handler.Length > 0 ? t.Handler : t.CodecTag) + "): non trasferita.");
            if (mi.Chapters.Count > 0)
            {
                if (mi.ChaptersOrdered) p.Exclusions.Add("Capitoli ordinati/collegati: non trasferiti.");
                else { p.Chapters = mi.Chapters.OrderBy(x => x.StartNs).ToList(); p.Kept.Add("Capitoli: " + p.Chapters.Count + " (con i nomi)"); }
            }
            p.Exclusions.AddRange(mi.Losses);
            if (mi.Attachments > 0) p.Exclusions.Add("Allegati Matroska (" + mi.Attachments + "): non copiati.");
            if (mi.HasGlobalTags || mi.Title.Length > 0) p.Exclusions.Add("Titolo e tag descrittivi globali: non copiati.");
            if (pvt != null && (pvt.Color.Mastering != null || pvt.Color.MaxCll >= 0) && hdrWhy == null) p.Exclusions.Add("Metadati di mastering/luminanza della traccia video: non copiati nel file ricodificato.");
            p.Limits.Add("Ricodifica con perdita: usa la copia senza perdita per l'archivio. Il preset e' pensato per la massima compatibilita', non per la qualita' massima.");
            p.Limits.Add("Codificatore H.264/AAC di Windows Media Foundation di questo PC; il risultato viene decodificato di nuovo per prova, ma la riproduzione su uno specifico televisore o telefono non e' certificata.");
            long secs = (long)Math.Max(1, mi.DurationSec > 0 ? mi.DurationSec : tp.Duration100ns / 1e7);
            p.EstimatedBytes = secs * (VideoBitrate(tp.OutWidth, tp.OutHeight, fps) + tp.Audio.Count * AacBytesPerSec * 8L) / 8 * 2 + (4 << 20);
            return p;
        }


        public static long VideoBitrate(int w, int h, double fps)
        {
            if (fps <= 0 || fps > 120) fps = 30;
            double br = w * (double)h * fps * 0.1;
            return (long)Math.Max(800000, Math.Min(10000000, br));
        }

        static TranscodePlan ProbeMf(string path)
        {
            TranscodePlan tp = new TranscodePlan();
            Mf.Startup();
            IMFSourceReader r = null;
            try
            {
                r = Mf.OpenReader(path, true);
                tp.Duration100ns = Mf.Duration(r);
                for (int i = 0; i < 64; i++)
                {
                    object o; int hr = r.GetNativeMediaType(i, 0, out o);
                    if (hr == Mf.MF_E_INVALIDSTREAMNUMBER) break;
                    if (hr < 0) continue;
                    IMFAttributes t = (IMFAttributes)o;
                    MfStream s = new MfStream { Index = i };
                    Guid major = Mf.Gd(t, Mf.MT_MAJOR_TYPE);
                    s.Major = major == Mf.Video ? "video" : major == Mf.Audio ? "audio" : "altro";
                    s.Subtype = Mf.Gd(t, Mf.MT_SUBTYPE); s.SubtypeName = Mf.SubtypeName(s.Subtype);
                    if (s.Major == "video")
                    {
                        Mf.Pair(t, Mf.MT_FRAME_SIZE, out s.Width, out s.Height);
                        Mf.Pair(t, Mf.MT_FRAME_RATE, out s.FpsNum, out s.FpsDen);
                        int pn, pd; Mf.Pair(t, Mf.MT_PIXEL_ASPECT_RATIO, out pn, out pd); if (pn > 0 && pd > 0) { s.ParNum = pn; s.ParDen = pd; }
                        s.Interlace = Mf.U32(t, Mf.MT_INTERLACE_MODE); s.Rotation = Math.Max(0, Mf.U32(t, Mf.MT_VIDEO_ROTATION, 0)); s.Transfer = Mf.U32(t, Mf.MT_TRANSFER_FUNCTION);
                    }
                    else if (s.Major == "audio") { s.Channels = Mf.U32(t, Mf.MT_AUDIO_NUM_CHANNELS, 0); s.Rate = Mf.U32(t, Mf.MT_AUDIO_SAMPLES_PER_SECOND, 0); s.Bits = Mf.U32(t, Mf.MT_AUDIO_BITS_PER_SAMPLE, 0); }
                    Mf.Release(o);
                    // prova effettiva: il decodificatore accetta l'uscita non compressa?
                    if (s.Major == "video" || s.Major == "audio")
                    {
                        IMFAttributes want = Mf.NewType();
                        Mf.SetGd(want, Mf.MT_MAJOR_TYPE, s.Major == "video" ? Mf.Video : Mf.Audio);
                        Mf.SetGd(want, Mf.MT_SUBTYPE, s.Major == "video" ? Mf.NV12 : Mf.PCM);
                        if (s.Major == "audio") Mf.SetU32(want, Mf.MT_AUDIO_BITS_PER_SAMPLE, 16);
                        int h2 = r.SetCurrentMediaType(i, IntPtr.Zero, want);
                        s.Decodable = h2 >= 0;
                        if (h2 < 0) s.DecodeError = "HRESULT 0x" + h2.ToString("X8") + (Mf.Describe(h2).Length > 0 ? " " + Mf.Describe(h2) : "");
                        Mf.Release(want);
                    }
                    tp.Streams.Add(s);
                }
                // prova reale: decodificare i primi campioni di ogni stream accettato (un tipo accettato non basta:
                // es. VP9/Opus con dati non validi o decodificatore non funzionante)
                // ogni stream e' provato da solo, con un lettore nuovo, cosi' l'errore di uno non nasconde l'esito dell'altro
                foreach (MfStream x in tp.Streams.Where(y => y.Decodable).ToList())
                {
                    string err = ProbeDecode(path, x);
                    if (err != null) { x.Decodable = false; x.DecodeError = err; }
                }
            }
            finally { Mf.Release(r); Mf.Shutdown(); }
            return tp;
        }

        // SPS HEVC dal record hvcC (primo NAL di tipo 33), con VUI. null se assente o illeggibile.
        public static HevcSps SpsFromHvcc(byte[] c)
        {
            try
            {
                if (c == null || c.Length < 23) return null;
                int p = 23, n = c[22];
                for (int a = 0; a < n && p + 3 <= c.Length; a++)
                {
                    int type = c[p] & 0x3F, cnt = (c[p + 1] << 8) | c[p + 2]; p += 3;
                    for (int k = 0; k < cnt && p + 2 <= c.Length; k++)
                    {
                        int len = (c[p] << 8) | c[p + 1]; p += 2;
                        if (p + len > c.Length) return null;
                        if (type == 33) { byte[] nal = new byte[len]; Buffer.BlockCopy(c, p, nal, 0, len); return Hevc.ParseSps(nal); }
                        p += len;
                    }
                }
            }
            catch { }
            return null;
        }

        // Motivo di blocco per video HDR (o di trasferimento non determinabile), da contenitore, SPS (VUI) e Media Foundation.
        // Mai una conversione HDR -> SDR silenziosa: senza tone mapping il preset si ferma.
        static string HdrReason(MfStream v, MTrack pvt)
        {
            HevcSps sps = pvt != null && pvt.Codec == "hevc" ? SpsFromHvcc(pvt.Config) : null;
            int vuiTr = sps != null && sps.ColourDescription ? sps.Transfer : -1;
            bool dovi = pvt != null && pvt.DoviBox.Length > 0;
            bool contHdr = pvt != null && pvt.Color.IsHdr, vuiHdr = vuiTr == 16 || vuiTr == 18, mfHdr = v != null && (v.Transfer == 15 || v.Transfer == 16);
            if (contHdr || vuiHdr || mfHdr || dovi)
            {
                string src = contHdr ? pvt.Color.Describe() : vuiHdr ? "trasferimento " + (vuiTr == 16 ? "PQ" : "HLG") + " dichiarato nel flusso video (SPS)" : mfHdr ? "trasferimento PQ/HLG segnalato da Media Foundation" : "Dolby Vision";
                return "Video HDR" + (dovi ? "/Dolby Vision" : "") + " (" + src + "): la conversione in SDR richiede un tone mapping che questa beta non implementa. Nessuna conversione silenziosa in SDR: usa la copia senza perdita.";
            }
            bool hevc = (pvt != null && pvt.Codec == "hevc") || (v != null && v.Subtype == Mf.HEVC);
            int bits = Math.Max(pvt != null ? pvt.Color.BitsPerChannel : -1, sps != null ? sps.BitDepthLuma : -1);
            bool known = (pvt != null && pvt.Color.Transfer >= 0) || vuiTr >= 0 || (v != null && v.Transfer > 0);
            if ((hevc || bits > 8) && !known)
                return "Video " + (hevc ? "HEVC" : bits + " bit") + " senza indicazione del trasferimento (SDR o HDR non determinabile): bloccato per non trasformare in silenzio un HDR in SDR.";
            return null;
        }

        // Decodifica i primi campioni di uno stream (video: 3 frame, audio: 3 blocchi). Ritorna null se riuscita.
        static string ProbeDecode(string path, MfStream s)
        {
            IMFSourceReader r = null;
            try
            {
                r = Mf.OpenReader(path, true);
                r.SetStreamSelection(Mf.ALL_STREAMS, false);
                IMFAttributes want = Mf.NewType();
                Mf.SetGd(want, Mf.MT_MAJOR_TYPE, s.Major == "video" ? Mf.Video : Mf.Audio);
                Mf.SetGd(want, Mf.MT_SUBTYPE, s.Major == "video" ? Mf.NV12 : Mf.PCM);
                if (s.Major == "audio") Mf.SetU32(want, Mf.MT_AUDIO_BITS_PER_SAMPLE, 16);
                int hr = r.SetCurrentMediaType(s.Index, IntPtr.Zero, want);
                Mf.Release(want);
                if (hr < 0) return "tipo di uscita rifiutato (HRESULT 0x" + hr.ToString("X8") + ")";
                r.SetStreamSelection(s.Index, true);
                int got = 0;
                for (int k = 0; k < 300 && got < 3; k++)
                {
                    int si, fl; long ts; IMFSample smp;
                    hr = r.ReadSample(s.Index, 0, out si, out fl, out ts, out smp);
                    if (hr < 0) return "nessun campione decodificato nella prova iniziale (HRESULT 0x" + hr.ToString("X8") + (Mf.Describe(hr).Length > 0 ? " " + Mf.Describe(hr) : "") + ")";
                    if (smp != null) { if (Mf.SampleBytes(smp).Length > 0) got++; Mf.Release(smp); }
                    if ((fl & Mf.READERF_ERROR) != 0) return "errore del lettore nella prova iniziale";
                    if ((fl & Mf.READERF_ENDOFSTREAM) != 0) break;
                }
                return got > 0 ? null : "nessun campione decodificato nella prova iniziale";
            }
            catch (Exception ex) { return "prova di decodifica fallita: " + ex.Message; }
            finally { Mf.Release(r); }
        }

        // Flussi presenti nel contenitore ma non esposti da Media Foundation (es. sottotitoli DVB/teletext nei TS):
        // vanno elencati come esclusi, mai persi in silenzio.
        static List<string> ForeignStreams(MediaInfo mi, TranscodePlan tp)
        {
            List<string> r = new List<string>();
            if (mi.Container == "ts" || mi.Container == "m2ts")
            {
                List<int[]> es = TsStreams(mi.Path, mi.Container == "m2ts" ? 192 : 188);
                int mv = tp.Streams.Count(s => s.Major == "video"), ma = tp.Streams.Count(s => s.Major == "audio");
                int tv = es.Count(e => IsTsVideo(e[1])), ta = es.Count(e => IsTsAudio(e[1], e[2]));
                foreach (int[] e in es.Where(e => !IsTsVideo(e[1]) && !IsTsAudio(e[1], e[2])))
                    r.Add("Flusso TS PID 0x" + e[0].ToString("X4") + " (tipo 0x" + e[1].ToString("X2") + (e[2] == 0x59 ? ", sottotitoli DVB" : e[2] == 0x56 ? ", teletext" : e[1] == 0x90 ? ", sottotitoli PGS" : "") + "): non convertito.");
                if (ta > ma) r.Add((ta - ma) + " flusso/i audio del TS non esposti da Media Foundation: non convertiti.");
                if (tv > mv) r.Add((tv - mv) + " flusso/i video del TS non esposti da Media Foundation: non convertiti.");
            }
            else if (mi.Container == "avi")
            {
                List<string> types = AviStreams(mi.Path);
                int mv = tp.Streams.Count(s => s.Major == "video"), ma = tp.Streams.Count(s => s.Major == "audio");
                int av = types.Count(x => x == "vids"), aa = types.Count(x => x == "auds");
                if (aa > ma) r.Add((aa - ma) + " flusso/i audio dell'AVI non esposti da Media Foundation: non convertiti.");
                if (av > mv) r.Add((av - mv) + " flusso/i video dell'AVI non esposti da Media Foundation: non convertiti.");
                foreach (string x in types.Where(x => x != "vids" && x != "auds")) r.Add("Flusso AVI di tipo '" + x + "': non convertito.");
            }
            else
            {
                int mv = tp.Streams.Count(s => s.Major == "video"), ma = tp.Streams.Count(s => s.Major == "audio");
                int pv = mi.Media.Count(t => t.Kind == "video"), pa = mi.Media.Count(t => t.Kind == "audio");
                if (pa > ma) r.Add((pa - ma) + " traccia/e audio del contenitore non esposte da Media Foundation: non convertite.");
                if (pv > mv) r.Add((pv - mv) + " traccia/e video del contenitore non esposte da Media Foundation: non convertite.");
            }
            return r;
        }

        static bool IsTsVideo(int st) { return st == 0x01 || st == 0x02 || st == 0x1B || st == 0x24 || st == 0xEA || st == 0x10; }
        static bool IsTsAudio(int st, int desc) { return st == 0x03 || st == 0x04 || st == 0x0F || st == 0x11 || st == 0x81 || st == 0x87 || st == 0x80 || st == 0x82 || st == 0x83 || st == 0x84 || st == 0x85 || st == 0x86 || st == 0xA1 || st == 0xA2 || (st == 0x06 && (desc == 0x6A || desc == 0x7A || desc == 0x7B)); }

        // PMT del primo programma: {PID, stream_type, primo descrittore significativo}
        public static List<int[]> TsStreams(string path, int pkt)
        {
            List<int[]> r = new List<int[]>();
            int off = pkt == 192 ? 4 : 0;
            byte[] buf = new byte[pkt * 20000];
            int n;
            using (FileStream fs = PathUtil.OpenSource(path, 1 << 16)) { n = 0; while (n < buf.Length) { int k = fs.Read(buf, n, buf.Length - n); if (k <= 0) break; n += k; } }
            int pmtPid = -1;
            for (int pass = 0; pass < 2; pass++)
                for (int p = 0; p + pkt <= n; p += pkt)
                {
                    int q = p + off;
                    if (buf[q] != 0x47) break;
                    int pid = ((buf[q + 1] & 0x1F) << 8) | buf[q + 2];
                    bool pusi = (buf[q + 1] & 0x40) != 0;
                    int afc = (buf[q + 3] >> 4) & 3;
                    int x = q + 4; if (afc == 2) continue; if (afc == 3) x += 1 + buf[x];
                    if (!pusi || x >= q + 188) continue;
                    x += 1 + buf[x];   // pointer_field
                    if (x + 8 >= q + 188) continue;
                    if (pass == 0 && pid == 0 && buf[x] == 0)
                    {
                        int secLen = ((buf[x + 1] & 0x0F) << 8) | buf[x + 2];
                        for (int i = x + 8; i + 4 <= x + 3 + secLen - 4 && i + 4 <= q + 188; i += 4)
                        {
                            int prog = (buf[i] << 8) | buf[i + 1];
                            if (prog != 0) { pmtPid = ((buf[i + 2] & 0x1F) << 8) | buf[i + 3]; break; }
                        }
                        if (pmtPid >= 0) break;
                    }
                    if (pass == 1 && pid == pmtPid && buf[x] == 2)
                    {
                        int secLen = ((buf[x + 1] & 0x0F) << 8) | buf[x + 2];
                        int end = Math.Min(x + 3 + secLen - 4, q + 188);
                        int pil = ((buf[x + 10] & 0x0F) << 8) | buf[x + 11];
                        int i = x + 12 + pil;
                        while (i + 5 <= end)
                        {
                            int st = buf[i], epid = ((buf[i + 1] & 0x1F) << 8) | buf[i + 2], esl = ((buf[i + 3] & 0x0F) << 8) | buf[i + 4];
                            int desc = 0;
                            for (int d = i + 5; d + 2 <= i + 5 + esl && d + 2 <= end; d += 2 + buf[d + 1])
                                if (buf[d] == 0x59 || buf[d] == 0x56 || buf[d] == 0x6A || buf[d] == 0x7A || buf[d] == 0x7B) { desc = buf[d]; break; }
                            r.Add(new[] { epid, st, desc });
                            i += 5 + esl;
                        }
                        return r;
                    }
                }
            return r;
        }

        static List<string> AviStreams(string path)
        {
            List<string> r = new List<string>();
            byte[] b = new byte[1 << 16]; int n;
            using (FileStream fs = PathUtil.OpenSource(path, 1 << 16)) { n = 0; while (n < b.Length) { int k = fs.Read(b, n, b.Length - n); if (k <= 0) break; n += k; } }
            for (int i = 12; i + 12 <= n; i++)
                if (b[i] == 's' && b[i + 1] == 't' && b[i + 2] == 'r' && b[i + 3] == 'h') { r.Add(Encoding.ASCII.GetString(b, i + 8, 4)); i += 8; }
            return r;
        }

        // ------------------------------------------------------------------ esecuzione
        public static void Run(ConvPlan plan, string outFile, string tempDir, ConvResult R, CancelFlag c, JobState st)
        {
            TranscodePlan tp = (TranscodePlan)plan.Transcode;
            string mfOut = Path.Combine(tempDir, "media-foundation.mp4");
            Tools.Phase(st, "Ricodifica H.264 + AAC con Windows Media Foundation", 1);
            long origin = 0;
            Dictionary<int, long> counts = Mta.Run(() => Encode(plan.Info.Path, mfOut, tp, c, st, out origin));
            if (c.IsCancelled) throw new OperationCancelled();
            Tools.Log(st, "Media Foundation: " + string.Join(", ", counts.Select(kv => "stream " + kv.Key + " = " + kv.Value + " campioni").ToArray()));
            Tools.Phase(st, "Rimux MP4 con lingue, rotazione, sottotitoli e capitoli", 82);
            MediaInfo enc = IsoReader.Read(mfOut);
            List<OutTrack> outs = new List<OutTrack>();
            List<MTrack> encTracks = enc.Media.Where(t => t.Kind == "video" || t.Kind == "audio").ToList();
            MTrack ev = encTracks.FirstOrDefault(t => t.Kind == "video");
            if (ev == null) throw new InvalidDataException("Media Foundation non ha prodotto la traccia video");
            List<MTrack> ea = encTracks.Where(t => t.Kind == "audio").ToList();
            if (ea.Count != tp.Audio.Count) throw new InvalidDataException("Media Foundation ha prodotto " + ea.Count + " tracce audio invece di " + tp.Audio.Count);
            outs.Add(FromEncoded(ev, mfOut, tp.Video.Parsed, true));
            OutTrack vo = outs[0];
            if (tp.Rotation > 0) vo.Matrix = Rot.ToMatrix(tp.Rotation, ev.Width, ev.Height);
            for (int i = 0; i < ea.Count; i++) { OutTrack a = FromEncoded(ea[i], mfOut, tp.Audio[i].Parsed, i == 0); a.AlternateGroup = 1; outs.Add(a); }
            double originSec = origin / 1e7;
            foreach (MTrack s in tp.TextSubs) outs.Add(TextTrack(s, plan.Info, originSec));
            List<MChapter> chapters = plan.Chapters.Select(x => new MChapter { StartNs = Math.Max(0, x.StartNs - origin * 100), Name = x.Name }).ToList();
            Mp4Out.Write(outFile, outs, chapters, c, f => { if (st != null) st.Progress = 82 + 6 * f; });
            foreach (OutTrack o in outs) R.TrackSummary.Add("Traccia " + o.OutId + ": " + o.SampleEntry + " " + MTrack.KindIt(o.Kind) + " [" + o.Lang + "]" + (o.Kind == "video" ? " " + o.Width + "x" + o.Height : o.Kind == "audio" ? " " + o.Channels + " canali " + o.SampleRate + " Hz" : "") + ", " + o.Samples.Count + " campioni");
            Tools.Phase(st, "Rilettura e verifica dell'MP4", 88);
            R.Checks.AddRange(Conv.VerifyMp4(outFile, outs, chapters, c, st, 88, 6));
            // controlli di compatibilita' del risultato
            MediaInfo fin = IsoReader.Read(outFile);
            MTrack fv = fin.Media.FirstOrDefault(t => t.Kind == "video");
            if (fv != null && fv.Config != null && fv.Config.Length >= 4)
            {
                int prof = fv.Config[1], level = fv.Config[3];
                bool ok = fv.Codec == "avc" && (prof == 66 || prof == 77 || prof == 100) && level <= 42;
                R.Checks.Add(new Check("Compatibilita'", "Video H.264 profilo/livello", "Baseline/Main/High, livello <= 4.2", ProfileName(prof) + " livello " + (level / 10.0).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture), ok ? CheckStatus.OK : CheckStatus.NonConforme));
                R.Checks.Add(new Check("Compatibilita'", "Risoluzione", "<= 1920x1080 (o 1080x1920 in verticale)", fv.Width + "x" + fv.Height, Math.Max(fv.Width, fv.Height) <= 1920 && Math.Min(fv.Width, fv.Height) <= 1080 ? CheckStatus.OK : CheckStatus.NonConforme));
                R.Checks.Add(new Check("Compatibilita'", "Frame video codificati", counts.ContainsKey(tp.Video.Index) ? counts[tp.Video.Index].ToString() : "?", fv.Samples.Count.ToString(), counts.ContainsKey(tp.Video.Index) && counts[tp.Video.Index] == fv.Samples.Count ? CheckStatus.OK : CheckStatus.NonConforme, "frame decodificati dalla sorgente = frame nel file"));
            }
            else R.Checks.Add(new Check("Compatibilita'", "Video H.264", "presente", "assente", CheckStatus.NonConforme));
            foreach (MTrack fa in fin.Media.Where(t => t.Kind == "audio"))
            {
                int aot = fa.Config != null && fa.Config.Length > 0 ? fa.Config[0] >> 3 : -1;
                R.Checks.Add(new Check("Compatibilita'", "Audio traccia " + fa.Id, "AAC-LC, 1-2 canali", (aot == 2 ? "AAC-LC" : "tipo " + aot) + ", " + fa.Channels + " canali", aot == 2 && fa.Channels >= 1 && fa.Channels <= 2 ? CheckStatus.OK : CheckStatus.NonConforme));
            }
            double srcDur = plan.Info.DurationSec > 0 ? plan.Info.DurationSec : tp.Duration100ns / 1e7;
            double outDur = fv != null ? fv.DurationSec : 0;
            if (srcDur > 0) R.Checks.Add(new Check("Compatibilita'", "Durata del video", srcDur.ToString("0.00") + " s (sorgente)", outDur.ToString("0.00") + " s", Math.Abs(srcDur - outDur) <= Math.Max(0.5, srcDur * 0.01) ? CheckStatus.OK : CheckStatus.NonConforme, "tolleranza 0,5 s o 1%"));
            if (plan.Changes.Count > 0) R.Warnings.Add("Trasformazioni previste dal preset: " + string.Join(" | ", plan.Changes.ToArray()));
        }

        static string ProfileName(int p) { return p == 66 ? "Baseline" : p == 77 ? "Main" : p == 100 ? "High" : "profilo " + p; }

        static OutTrack FromEncoded(MTrack t, string path, MTrack parsed, bool first)
        {
            OutTrack o = new OutTrack { Src = t, SrcPath = path, Kind = t.Kind, Codec = t.Codec, Timescale = t.Timescale, Width = t.Width, Height = t.Height, Channels = t.Channels, SampleRate = t.SampleRate, Config = t.Config };
            o.SampleEntry = t.Kind == "video" ? "avc1" : "mp4a";
            o.Lang = parsed != null && Lang.Valid3(parsed.Lang) ? parsed.Lang : "und";
            o.Name = parsed != null ? parsed.Name : "";
            o.Enabled = first; o.ParNum = t.ParNum; o.ParDen = t.ParDen; o.DisplayWidth = t.DisplayWidth; o.DisplayHeight = t.DisplayHeight;
            o.Color = t.Color;
            foreach (MSample s in t.Samples) o.Samples.Add(new OSample { Dts = s.Dts, Cto = s.Cto, Dur = s.Dur, Key = s.Key, SrcPos = s.Pos, SrcSize = s.Size });
            o.RawEdits = t.Edits.Select(e => new[] { (long)Math.Round(e[0] * (double)Mp4Out.MovieTimescale / t.MovieTimescale), e[1], e[2] }).ToList();
            return o;
        }

        // Sottotitoli di testo (SRT in MKV o tx3g in MP4) -> tx3g contiguo sulla timeline del file ricodificato.
        static OutTrack TextTrack(MTrack t, MediaInfo mi, double originSec)
        {
            OutTrack o = new OutTrack { Src = t, SrcPath = mi.Path, Kind = "subtitle", Codec = "tx3g", SampleEntry = "tx3g", Timescale = 1000, Lang = Lang.Valid3(t.Lang) ? t.Lang : "und", Name = t.Name, Forced = t.Forced, AlternateGroup = 2, Enabled = t.Default };
            bool iso = mi.Container == "mp4" || mi.Container == "mov";
            double offset = 0; long mediaStart = 0;
            if (iso && t.Edits.Count > 0) { int i = 0; if (t.Edits[0][1] == -1) { offset = t.Edits[0][0] / (double)t.MovieTimescale; i = 1; } if (i < t.Edits.Count) mediaStart = t.Edits[i][1]; }
            List<long[]> ev = new List<long[]>(); List<string> tx = new List<string>();
            using (FileStream fs = PathUtil.OpenSource(mi.Path, 1 << 16))
                foreach (MSample s in t.Samples)
                {
                    byte[] d = Conv.ReadAt(fs, s.Pos, s.Size, iso ? null : t.StripHeader);
                    string text = iso ? (d.Length >= 2 ? IsoReader.DecodeText(d, 2, Math.Min(BE.U16(d, 0), d.Length - 2)) : "") : Conv.CleanSrt(Encoding.UTF8.GetString(d)).TrimEnd('\n', '\0');
                    if (text.Length == 0) continue;
                    double start = (s.Pts - mediaStart) / (double)t.Timescale + offset - originSec;
                    ev.Add(new[] { (long)Math.Round(start * 1000), Math.Max(1, (long)Math.Round(s.Dur * 1000.0 / t.Timescale)) }); tx.Add(text);
                }
            long cur = 0;
            for (int i = 0; i < ev.Count; i++)
            {
                long st = Math.Max(cur, ev[i][0]), en = ev[i][0] + ev[i][1];
                if (i + 1 < ev.Count && en > ev[i + 1][0]) en = ev[i + 1][0];
                if (en <= st) continue;
                if (st > cur) o.Samples.Add(new OSample { Dts = cur, Dur = st - cur, Key = true, Inline = Mp4Out.TextSample("") });
                o.Samples.Add(new OSample { Dts = st, Dur = en - st, Key = true, Inline = Mp4Out.TextSample(tx[i]) });
                cur = en;
            }
            if (o.Samples.Count == 0) o.Samples.Add(new OSample { Dts = 0, Dur = 1, Key = true, Inline = Mp4Out.TextSample("") });
            return o;
        }

        // Decodifica con il Source Reader e codifica con il Sink Writer; ritorna i campioni scritti per stream sorgente.
        static Dictionary<int, long> Encode(string src, string dst, TranscodePlan tp, CancelFlag c, JobState st, out long origin)
        {
            Dictionary<int, long> counts = new Dictionary<int, long>();
            origin = 0;
            Mf.Startup();
            IMFSourceReader r = null; IMFSinkWriter w = null;
            bool finalized = false;
            try
            {
                r = Mf.OpenReader(src, true);
                Mf.Check(r.SetStreamSelection(Mf.ALL_STREAMS, false), "SetStreamSelection");
                List<MfStream> sel = new List<MfStream> { tp.Video }; sel.AddRange(tp.Audio);
                Dictionary<int, int> sink = new Dictionary<int, int>();
                w = Mf.OpenMp4Writer(dst);
                double fps = tp.Video.FpsDen > 0 ? tp.Video.FpsNum / (double)tp.Video.FpsDen : 0;
                foreach (MfStream s in sel)
                {
                    Mf.Check(r.SetStreamSelection(s.Index, true), "selezione dello stream " + s.Index);
                    IMFAttributes want = Mf.NewType();
                    if (s.Major == "video")
                    {
                        Mf.SetGd(want, Mf.MT_MAJOR_TYPE, Mf.Video); Mf.SetGd(want, Mf.MT_SUBTYPE, Mf.NV12);
                        bool swap = tp.PixelRotation == 90 || tp.PixelRotation == 270;
                        Mf.SetPair(want, Mf.MT_FRAME_SIZE, swap ? tp.OutHeight : tp.OutWidth, swap ? tp.OutWidth : tp.OutHeight);
                        // il lettore di Media Foundation applica ai pixel la rotazione dichiarata dalla sorgente (MF_MT_VIDEO_ROTATION):
                        // si chiede esplicitamente l'immagine dritta e nel file non si scrive alcuna matrice (niente doppia rotazione)
                        if (tp.PixelRotation > 0) Mf.SetU32(want, Mf.MT_VIDEO_ROTATION, 0);
                        if (tp.Deinterlace) Mf.SetU32(want, Mf.MT_INTERLACE_MODE, 2);
                    }
                    else
                    {
                        Mf.SetGd(want, Mf.MT_MAJOR_TYPE, Mf.Audio); Mf.SetGd(want, Mf.MT_SUBTYPE, Mf.PCM);
                        Mf.SetU32(want, Mf.MT_AUDIO_BITS_PER_SAMPLE, 16);
                        Mf.SetU32(want, Mf.MT_AUDIO_NUM_CHANNELS, tp.AudioChannels[s.Index]);
                        Mf.SetU32(want, Mf.MT_AUDIO_SAMPLES_PER_SECOND, tp.AudioRates[s.Index]);
                    }
                    int hr = r.SetCurrentMediaType(s.Index, IntPtr.Zero, want);
                    if (hr < 0 && s.Major == "audio")
                    {
                        // alcuni decodificatori non fanno downmix/ricampionamento: si chiede solo PCM e si controlla il risultato
                        IMFAttributes w2 = Mf.NewType(); Mf.SetGd(w2, Mf.MT_MAJOR_TYPE, Mf.Audio); Mf.SetGd(w2, Mf.MT_SUBTYPE, Mf.PCM); Mf.SetU32(w2, Mf.MT_AUDIO_BITS_PER_SAMPLE, 16);
                        hr = r.SetCurrentMediaType(s.Index, IntPtr.Zero, w2);
                    }
                    Mf.Check(hr, "uscita non compressa dello stream " + s.Index + " (" + s.SubtypeName + ")");
                    object cur; Mf.Check(r.GetCurrentMediaType(s.Index, out cur), "GetCurrentMediaType");
                    IMFAttributes ct = (IMFAttributes)cur;
                    IMFAttributes outT = Mf.NewType();
                    if (s.Major == "video")
                    {
                        int cw, ch; Mf.Pair(ct, Mf.MT_FRAME_SIZE, out cw, out ch);
                        int ew = tp.PixelRotation == 90 || tp.PixelRotation == 270 ? tp.OutHeight : tp.OutWidth, eh = tp.PixelRotation == 90 || tp.PixelRotation == 270 ? tp.OutWidth : tp.OutHeight;
                        if (cw != ew || ch != eh) throw new InvalidOperationException("Media Foundation ha fornito " + cw + "x" + ch + " invece di " + ew + "x" + eh);
                        int fn, fd; Mf.Pair(ct, Mf.MT_FRAME_RATE, out fn, out fd);
                        if (fn <= 0 || fd <= 0) { fn = tp.Video.FpsNum > 0 ? tp.Video.FpsNum : 30; fd = tp.Video.FpsDen > 0 ? tp.Video.FpsDen : 1; Mf.SetPair(ct, Mf.MT_FRAME_RATE, fn, fd); }
                        Mf.SetGd(outT, Mf.MT_MAJOR_TYPE, Mf.Video); Mf.SetGd(outT, Mf.MT_SUBTYPE, Mf.H264);
                        Mf.SetU32(outT, Mf.MT_AVG_BITRATE, (int)VideoBitrate(cw, ch, fn / (double)fd));
                        Mf.SetU32(outT, Mf.MT_INTERLACE_MODE, 2);
                        Mf.SetPair(outT, Mf.MT_FRAME_SIZE, cw, ch); Mf.SetPair(outT, Mf.MT_FRAME_RATE, fn, fd);
                        Mf.SetPair(outT, Mf.MT_PIXEL_ASPECT_RATIO, tp.Video.ParNum, tp.Video.ParDen);
                        Mf.SetU32(outT, Mf.MT_MPEG2_PROFILE, 100);
                        Mf.SetU32(ct, Mf.MT_INTERLACE_MODE, 2);
                        Mf.SetU32(ct, Mf.MT_VIDEO_ROTATION, 0);   // altrimenti il Sink Writer inserisce un video processor che ruota i pixel
                        Mf.SetPair(ct, Mf.MT_PIXEL_ASPECT_RATIO, tp.Video.ParNum, tp.Video.ParDen);
                    }
                    else
                    {
                        int ch = Mf.U32(ct, Mf.MT_AUDIO_NUM_CHANNELS, 0), rate = Mf.U32(ct, Mf.MT_AUDIO_SAMPLES_PER_SECOND, 0);
                        if (ch < 1 || ch > 2) throw new InvalidOperationException("il decodificatore audio di Windows non fornisce il downmix stereo per lo stream " + s.Index + " (" + ch + " canali)");
                        if (rate != 44100 && rate != 48000) throw new InvalidOperationException("frequenza " + rate + " Hz non accettata dal codificatore AAC di Windows (stream " + s.Index + ")");
                        Mf.SetGd(outT, Mf.MT_MAJOR_TYPE, Mf.Audio); Mf.SetGd(outT, Mf.MT_SUBTYPE, Mf.AAC);
                        Mf.SetU32(outT, Mf.MT_AUDIO_BITS_PER_SAMPLE, 16); Mf.SetU32(outT, Mf.MT_AUDIO_SAMPLES_PER_SECOND, rate);
                        Mf.SetU32(outT, Mf.MT_AUDIO_NUM_CHANNELS, ch); Mf.SetU32(outT, Mf.MT_AUDIO_AVG_BYTES_PER_SECOND, AacBytesPerSec);
                    }
                    int si; Mf.Check(w.AddStream(outT, out si), "codificatore per lo stream " + s.Index);
                    Mf.Check(w.SetInputMediaType(si, ct, null), "ingresso del codificatore per lo stream " + s.Index);
                    sink[s.Index] = si; counts[s.Index] = 0;
                    Mf.Release(want); Mf.Release(outT); Mf.Release(cur);
                }
                Mf.Check(w.BeginWriting(), "BeginWriting");
                HashSet<int> ended = new HashSet<int>();
                // prima lettura: origine comune = minimo dei primi timestamp di ogni stream
                List<object[]> pending = new List<object[]>();
                Dictionary<int, long> firstTs = new Dictionary<int, long>();
                bool originSet = false;
                long dur = tp.Duration100ns;
                long lastVideoDur = fps > 0 ? (long)(1e7 / fps) : 333333;
                while (ended.Count < sel.Count)
                {
                    if (c.IsCancelled) throw new OperationCancelled();
                    int si, flags; long ts; IMFSample s;
                    Mf.Check(r.ReadSample(Mf.ALL_STREAMS, 0, out si, out flags, out ts, out s), "lettura/decodifica");
                    if ((flags & Mf.READERF_ERROR) != 0) throw new InvalidOperationException("errore di decodifica nello stream " + si);
                    if ((flags & Mf.READERF_CURRENTTYPECHANGED) != 0 && si == tp.Video.Index)
                    {
                        object nt; r.GetCurrentMediaType(si, out nt); int nw, nh; Mf.Pair((IMFAttributes)nt, Mf.MT_FRAME_SIZE, out nw, out nh); Mf.Release(nt);
                        if (nw != tp.OutWidth || nh != tp.OutHeight) throw new InvalidOperationException("il formato video cambia a meta' file (" + nw + "x" + nh + "): non supportato");
                    }
                    if (s != null)
                    {
                        if (!originSet)
                        {
                            if (!firstTs.ContainsKey(si)) firstTs[si] = ts;
                            pending.Add(new object[] { si, ts, s });
                            if (firstTs.Count >= sel.Count - ended.Count || pending.Count > 500)
                            {
                                origin = firstTs.Values.Min(); originSet = true;
                                foreach (object[] pe in pending) { WriteOne(w, sink, counts, (int)pe[0], (long)pe[1], (IMFSample)pe[2], origin, tp.Video.Index, ref lastVideoDur); Mf.Release(pe[2]); }
                                pending.Clear();
                            }
                        }
                        else { WriteOne(w, sink, counts, si, ts, s, origin, tp.Video.Index, ref lastVideoDur); Mf.Release(s); }
                        if (st != null && dur > 0 && si == tp.Video.Index) st.Progress = 1 + 80 * Math.Max(0, Math.Min(1, (ts - origin) / (double)dur));
                    }
                    else if ((flags & Mf.READERF_STREAMTICK) != 0 && originSet && sink.ContainsKey(si)) w.SendStreamTick(sink[si], Math.Max(0, ts - origin));
                    if ((flags & Mf.READERF_ENDOFSTREAM) != 0) ended.Add(si);
                }
                if (!originSet)
                {
                    origin = firstTs.Count > 0 ? firstTs.Values.Min() : 0;
                    foreach (object[] pe in pending) { WriteOne(w, sink, counts, (int)pe[0], (long)pe[1], (IMFSample)pe[2], origin, tp.Video.Index, ref lastVideoDur); Mf.Release(pe[2]); }
                }
                if (c.IsCancelled) throw new OperationCancelled();
                if (counts[tp.Video.Index] == 0) throw new InvalidOperationException("nessun frame video decodificato");
                Mf.Check(w.DoFinalize(), "chiusura del file MP4 di Media Foundation");
                finalized = true;
            }
            finally
            {
                // annullamento o errore: il writer viene rilasciato senza Finalize, il file parziale resta nel temporaneo (poi rimosso)
                if (!finalized && w != null) { }
                Mf.Release(w); Mf.Release(r);
                Mf.Shutdown();
            }
            return counts;
        }

        static void WriteOne(IMFSinkWriter w, Dictionary<int, int> sink, Dictionary<int, long> counts, int si, long ts, IMFSample s, long origin, int videoIndex, ref long lastVideoDur)
        {
            if (!sink.ContainsKey(si)) return;
            long t = ts - origin;
            if (t < 0) t = 0;
            s.SetSampleTime(t);
            long d; if (s.GetSampleDuration(out d) < 0 || d <= 0) { if (si == videoIndex) s.SetSampleDuration(lastVideoDur); } else if (si == videoIndex) lastVideoDur = d;
            Mf.Check(w.WriteSample(sink[si], s), "codifica dello stream " + si);
            counts[si]++;
        }
    }

    // Prova di decodifica del file prodotto con Media Foundation (nessuna scrittura).
    public static class MfCheck
    {
        public static string Decode(string path, double seconds, CancelFlag c)
        {
            string why;
            if (!Mf.Available(out why)) return "NON ESEGUITA: " + why;
            try { return Mta.Run(() => DecodeMta(path, seconds, c)); }
            catch (OperationCancelled) { throw; }
            catch (Exception ex) { return "NON DECODIFICATO: " + ex.Message; }
        }

        static string DecodeMta(string path, double seconds, CancelFlag c)
        {
            Mf.Startup();
            IMFSourceReader r = null;
            try
            {
                // l'URL deve avere un'estensione nota a Media Foundation: il temporaneo e' conversione.mkv / .mp4
                r = Mf.OpenReader(path, true);
                List<int> ok = new List<int>(); List<string> fail = new List<string>(); Dictionary<int, string> kind = new Dictionary<int, string>();
                for (int i = 0; i < 64; i++)
                {
                    object o; int hr = r.GetNativeMediaType(i, 0, out o);
                    if (hr == Mf.MF_E_INVALIDSTREAMNUMBER) break;
                    if (hr < 0) continue;
                    IMFAttributes t = (IMFAttributes)o;
                    Guid major = Mf.Gd(t, Mf.MT_MAJOR_TYPE), sub = Mf.Gd(t, Mf.MT_SUBTYPE);
                    Mf.Release(o);
                    if (major != Mf.Video && major != Mf.Audio) { r.SetStreamSelection(i, false); continue; }
                    IMFAttributes want = Mf.NewType();
                    Mf.SetGd(want, Mf.MT_MAJOR_TYPE, major); Mf.SetGd(want, Mf.MT_SUBTYPE, major == Mf.Video ? Mf.NV12 : Mf.PCM);
                    hr = r.SetCurrentMediaType(i, IntPtr.Zero, want); Mf.Release(want);
                    string k = (major == Mf.Video ? "video " : "audio ") + Mf.SubtypeName(sub);
                    if (hr < 0) { fail.Add(k + " (decodificatore assente: 0x" + hr.ToString("X8") + ")"); r.SetStreamSelection(i, false); continue; }
                    r.SetStreamSelection(i, true); ok.Add(i); kind[i] = k;
                }
                if (ok.Count == 0) return "NON DECODIFICATO: nessuno stream decodificabile" + (fail.Count > 0 ? " - " + string.Join("; ", fail.ToArray()) : "");
                Dictionary<int, long> n = new Dictionary<int, long>(); foreach (int i in ok) n[i] = 0;
                HashSet<int> done = new HashSet<int>();
                long limit = seconds < 0 ? long.MaxValue : (long)(seconds * 1e7);
                while (done.Count < ok.Count)
                {
                    if (c != null && c.IsCancelled) throw new OperationCancelled();
                    int si, fl; long ts; IMFSample s;
                    int hr = r.ReadSample(Mf.ALL_STREAMS, 0, out si, out fl, out ts, out s);
                    if (hr < 0) return "NON DECODIFICATO: errore 0x" + hr.ToString("X8") + " dopo " + string.Join(", ", ok.Select(i => kind[i] + " " + n[i]).ToArray());
                    if ((fl & Mf.READERF_ERROR) != 0) return "NON DECODIFICATO: errore di decodifica";
                    if (s != null) { if (n.ContainsKey(si)) n[si]++; Mf.Release(s); if (ts > limit && n.ContainsKey(si)) { done.Add(si); r.SetStreamSelection(si, false); } }
                    if ((fl & Mf.READERF_ENDOFSTREAM) != 0) done.Add(si);
                }
                string res = string.Join(", ", ok.Select(i => kind[i] + ": " + n[i] + " unita' decodificate").ToArray());
                if (ok.Any(i => n[i] == 0)) return "NON DECODIFICATO: " + res;
                return "OK (" + (seconds < 0 ? "file intero" : "primi " + seconds + " s") + ") " + res + (fail.Count > 0 ? "; non decodificabili su questo PC: " + string.Join("; ", fail.ToArray()) : "");
            }
            finally { Mf.Release(r); Mf.Shutdown(); }
        }
    }
}

// Collaudo del convertitore di file video ("Converti file video"), eseguito sull'EXE compilato (riga di comando
// --converti / --analizza-file) con clip sintetiche non cifrate. Ogni coppia dichiarata ha almeno un caso riuscito;
// ci sono poi i casi negativi (cifrato, frammentato, non riconosciuto, troncato, HDR, consenso, annullamento).
// I test che dipendono da Media Foundation risultano SKIP (non PASS) se i componenti di Windows mancano.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows.Forms;
using Brs;

namespace BrsTest
{
    public static partial class Program
    {
        static List<KeyValuePair<string, Action<string>>> ConvTests()
        {
            return new List<KeyValuePair<string, Action<string>>>
            {
                Kv("conv-parametri-cli", T_ConvCliArgs),
                Kv("conv-mkv-copia-mp4", T_ConvMkvToMp4),
                Kv("conv-mkv-reale-copia-mkv", T_ConvMkvRealToMkv),
                Kv("conv-mkv-bframe-copia-mp4", T_ConvMkvBframesToMp4),
                Kv("conv-mp4-copia-mkv", T_ConvMp4ToMkv),
                Kv("conv-mp4-copia-mp4", T_ConvMp4ToMp4),
                Kv("conv-mov-ruotato-copia-mp4", T_ConvMovToMp4),
                Kv("conv-mov-copia-mkv", T_ConvMovToMkv),
                Kv("conv-mov-ruotato-copia-mkv-bloccata", T_ConvMovToMkvBlocked),
                Kv("conv-webm-copia-mkv", T_ConvWebmToMkv),
                Kv("conv-webm-copia-mp4-bloccata", T_ConvWebmToMp4Blocked),
                Kv("conv-webm-compatibile-non-decodificabile", T_ConvWebmCompatBlocked),
                Kv("conv-hdr-dv-copia-mp4-metadati", T_ConvHdrCopyMp4),
                Kv("conv-hdr-compatibile-bloccata", T_ConvHdrCompatBlocked),
                Kv("conv-consenso-pgs", T_ConvConsent),
                Kv("conv-estensione-diversa-dal-contenuto", T_ConvExtMismatch),
                Kv("conv-cifrato-rifiutato", T_ConvEncrypted),
                Kv("conv-frammentato-rifiutato", T_ConvFragmented),
                Kv("conv-non-riconosciuto", T_ConvUnknown),
                Kv("conv-mkv-troncato", T_ConvTruncated),
                Kv("conv-ts-copia-non-implementata", T_ConvTsCopyBlocked),
                Kv("conv-nessuna-sovrascrittura", T_ConvNoOverwrite),
                Kv("conv-annulla-copia", T_ConvCancelCopy),
                Kv("conv-compatibile-mp4", T_ConvCompatMp4),
                Kv("conv-compatibile-mkv-sottotitoli-capitoli", T_ConvCompatMkv),
                Kv("conv-compatibile-mov-rotazione", T_ConvCompatMov),
                Kv("conv-compatibile-ts-dvb", T_ConvCompatTs),
                Kv("conv-compatibile-m2ts", T_ConvCompatM2ts),
                Kv("conv-compatibile-avi", T_ConvCompatAvi),
                Kv("conv-compatibile-1440p-6canali", T_ConvCompatDownscale),
                Kv("conv-annulla-compatibile", T_ConvCancelCompat),
                Kv("conv-ui-scheda-converti", T_ConvUi),
            };
        }

        // ------------------------------------------------------------------ infrastruttura
        static string ConvExe { get { return Path.Combine(BuildDir, "BluRayRemuxStudio.exe"); } }

        static string ConvCfg(string d)
        {
            string cfg = Path.Combine(d, "config", "settings.json");
            Directory.CreateDirectory(Path.GetDirectoryName(cfg));
            if (!File.Exists(cfg)) NewSettings(d).Save(cfg);
            return cfg;
        }

        class CliOut
        {
            public string Text = ""; public int Exit = -1; public string File = "";
            public override string ToString() { return Text; }
        }

        // Come RunChild, ma legge l'output in UTF-8 (l'exe scrive in UTF-8 quando e' reindirizzato).
        static string RunUtf8(string exe, string[] args, int timeoutMs)
        {
            string cmd = string.Join(" ", args.Select(x => "\"" + x.Replace("\"", "\\\"") + "\"").ToArray());
            System.Diagnostics.ProcessStartInfo psi = new System.Diagnostics.ProcessStartInfo(exe, cmd) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };
            psi.EnvironmentVariables["PATH"] = "";
            using (System.Diagnostics.Process p = System.Diagnostics.Process.Start(psi))
            {
                System.Threading.Tasks.Task<string> err = p.StandardError.ReadToEndAsync();
                string o = p.StandardOutput.ReadToEnd();
                if (!p.WaitForExit(timeoutMs)) { try { p.Kill(); } catch { } throw new TestFailed("processo figlio oltre il tempo limite: " + cmd); }
                return o + err.Result + "\nexit=" + p.ExitCode;
            }
        }

        static CliOut Cli(string d, params string[] args)
        {
            List<string> a = new List<string>(args);
            if (a[0] == "--converti") { a.Add("--settings"); a.Add(ConvCfg(d)); }
            string o = RunUtf8(ConvExe, a.ToArray(), 600000);
            CliOut r = new CliOut { Text = o };
            int i = o.LastIndexOf("\nexit=");
            if (i >= 0) r.Exit = int.Parse(o.Substring(i + 6).Trim());
            foreach (string l in o.Split('\n')) if (l.StartsWith("FILE: ")) r.File = l.Substring(6).Trim();
            File.AppendAllText(Path.Combine(d, "cli.txt"), string.Join(" ", args) + Environment.NewLine + o + Environment.NewLine + new string('-', 60) + Environment.NewLine, new UTF8Encoding(false));
            return r;
        }

        static CliOut Conv1(string d, string src, string preset, params string[] extra)
        {
            string dest = Path.Combine(d, "uscita"); Directory.CreateDirectory(dest);
            List<string> a = new List<string> { "--converti", src, "--preset", preset, "--destinazione", dest };
            a.AddRange(extra);
            return Cli(d, a.ToArray());
        }

        static void ConvOk(CliOut r, string ext)
        {
            Ok(r.Exit == 0 && r.Text.Contains("ESITO: Verificato"), "conversione verificata attesa: " + r.Text);
            Ok(r.File.Length > 0 && File.Exists(r.File) && r.File.EndsWith(ext, StringComparison.OrdinalIgnoreCase), "file pubblicato " + ext + ": " + r.File);
            string dir = Path.GetDirectoryName(r.File);
            Ok(Directory.GetDirectories(dir, ".brs-tmp-*").Length == 0, "nessun temporaneo rimasto");
        }

        static void ConvNoFile(CliOut r, string d, int exit, string mustContain)
        {
            Eq(exit, r.Exit, "codice di uscita (" + r.Text + ")");
            if (mustContain != null) Ok(r.Text.IndexOf(mustContain, StringComparison.OrdinalIgnoreCase) >= 0, "messaggio con '" + mustContain + "': " + r.Text);
            string dest = Path.Combine(d, "uscita");
            if (Directory.Exists(dest))
            {
                Ok(Directory.GetFiles(dest).Length == 0, "nessun file pubblicato: " + string.Join(", ", Directory.GetFiles(dest)));
                Ok(Directory.GetDirectories(dest, ".brs-tmp-*").Length == 0, "temporaneo rimosso");
            }
        }

        static void NeedMf()
        {
            string why;
            if (!Mf.Available(out why)) Skip("Media Foundation non disponibile su questo PC (" + why + "): caso NON provato");
        }

        static readonly object mediaLock = new object();
        static readonly Dictionary<string, BaseClip> bases = new Dictionary<string, BaseClip>();

        // Clip base H.264 + AAC generata una sola volta per esecuzione (Media Foundation, immagini e toni sintetici).
        static BaseClip GetBase(string key, int w, int h, int fps, int frames, int channels)
        {
            lock (mediaLock)
            {
                BaseClip b;
                if (bases.TryGetValue(key, out b)) return b;
                NeedMf();
                string dir = Path.Combine(RunDir, "_clip-base"); Directory.CreateDirectory(dir);
                b = SynthMedia.Base(Path.Combine(dir, key + ".mp4"), w, h, fps, frames, 48000, channels);
                bases[key] = b;
                return b;
            }
        }
        static BaseClip Base() { return GetBase("base-320x240", 320, 240, 25, 50, 2); }

        static List<byte[]> Payloads(string file, MTrack t)
        {
            List<byte[]> l = new List<byte[]>();
            using (FileStream fs = File.OpenRead(file)) foreach (MSample s in t.Samples) l.Add(Conv.ReadAt(fs, s.Pos, s.Size, t.StripHeader));
            return l;
        }

        static void SamePayloads(List<byte[]> exp, List<byte[]> act, string what)
        {
            Eq(exp.Count, act.Count, what + ": numero di campioni");
            for (int i = 0; i < exp.Count; i++) Ok(exp[i].SequenceEqual(act[i]), what + ": campione " + i + " diverso");
        }

        static string Tx3g(byte[] x) { return IsoReader.DecodeText(x, 2, Math.Min(x.Length - 2, (x[0] << 8) | x[1])); }

        static List<long> PtsMs(MTrack t) { return t.Samples.Select(s => (long)Math.Round((double)s.Pts * 1000.0 / t.Timescale)).OrderBy(x => x).ToList(); }

        static MTrack One(MediaInfo mi, string kind) { MTrack t = mi.Media.FirstOrDefault(x => x.Kind == kind); Ok(t != null, "traccia " + kind + " presente in " + mi.Path); return t; }

        static bool MoovFirst(string mp4)
        {
            using (FileStream fs = File.OpenRead(mp4))
            {
                List<IsoReader.TopBox> top = IsoReader.TopLevel(fs);
                int moov = top.FindIndex(b => b.Type == "moov"), mdat = top.FindIndex(b => b.Type == "mdat");
                return moov >= 0 && mdat >= 0 && moov < mdat;
            }
        }

        static SynthMedia.MkvSpec StdSpec()
        {
            SynthMedia.MkvSpec s = new SynthMedia.MkvSpec();
            s.Subs.Add(new[] { "200", "800", "Prima riga di prova" });
            s.Subs.Add(new[] { "1200", "600", "Seconda riga" });
            s.Chapters.Add(new KeyValuePair<long, string>(0, "Inizio"));
            s.Chapters.Add(new KeyValuePair<long, string>(1000, "Seconda parte"));
            return s;
        }

        // MKV "come i muxer reali": BlockGroup + ReferenceBlock, audio con lacing EBML, cluster e segmento a dimensione
        // sconosciuta, header stripping sul video, B-frame (tempi in ordine di presentazione diversi dall'ordine di decodifica).
        static List<long> RealMkv(string path, BaseClip b, bool truncate, out List<byte[]> video, out List<byte[]> audio)
        {
            List<SynthMedia.TrackDef> tracks = new List<SynthMedia.TrackDef>
            {
                new SynthMedia.TrackDef { Number = 1, Type = 1, Codec = "V_MPEG4/ISO/AVC", Lang = "und", Private = b.V.Config, W = b.Width, H = b.Height, DefDur = 40000000, Strip = new byte[] { 0, 0 } },
                new SynthMedia.TrackDef { Number = 2, Type = 2, Codec = "A_AAC", Lang = "ita", Private = b.A.Config, Rate = 48000, Ch = 2, DefDur = 21333333, Laced = true },
                new SynthMedia.TrackDef { Number = 3, Type = 17, Codec = "S_TEXT/UTF8", Lang = "eng" },
            };
            // ordine di decodifica con B-frame: I0 P3 B1 B2 P6 B4 B5 ... (GOP di 25)
            List<int> order = new List<int>();
            for (int g = 0; g < 50; g += 25)
            {
                order.Add(g);
                int k = g + 3;
                for (; k < g + 25; k += 3) { order.Add(k); order.Add(k - 2); order.Add(k - 1); }
                for (int x = k - 2; x < g + 25; x++) if (!order.Contains(x)) order.Add(x);
            }
            Random rnd = new Random(7);
            video = new List<byte[]>(); audio = new List<byte[]>();
            List<SynthMedia.FrameDef> frames = new List<SynthMedia.FrameDef>();
            int ai = 0;
            for (int i = 0; i < order.Count; i++)
            {
                int disp = order[i]; bool key = disp % 25 == 0;
                byte[] nal = new byte[180 + rnd.Next(200)]; rnd.NextBytes(nal);
                nal[0] = (byte)(key ? 0x65 : 0x41); nal[1] = (byte)disp;
                byte[] fr = new byte[4 + nal.Length]; fr[2] = (byte)(nal.Length >> 8); fr[3] = (byte)nal.Length; Buffer.BlockCopy(nal, 0, fr, 4, nal.Length);
                video.Add(fr);
                long ms = disp * 40;
                frames.Add(new SynthMedia.FrameDef { Track = 1, Ms = ms, Key = key, Data = fr });
                // audio interlacciato per tempo di decodifica (~2 frame AAC per frame video)
                while (ai < b.AudioFrames.Count && ai * 1024.0 / 48 <= (i + 1) * 40)
                {
                    long am = (long)Math.Round(ai * 1024.0 / 48);
                    frames.Add(new SynthMedia.FrameDef { Track = 2, Ms = am, Key = true, Data = b.AudioFrames[ai] }); audio.Add(b.AudioFrames[ai]); ai++;
                }
                if (i == 10) frames.Add(new SynthMedia.FrameDef { Track = 3, Ms = 400, Key = true, Data = Encoding.UTF8.GetBytes("Subtitle line"), Dur = 700 });
            }
            List<KeyValuePair<long, string>> ch = new List<KeyValuePair<long, string>> { new KeyValuePair<long, string>(0, "Opening"), new KeyValuePair<long, string>(1000, "Part two") };
            SynthMedia.MkvReal(path, "matroska", tracks, frames, ch, truncate);
            return order.Select(x => (long)x * 40).OrderBy(x => x).ToList();
        }

        // ------------------------------------------------------------------ test
        static void T_ConvCliArgs(string name)
        {
            string d = Dir(name);
            CliOut a = Cli(d, "--converti");
            Ok(a.Exit == 2 && a.Text.Contains("Uso:"), "parametri mancanti -> 2: " + a);
            string f = Path.Combine(d, "x.mkv"); File.WriteAllBytes(f, new byte[100]);
            CliOut b = Cli(d, "--converti", f, "--preset", "sconosciuto", "--destinazione", d);
            Ok(b.Exit == 2 && b.Text.Contains("Preset sconosciuto"), "preset sconosciuto -> 2: " + b);
            CliOut c = Cli(d, "--converti", f, "--preset", "copia-mkv");
            Ok(c.Exit == 2, "destinazione mancante -> 2: " + c);
            CliOut e = Cli(d, "--converti", Path.Combine(d, "manca.mkv"), "--preset", "copia-mkv", "--destinazione", d);
            Eq(3, e.Exit, "file inesistente -> 3 (" + e + ")");
        }

        static void T_ConvMkvToMp4(string name)
        {
            string d = Dir(name); BaseClip b = Base();
            string src = Path.Combine(d, "clip con spazi è.mkv");
            SynthMedia.MkvSpec spec = StdSpec(); spec.Title = "Prova sintetica";
            SynthMedia.Mkv(src, b, spec);
            CliOut an = Cli(d, "--analizza-file", src, "--preset", "copia-mp4");
            Ok(an.Exit == 0 && an.Text.Contains("Matroska") && an.Text.Contains("NON TRASFERITO"), "analisi: titolo MKV dichiarato come non trasferito: " + an);
            CliOut no = Conv1(d, src, "copia-mp4");
            ConvNoFile(no, d, 3, "Da confermare");
            CliOut r = Conv1(d, src, "copia-mp4", "--accetta-esclusioni");
            ConvOk(r, ".mp4");
            Ok(MoovFirst(r.File), "moov prima di mdat (avvio rapido)");
            MediaInfo o = IsoReader.Read(r.File);
            MTrack v = One(o, "video"), a = One(o, "audio"), s = One(o, "subtitle");
            SamePayloads(b.VideoFrames, Payloads(r.File, v), "video H.264");
            SamePayloads(b.AudioFrames, Payloads(r.File, a), "audio AAC");
            Eq("ita", a.Lang, "lingua audio");
            Eq("tx3g", s.Codec, "sottotitoli come testo MP4");
            Eq("ita", s.Lang, "lingua sottotitoli");
            Eq(2, s.Samples.Count(x => x.Size > 2), "righe di sottotitolo non vuote");
            string txt; using (FileStream fs = File.OpenRead(r.File)) txt = string.Join("|", s.Samples.Where(x => x.Size > 2).Select(x => Tx3g(Conv.ReadAt(fs, x.Pos, x.Size))).ToArray());
            Ok(txt.Contains("Prima riga di prova") && txt.Contains("Seconda riga"), "testo dei sottotitoli: " + txt);
            Eq(2, o.Chapters.Count, "capitoli");
            Eq("Inizio|Seconda parte", string.Join("|", o.Chapters.Select(x => x.Name).ToArray()), "nomi dei capitoli");
            List<long> pv = PtsMs(v), exp = b.V.Samples.Select(x => (long)Math.Round(x.Pts * 1000.0 / b.V.Timescale)).OrderBy(x => x).ToList();
            for (int i = 0; i < pv.Count; i++) Ok(Math.Abs(pv[i] - exp[i]) <= 1, "tempo video " + i + ": " + pv[i] + " vs " + exp[i]);
        }

        static void T_ConvMkvRealToMkv(string name)
        {
            string d = Dir(name); BaseClip b = Base();
            string src = Path.Combine(d, "reale.mkv");
            List<byte[]> vid, aud; List<long> pts = RealMkv(src, b, false, out vid, out aud);
            CliOut r = Conv1(d, src, "copia-mkv", "--prova-decodifica-secondi", "0");
            ConvOk(r, ".mkv");
            MediaInfo o = MkvIn.Read(r.File, null);
            MTrack v = One(o, "video"), a = One(o, "audio"), s = One(o, "subtitle");
            SamePayloads(vid, Payloads(r.File, v), "video (header stripping ripristinato in lettura)");
            SamePayloads(aud, Payloads(r.File, a), "audio con lacing");
            Ok(PtsMs(v).SequenceEqual(pts), "tempi di presentazione video conservati (B-frame)");
            Eq("ita", a.Lang, "lingua audio"); Eq("eng", s.Lang, "lingua sottotitoli");
            Eq(1, s.Samples.Count, "sottotitolo");
            Eq("Opening|Part two", string.Join("|", o.Chapters.Select(x => x.Name).ToArray()), "nomi dei capitoli");
        }

        static void T_ConvMkvBframesToMp4(string name)
        {
            string d = Dir(name); BaseClip b = Base();
            string src = Path.Combine(d, "bframe.mkv");
            List<byte[]> vid, aud; List<long> pts = RealMkv(src, b, false, out vid, out aud);
            CliOut r = Conv1(d, src, "copia-mp4", "--prova-decodifica-secondi", "0");
            ConvOk(r, ".mp4");
            MediaInfo o = IsoReader.Read(r.File);
            MTrack v = One(o, "video"), a = One(o, "audio");
            SamePayloads(vid, Payloads(r.File, v), "video (prefisso dell'header stripping reinserito nell'MP4)");
            SamePayloads(aud, Payloads(r.File, a), "audio");
            for (int i = 1; i < v.Samples.Count; i++) Ok(v.Samples[i].Dts > v.Samples[i - 1].Dts, "DTS strettamente crescente al campione " + i);
            Ok(v.Samples.Any(x => x.Cto != v.Samples[0].Cto), "ctts presente (riordino B-frame)");
            List<long> got = v.Samples.Select(x => x.Pts).OrderBy(x => x).ToList();
            long first = got[0];
            List<long> rel = got.Select(x => (long)Math.Round((x - first) * 1000.0 / v.Timescale)).ToList();
            Ok(rel.SequenceEqual(pts.Select(x => x - pts[0])), "tempi di presentazione relativi conservati: " + string.Join(",", rel.Take(8)));
            Ok(o.Media.All(t => t.Kind != "subtitle") == false, "sottotitolo SRT convertito in tx3g");
        }

        static void T_ConvMp4ToMkv(string name)
        {
            string d = Dir(name); BaseClip b = Base();
            string src = Path.Combine(d, "sorgente.mp4");
            List<MChapter> ch = new List<MChapter> { new MChapter { StartNs = 0, Name = "Uno" }, new MChapter { StartNs = 1000000000, Name = "Due" } };
            SynthMedia.Mp4FromBase(src, b, false, 0, "fra", ch);
            CliOut r = Conv1(d, src, "copia-mkv");
            ConvOk(r, ".mkv");
            Ok(r.Text.Contains("DECODIFICA: OK"), "il file MKV prodotto viene decodificato da Media Foundation: " + r);
            MediaInfo o = MkvIn.Read(r.File, null);
            MTrack v = One(o, "video"), a = One(o, "audio");
            SamePayloads(b.VideoFrames, Payloads(r.File, v), "video");
            SamePayloads(b.AudioFrames, Payloads(r.File, a), "audio");
            Eq("fre", a.Lang, "lingua audio (codice bibliografico MKV)");
            Eq("Uno|Due", string.Join("|", o.Chapters.Select(x => x.Name).ToArray()), "capitoli");
        }

        static void T_ConvMp4ToMp4(string name)
        {
            string d = Dir(name); BaseClip b = Base();
            CliOut no = Conv1(d, b.Path, "copia-mp4");
            ConvNoFile(no, d, 3, "metadati");   // Media Foundation scrive tag udta/meta (Xtra): dichiarati, non persi in silenzio
            CliOut r = Conv1(d, b.Path, "copia-mp4", "--accetta-esclusioni");
            ConvOk(r, ".mp4");
            Ok(MoovFirst(r.File), "moov in testa");
            MediaInfo o = IsoReader.Read(r.File);
            SamePayloads(b.VideoFrames, Payloads(r.File, One(o, "video")), "video");
            SamePayloads(b.AudioFrames, Payloads(r.File, One(o, "audio")), "audio");
            Ok(r.Text.Contains("DECODIFICA: OK"), "decodifica MF: " + r);
        }

        static void T_ConvMovToMp4(string name)
        {
            string d = Dir(name); BaseClip b = Base();
            string src = Path.Combine(d, "telefono.mov");
            SynthMedia.Mp4FromBase(src, b, true, 90, "ita");
            MediaInfo mi = Conv.Probe(src);
            Eq("mov", mi.Container, "contenitore riconosciuto dal contenuto");
            CliOut r = Conv1(d, src, "copia-mp4");
            ConvOk(r, ".mp4");
            MediaInfo o = IsoReader.Read(r.File);
            MTrack v = One(o, "video");
            Eq(90, v.Rotation, "rotazione conservata");
            Eq("ita", One(o, "audio").Lang, "lingua");
            SamePayloads(b.VideoFrames, Payloads(r.File, v), "video");
        }

        static void T_ConvMovToMkv(string name)
        {
            string d = Dir(name); BaseClip b = Base();
            string src = Path.Combine(d, "fotocamera.mov");
            SynthMedia.Mp4FromBase(src, b, true, 0, "ita");
            Eq("mov", Conv.Probe(src).Container, "contenitore riconosciuto dal contenuto");
            CliOut r = Conv1(d, src, "copia-mkv");
            ConvOk(r, ".mkv");
            Ok(r.Text.Contains("DECODIFICA: OK"), "MKV decodificato da Media Foundation: " + r);
            MediaInfo o = MkvIn.Read(r.File, null);
            SamePayloads(b.VideoFrames, Payloads(r.File, One(o, "video")), "video");
            SamePayloads(b.AudioFrames, Payloads(r.File, One(o, "audio")), "audio");
            Eq("ita", One(o, "audio").Lang, "lingua");
        }

        static void T_ConvMovToMkvBlocked(string name)
        {
            string d = Dir(name); BaseClip b = Base();
            string src = Path.Combine(d, "telefono.mov");
            SynthMedia.Mp4FromBase(src, b, true, 90, "ita");
            CliOut r = Conv1(d, src, "copia-mkv", "--accetta-esclusioni");
            ConvNoFile(r, d, 3, "ruotato");
        }

        static string WebmFile(string d, bool truncate = false)
        {
            string src = Path.Combine(d, "clip.webm");
            byte[] opusHead = Encoding.ASCII.GetBytes("OpusHead").Concat(new byte[] { 1, 2, 0x38, 0x01, 0x80, 0xBB, 0, 0, 0, 0, 0 }).ToArray();
            List<SynthMedia.TrackDef> tracks = new List<SynthMedia.TrackDef>
            {
                new SynthMedia.TrackDef { Number = 1, Type = 1, Codec = "V_VP9", W = 320, H = 240, DefDur = 40000000 },
                new SynthMedia.TrackDef { Number = 2, Type = 2, Codec = "A_OPUS", Lang = "ita", Private = opusHead, Rate = 48000, Ch = 2, DefDur = 20000000 },
            };
            Random rnd = new Random(3);
            List<SynthMedia.FrameDef> frames = new List<SynthMedia.FrameDef>();
            for (int i = 0; i < 25; i++)
            {
                byte[] v = new byte[300]; rnd.NextBytes(v); frames.Add(new SynthMedia.FrameDef { Track = 1, Ms = i * 40, Key = i == 0, Data = v });
                for (int k = 0; k < 2; k++) { byte[] a = new byte[80]; rnd.NextBytes(a); frames.Add(new SynthMedia.FrameDef { Track = 2, Ms = i * 40 + k * 20, Key = true, Data = a }); }
            }
            SynthMedia.MkvReal(src, "webm", tracks, frames, null, truncate);
            return src;
        }

        static void T_ConvWebmToMkv(string name)
        {
            string d = Dir(name);
            string src = WebmFile(d);
            Eq("webm", Conv.Probe(src).Container, "WebM riconosciuto dal contenuto");
            CliOut r = Conv1(d, src, "copia-mkv", "--prova-decodifica-secondi", "0");
            ConvOk(r, ".mkv");
            MediaInfo i = MkvIn.Read(src, null), o = MkvIn.Read(r.File, null);
            SamePayloads(Payloads(src, One(i, "video")), Payloads(r.File, One(o, "video")), "video VP9 (sintetico)");
            SamePayloads(Payloads(src, One(i, "audio")), Payloads(r.File, One(o, "audio")), "audio Opus (sintetico)");
            Eq("vp9", One(o, "video").Codec, "codec video"); Eq("opus", One(o, "audio").Codec, "codec audio");
        }

        static void T_ConvWebmToMp4Blocked(string name)
        {
            string d = Dir(name);
            CliOut r = Conv1(d, WebmFile(d), "copia-mp4", "--accetta-esclusioni");
            ConvNoFile(r, d, 3, "VP9");
        }

        static void T_ConvWebmCompatBlocked(string name)
        {
            NeedMf();
            string d = Dir(name);
            CliOut r = Conv1(d, WebmFile(d), "mp4-compatibile", "--accetta-esclusioni");
            ConvNoFile(r, d, 3, null);
            Ok(r.Text.Contains("ESITO: Bloccato"), "WebM con flussi non decodificabili bloccato prima di scrivere: " + r);
        }

        static string HdrMkv(string d)
        {
            string src = Path.Combine(d, "hdr10-dv.mkv");
            byte[] hvcc = new byte[23];
            hvcc[0] = 1; hvcc[1] = 2; hvcc[2] = 0x20; hvcc[12] = 150; hvcc[13] = 0xF0; hvcc[15] = 0xFC; hvcc[16] = 0xFD; hvcc[17] = 0xFA; hvcc[18] = 0xFA; hvcc[21] = 0x0F; hvcc[22] = 0;
            byte[] dvcc = new byte[24];
            int pv = (8 << 9) | (6 << 3) | (1 << 2) | (0 << 1) | 1;
            dvcc[0] = 1; dvcc[1] = 0; dvcc[2] = (byte)(pv >> 8); dvcc[3] = (byte)pv; dvcc[4] = 1 << 4;
            List<SynthMedia.TrackDef> tracks = new List<SynthMedia.TrackDef>
            {
                new SynthMedia.TrackDef { Number = 1, Type = 1, Codec = "V_MPEGH/ISO/HEVC", Private = hvcc, W = 3840, H = 2160, DefDur = 41708333,
                    Colour = new[] { 9, 16, 9, 1, 1000, 400 }, Mastering = new[] { 0.708, 0.292, 0.170, 0.797, 0.131, 0.046, 0.3127, 0.3290, 1000.0, 0.005 },
                    Dovi = dvcc, DoviType = 0x64766343 },
                new SynthMedia.TrackDef { Number = 2, Type = 2, Codec = "A_EAC3", Lang = "eng", Rate = 48000, Ch = 6 },
            };
            Random rnd = new Random(5);
            List<SynthMedia.FrameDef> frames = new List<SynthMedia.FrameDef>();
            byte[] eac3 = Es.Eac3Frame(new Rnd(11), false);
            for (int i = 0; i < 24; i++)
            {
                byte[] nal = new byte[200]; rnd.NextBytes(nal); nal[0] = (byte)(i == 0 ? 0x26 : 0x02); nal[1] = 1;
                byte[] fr = new byte[4 + nal.Length]; fr[2] = (byte)(nal.Length >> 8); fr[3] = (byte)nal.Length; Buffer.BlockCopy(nal, 0, fr, 4, nal.Length);
                frames.Add(new SynthMedia.FrameDef { Track = 1, Ms = (long)Math.Round(i * 41.708333), Key = i == 0, Data = fr });
                if (i % 3 == 0) frames.Add(new SynthMedia.FrameDef { Track = 2, Ms = i * 1000 / 24, Key = true, Data = eac3 });
            }
            SynthMedia.MkvReal(src, "matroska", tracks, frames, null);
            return src;
        }

        static void T_ConvHdrCopyMp4(string name)
        {
            string d = Dir(name);
            string src = HdrMkv(d);
            CliOut r = Conv1(d, src, "copia-mp4", "--prova-decodifica-secondi", "0");
            ConvOk(r, ".mp4");
            MediaInfo o = IsoReader.Read(r.File);
            MTrack v = One(o, "video");
            Eq("hevc", v.Codec, "codec video");
            Eq(16, v.Color.Transfer, "trasferimento PQ (HDR10) conservato");
            Eq(9, v.Color.Primaries, "primarie BT.2020 conservate");
            Ok(v.Color.Mastering != null && Math.Abs(v.Color.Mastering[8] - 1000) < 1, "mastering display conservato");
            Eq(1000, v.Color.MaxCll, "MaxCLL conservato"); Eq(400, v.Color.MaxFall, "MaxFALL conservato");
            Eq(8, v.DoviProfile, "configurazione Dolby Vision profilo 8 conservata (dvcC)");
            Ok(r.Text.Contains("nessuna certificazione Dolby Vision") || File.ReadAllText(Directory.GetFiles(Path.Combine(d, "reports"), "*.txt").First()).Contains("nessuna certificazione Dolby Vision"), "il report non promette la certificazione Dolby Vision");
            Eq("eac3", One(o, "audio").Codec, "audio E-AC-3 copiato");
        }

        // HEVC senza elemento Colour nel contenitore: HDR dichiarato solo nella VUI dell'SPS, oppure nessuna indicazione.
        static string HevcNoColourMkv(string d, string file, bool vuiPq)
        {
            byte[] spsNal = Es.HevcSps(1920, 1080, vuiPq);
            HevcSps sps = Hevc.ParseSps(spsNal);
            byte[] hvcc = Hevc.BuildHvcc(sps, new List<byte[]> { new byte[] { 0x40, 0x01, 0x0C, 0x01 } }, new List<byte[]> { spsNal }, new List<byte[]> { new byte[] { 0x44, 0x01, 0xC1, 0x72 } });
            List<SynthMedia.TrackDef> tracks = new List<SynthMedia.TrackDef> { new SynthMedia.TrackDef { Number = 1, Type = 1, Codec = "V_MPEGH/ISO/HEVC", Private = hvcc, W = 1920, H = 1080, DefDur = 40000000 } };
            List<SynthMedia.FrameDef> frames = new List<SynthMedia.FrameDef>();
            Random rnd = new Random(9);
            for (int i = 0; i < 10; i++) { byte[] fr = new byte[120]; rnd.NextBytes(fr); fr[0] = 0; fr[1] = 0; fr[2] = 0; fr[3] = 116; fr[4] = (byte)(i == 0 ? 0x26 : 0x02); fr[5] = 1; frames.Add(new SynthMedia.FrameDef { Track = 1, Ms = i * 40, Key = i == 0, Data = fr }); }
            string src = Path.Combine(d, file);
            SynthMedia.MkvReal(src, "matroska", tracks, frames, null);
            return src;
        }

        static void T_ConvHdrCompatBlocked(string name)
        {
            NeedMf();
            string d = Dir(name);
            CliOut r = Conv1(d, HdrMkv(d), "mp4-compatibile", "--accetta-esclusioni");
            ConvNoFile(r, d, 3, "HDR");
            // HDR solo nel flusso (VUI dell'SPS, nessun Colour nel contenitore)
            string vui = HevcNoColourMkv(d, "hdr-solo-vui.mkv", true);
            Eq(-1, MkvIn.Read(vui, null).Media.First().Color.Transfer, "il contenitore non dichiara il colore");
            CliOut r2 = Conv1(d, vui, "mp4-compatibile", "--accetta-esclusioni");
            ConvNoFile(r2, d, 3, "PQ dichiarato nel flusso video");
            // HEVC senza alcuna indicazione del trasferimento
            string none = HevcNoColourMkv(d, "hevc-senza-colore.mkv", false);
            CliOut r3 = Conv1(d, none, "mp4-compatibile", "--accetta-esclusioni");
            ConvNoFile(r3, d, 3, "non determinabile");
        }

        static void T_ConvConsent(string name)
        {
            string d = Dir(name); BaseClip b = Base();
            string src = Path.Combine(d, "con-pgs.mkv");
            SynthMedia.MkvSpec spec = StdSpec(); spec.Pgs = true;
            SynthMedia.Mkv(src, b, spec);
            CliOut no = Conv1(d, src, "copia-mp4");
            ConvNoFile(no, d, 3, "PGS");
            Ok(no.Text.Contains("ESITO: Da confermare"), "esito 'Da confermare' senza consenso: " + no);
            CliOut ok = Conv1(d, src, "copia-mp4", "--accetta-esclusioni");
            ConvOk(ok, ".mp4");
            MediaInfo o = IsoReader.Read(ok.File);
            Eq(1, o.Media.Count(t => t.Kind == "subtitle"), "solo il sottotitolo testo copiato (PGS escluso con consenso)");
            Ok(ok.Text.Contains("Esclusioni confermate"), "le esclusioni confermate sono riportate: " + ok);
            CliOut mkv = Conv1(d, src, "copia-mkv");
            ConvOk(mkv, ".mkv");
            Eq(2, MkvIn.Read(mkv.File, null).Media.Count(t => t.Kind == "subtitle"), "in MKV il PGS resta (nessuna esclusione)");
        }

        static void T_ConvExtMismatch(string name)
        {
            string d = Dir(name); BaseClip b = Base();
            string src = Path.Combine(d, "travestito.mp4");
            SynthMedia.Mkv(src, b, new SynthMedia.MkvSpec());
            CliOut r = Conv1(d, src, "copia-mp4");
            ConvOk(r, ".mp4");
            Ok(r.Text.Contains("non corrisponde al contenuto"), "estensione diversa dal contenuto segnalata: " + r);
        }

        static void T_ConvEncrypted(string name)
        {
            string d = Dir(name); BaseClip b = Base();
            string src = Path.Combine(d, "cifrato.mp4");
            SynthMedia.Mp4FromBase(src, b, false, 0, "ita");
            SynthMedia.PatchFourcc(src, "avc1", "encv");
            foreach (string p in new[] { "copia-mkv", "copia-mp4", "mp4-compatibile" })
            {
                CliOut r = Conv1(d, src, p, "--accetta-esclusioni");
                ConvNoFile(r, d, 3, "cifrat");
            }
        }

        static void T_ConvFragmented(string name)
        {
            string d = Dir(name); BaseClip b = Base();
            string src = Path.Combine(d, "frammentato.mp4");
            SynthMedia.Fragmented(src, b);
            CliOut r = Conv1(d, src, "copia-mkv", "--accetta-esclusioni");
            ConvNoFile(r, d, 3, "frammentat");
        }

        static void T_ConvUnknown(string name)
        {
            string d = Dir(name);
            string src = Path.Combine(d, "casuale.mp4");
            byte[] x = new byte[65536]; new Random(1).NextBytes(x); File.WriteAllBytes(src, x);
            foreach (string p in new[] { "copia-mkv", "mp4-compatibile" })
            {
                CliOut r = Conv1(d, src, p, "--accetta-esclusioni");
                ConvNoFile(r, d, 3, "non riconosciuto");
            }
        }

        static void T_ConvTruncated(string name)
        {
            string d = Dir(name); BaseClip b = Base();
            string src = Path.Combine(d, "troncato.mkv");
            List<byte[]> v, a; RealMkv(src, b, true, out v, out a);
            CliOut r = Conv1(d, src, "copia-mkv", "--prova-decodifica-secondi", "0");
            // un file troncato non deve mai diventare una copia "verificata" senza dirlo
            if (r.Exit == 0) Ok(File.ReadAllText(Directory.GetFiles(Path.Combine(d, "reports"), "*.txt").First()).IndexOf("troncat", StringComparison.OrdinalIgnoreCase) >= 0, "troncamento dichiarato nel report: " + r);
            else ConvNoFile(r, d, r.Exit == 1 ? 1 : 3, "troncat");
        }

        static void T_ConvTsCopyBlocked(string name)
        {
            string d = Dir(name); BaseClip b = Base();
            string src = Path.Combine(d, "registrazione.ts");
            SynthMedia.Ts(src, b, false, false);
            Eq("ts", Conv.Probe(src).Container, "TS riconosciuto dal contenuto");
            CliOut r = Conv1(d, src, "copia-mkv");
            ConvNoFile(r, d, 3, "non implementata");
        }

        static void T_ConvNoOverwrite(string name)
        {
            string d = Dir(name); BaseClip b = Base();
            CliOut r1 = Conv1(d, b.Path, "copia-mkv", "--nome", "uscita fissa", "--accetta-esclusioni");
            ConvOk(r1, ".mkv");
            string sha1 = Sha(File.ReadAllBytes(r1.File)); DateTime t1 = File.GetLastWriteTimeUtc(r1.File);
            CliOut r2 = Conv1(d, b.Path, "copia-mkv", "--nome", "uscita fissa", "--accetta-esclusioni");
            ConvOk(r2, ".mkv");
            Ok(r1.File != r2.File && r2.File.Contains("(2)"), "secondo file con suffisso, nessuna sovrascrittura: " + r2.File);
            Eq(sha1, Sha(File.ReadAllBytes(r1.File)), "primo file intatto"); Eq(t1, File.GetLastWriteTimeUtc(r1.File), "data del primo file invariata");
        }

        static void T_ConvCancelCopy(string name)
        {
            string d = Dir(name); BaseClip b = Base();
            CliOut r = Conv1(d, b.Path, "copia-mkv", "--prova-annulla-al", "20", "--accetta-esclusioni");
            ConvNoFile(r, d, 4, "annullat");
        }

        // ---- MP4 compatibile (Media Foundation)
        static MediaInfo CompatChecks(CliOut r, double durSec, int maxW, int maxH)
        {
            ConvOk(r, ".mp4");
            Ok(r.Text.Contains("DECODIFICA: OK"), "MP4 compatibile decodificato da Media Foundation: " + r);
            Ok(!r.Text.Contains("Video interlacciato") && !r.Text.Contains("codificato a campi"), "sorgente progressiva non dichiarata interlacciata: " + r);
            Ok(MoovFirst(r.File), "moov in testa");
            MediaInfo o = IsoReader.Read(r.File);
            MTrack v = One(o, "video"), a = One(o, "audio");
            Eq("avc", v.Codec, "video H.264"); Eq("aac", a.Codec, "audio AAC");
            Ok(v.Width <= maxW && v.Height <= maxH && v.Width % 2 == 0 && v.Height % 2 == 0, "risoluzione " + v.Width + "x" + v.Height);
            Ok(a.Channels >= 1 && a.Channels <= 2, "audio stereo o mono: " + a.Channels);
            Ok(v.Config != null && v.Config.Length > 3 && (v.Config[1] == 66 || v.Config[1] == 77 || v.Config[1] == 100) && v.Config[3] <= 42, "profilo/livello H.264 compatibili: " + (v.Config == null ? "?" : v.Config[1] + "/" + v.Config[3]));
            Ok(Math.Abs(o.DurationSec - durSec) <= Math.Max(0.5, durSec * 0.01) + 0.1, "durata " + o.DurationSec + " s (attesa " + durSec + ")");
            return o;
        }

        static void T_ConvCompatMp4(string name)
        {
            NeedMf();
            string d = Dir(name); BaseClip b = Base();
            CliOut r = Conv1(d, b.Path, "mp4-compatibile", "--accetta-esclusioni");
            CompatChecks(r, 2.0, 1920, 1080);
            Ok(Path.GetFileName(r.File).Contains("compatibile"), "nome predefinito distinto dall'originale: " + r.File);
            Eq(0, AvcInfo.MaybeInterlaced(b.V.Config), "SPS H.264 della clip sintetica: solo progressivo (frame_mbs_only_flag)");
            int w, h; byte[] y = FirstFrameY(r.File, out w, out h);
            double box = MeanY(y, w, 2, 10, 30, 38), elsewhere = MeanY(y, w, 2, 60, 30, 88);
            Ok(box > 200 && Math.Abs(box - elsewhere) > 40, "contenuto del frame 0 conservato (riquadro chiaro in alto a sinistra): " + box.ToString("0") + " vs " + elsewhere.ToString("0"));
        }

        static void T_ConvCompatMkv(string name)
        {
            NeedMf();
            string d = Dir(name); BaseClip b = Base();
            string src = Path.Combine(d, "film sintetico.mkv");
            SynthMedia.Mkv(src, b, StdSpec());
            CliOut r = Conv1(d, src, "mp4-compatibile", "--accetta-esclusioni");
            MediaInfo o = CompatChecks(r, 2.0, 1920, 1080);
            Eq("ita", One(o, "audio").Lang, "lingua audio conservata");
            MTrack s = One(o, "subtitle"); Eq("tx3g", s.Codec, "sottotitoli testo"); Eq("ita", s.Lang, "lingua sottotitoli");
            Eq(2, o.Chapters.Count, "capitoli conservati");
        }

        // Primo frame decodificato da Media Foundation (piano di luminanza, senza rotazione automatica richiesta).
        static byte[] FirstFrameY(string path, out int w, out int h)
        {
            int ow = 0, oh = 0;
            byte[] y = Mta.Run(() =>
            {
                Mf.Startup();
                IMFSourceReader r = null;
                try
                {
                    r = Mf.OpenReader(path, false);   // senza video processor: nessuna rotazione o conversione automatica
                    r.SetStreamSelection(Mf.ALL_STREAMS, false); r.SetStreamSelection(Mf.FIRST_VIDEO, true);
                    IMFAttributes want = Mf.NewType(); Mf.SetGd(want, Mf.MT_MAJOR_TYPE, Mf.Video); Mf.SetGd(want, Mf.MT_SUBTYPE, Mf.NV12);
                    Mf.Check(r.SetCurrentMediaType(Mf.FIRST_VIDEO, IntPtr.Zero, want), "tipo NV12");
                    object o; Mf.Check(r.GetCurrentMediaType(Mf.FIRST_VIDEO, out o), "tipo corrente");
                    IMFAttributes cur = (IMFAttributes)o; Mf.Pair(cur, Mf.MT_FRAME_SIZE, out ow, out oh);
                    int stride = Mf.U32(cur, Mf.MT_DEFAULT_STRIDE, ow); if (stride <= 0) stride = ow;
                    for (int k = 0; k < 100; k++)
                    {
                        int si, fl; long ts; IMFSample s;
                        Mf.Check(r.ReadSample(Mf.FIRST_VIDEO, 0, out si, out fl, out ts, out s), "lettura");
                        if (s != null)
                        {
                            byte[] all = Mf.SampleBytes(s); Mf.Release(s);
                            byte[] plane = new byte[ow * oh];
                            for (int row = 0; row < oh; row++) Buffer.BlockCopy(all, row * stride, plane, row * ow, ow);
                            return plane;
                        }
                        if ((fl & Mf.READERF_ENDOFSTREAM) != 0) break;
                    }
                    return null;
                }
                finally { Mf.Release(r); Mf.Shutdown(); }
            });
            w = ow; h = oh;
            Ok(y != null, "primo frame decodificato: " + path);
            return y;
        }

        static double MeanY(byte[] y, int w, int x0, int y0, int x1, int y1)
        {
            long sum = 0; int n = 0;
            for (int r = y0; r < y1; r++) for (int c = x0; c < x1; c++) { sum += y[r * w + c]; n++; }
            return sum / (double)n;
        }

        static void T_ConvCompatMov(string name)
        {
            NeedMf();
            string d = Dir(name); BaseClip b = Base();
            string src = Path.Combine(d, "telefono.mov");
            SynthMedia.Mp4FromBase(src, b, true, 90, "ita");
            CliOut r = Conv1(d, src, "mp4-compatibile", "--accetta-esclusioni");
            MediaInfo o = CompatChecks(r, 2.0, 1080, 1920);
            MTrack v = One(o, "video");
            // l'immagine deve risultare ruotata UNA sola volta: pixel gia' dritti (verticale 240x320) e nessuna matrice,
            // oppure pixel originali con la matrice da 90°. Nel frame 0 della sorgente il riquadro chiaro 32x32 e' in alto
            // a sinistra (x 0-32, y 8-40); ruotato di 90° in senso orario finisce in alto a destra (x 200-232, y 0-32).
            int w, h; byte[] y = FirstFrameY(r.File, out w, out h);
            Func<byte[], int, int, string> layout = (yy, ww, hh) => "colonne(riga 16): " + string.Join(",", Enumerable.Range(0, ww / 20).Select(cx => yy[16 * ww + cx * 20].ToString()).ToArray()) + " righe(col 216): " + string.Join(",", Enumerable.Range(0, hh / 20).Select(ry => yy[ry * 20 * ww + Math.Min(ww - 1, 216)].ToString()).ToArray());
            if (v.Rotation == 0)
            {
                Eq(b.Height + "x" + b.Width, w + "x" + h, "pixel ruotati: dimensioni verticali");
                // confronto con il frame sorgente ruotato in senso orario (atteso) e antiorario (errato)
                int sw, sh; byte[] sy = FirstFrameY(src, out sw, out sh);
                double cw = 0, ccw = 0;
                for (int yy = 0; yy < h; yy++)
                    for (int xx = 0; xx < w; xx++)
                    {
                        int o1 = y[yy * w + xx];
                        cw += Math.Abs(o1 - sy[(sh - 1 - xx) * sw + yy]);          // orario: out(x,y) = src(y, H-1-x)
                        ccw += Math.Abs(o1 - sy[xx * sw + (sw - 1 - yy)]);         // antiorario: out(x,y) = src(W-1-y, x)
                    }
                cw /= w * h; ccw /= w * h;
                double box = MeanY(y, w, 202, 2, 230, 30);
                Ok(box > 200 && cw < 15 && ccw > cw * 2, "immagine ruotata di 90° in senso orario una sola volta: scarto medio " + cw.ToString("0.0") + " (orario) vs " + ccw.ToString("0.0") + " (antiorario), riquadro " + box.ToString("0") + " | " + layout(y, w, h));
                Ok(r.Text.Contains("applicata all'immagine"), "rotazione applicata dichiarata nel piano: " + r);
            }
            else
            {
                Eq(90, v.Rotation, "rotazione come matrice");
                Eq(b.Width + "x" + b.Height, w + "x" + h, "pixel non ruotati");
                double box = MeanY(y, w, 2, 10, 30, 38), elsewhere = MeanY(y, w, 2, 60, 30, 88);
                Ok(box > 200 && Math.Abs(box - elsewhere) > 40, "pixel non ruotati dal decodificatore (la matrice ruota una volta sola): " + box.ToString("0") + " | " + layout(y, w, h));
            }
        }

        static void T_ConvCompatTs(string name)
        {
            NeedMf();
            string d = Dir(name); BaseClip b = Base();
            string src = Path.Combine(d, "registrazione dvb.ts");
            SynthMedia.Ts(src, b, false, true);
            CliOut no = Conv1(d, src, "mp4-compatibile");
            ConvNoFile(no, d, 3, "DVB");
            CliOut r = Conv1(d, src, "mp4-compatibile", "--accetta-esclusioni");
            CompatChecks(r, 2.0, 1920, 1080);
        }

        static void T_ConvCompatM2ts(string name)
        {
            NeedMf();
            string d = Dir(name); BaseClip b = Base();
            string src = Path.Combine(d, "clip.m2ts");
            SynthMedia.Ts(src, b, true, false);
            Eq("m2ts", Conv.Probe(src).Container, "M2TS riconosciuto dal contenuto");
            CliOut r = Conv1(d, src, "mp4-compatibile", "--accetta-esclusioni");
            CompatChecks(r, 2.0, 1920, 1080);
        }

        static void T_ConvCompatAvi(string name)
        {
            NeedMf();
            string d = Dir(name);
            string src = Path.Combine(d, "vecchio.avi");
            SynthMedia.Avi(src, 320, 240, 25, 50, 48000);
            Eq("avi", Conv.Probe(src).Container, "AVI riconosciuto dal contenuto");
            CliOut r = Conv1(d, src, "mp4-compatibile", "--accetta-esclusioni");
            CompatChecks(r, 2.0, 1920, 1080);
        }

        static void T_ConvCompatDownscale(string name)
        {
            NeedMf();
            string d = Dir(name);
            BaseClip b;
            try { b = GetBase("base-1440p-6ch", 2560, 1440, 25, 25, 6); }
            catch (Exception ex) { Skip("Media Foundation non ha codificato la clip sorgente 1440p a 6 canali: " + ex.Message); return; }
            CliOut r = Conv1(d, b.Path, "mp4-compatibile", "--accetta-esclusioni");
            MediaInfo o = CompatChecks(r, 1.0, 1920, 1080);
            Eq(1920, One(o, "video").Width, "ridimensionato a 1920 di larghezza"); Eq(1080, One(o, "video").Height, "1080 di altezza");
            Eq(2, One(o, "audio").Channels, "downmix 5.1 -> stereo");
            Ok(r.Text.Contains("REPORT:"), "report scritto");
        }

        static void T_ConvCancelCompat(string name)
        {
            NeedMf();
            string d = Dir(name); BaseClip b = Base();
            CliOut r = Conv1(d, b.Path, "mp4-compatibile", "--prova-annulla-al", "15", "--accetta-esclusioni");
            ConvNoFile(r, d, 4, "annullat");
        }

        // Flusso dalla finestra: analisi, preset MP4 senza perdita, conferma delle esclusioni (PGS), pubblicazione.
        static void T_ConvUi(string name)
        {
            string d = Dir(name); BaseClip b = Base();
            string src = Path.Combine(d, "ui.mkv"), dest = Path.Combine(d, "uscita");
            Directory.CreateDirectory(dest);
            SynthMedia.MkvSpec spec = StdSpec(); spec.Pgs = true;
            SynthMedia.Mkv(src, b, spec);
            List<string> msgs = new List<string>(); string fail = null; ConvResult res = null; bool startDisabledBefore = false; string planText = "";
            using (MainForm f = new MainForm(NewSettings(d), Path.Combine(d, "config", "ui.json")))
            {
                f.SilentMessages = msgs; f.SilentAnswer = q => true;
                ConvPanel c = f.Converter;
                c.WorkCompleted += kind =>
                {
                    try
                    {
                        if (kind == "analisi")
                        {
                            c.RbCopyMp4.Checked = true;
                            planText = c.Details.Text;
                            c.TxtDest.Text = dest;
                            c.StartConversion();
                            if (!c.IsBusy) { fail = "conversione non avviata: " + string.Join(" | ", msgs.ToArray()); f.Close(); }
                        }
                        else { res = c.LastResult; f.Close(); }
                    }
                    catch (Exception ex) { fail = ex.ToString(); f.Close(); }
                };
                Timer guard = new Timer { Interval = 180000 };
                guard.Tick += delegate { fail = "timeout UI"; f.Close(); };
                f.Shown += delegate
                {
                    guard.Start();
                    f.Tabs.SelectedIndex = 1;
                    startDisabledBefore = !c.BtnStart.Enabled;
                    c.TxtFile.Text = src; c.BtnAnalyze.PerformClick();
                };
                Application.Run(f);
                guard.Stop();
            }
            Ok(fail == null, fail ?? "");
            Ok(startDisabledBefore, "Avvia disattivato prima dell'analisi");
            Ok(planText.Contains("NON TRASFERITO") && planText.Contains("PGS"), "il piano mostra le esclusioni prima di scrivere: " + planText);
            Ok(msgs.Any(m => m.StartsWith("DOMANDA") && m.Contains("NON verranno trasferiti")), "conferma esplicita richiesta: " + string.Join(" | ", msgs.ToArray()));
            Ok(res != null && res.Status == "Verificato" && res.Published && File.Exists(res.FinalPath), "conversione dalla finestra: " + (res == null ? "nessun esito" : res.Status + " " + string.Join("; ", res.Reasons.ToArray())));
        }
    }
}
